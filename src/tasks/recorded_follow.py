"""一次性录制跟飞：源动作按有序实测进度触发，原鼠标不参与。"""
from bisect import bisect_right
from collections import Counter, deque
from dataclasses import dataclass, replace
import hashlib
import json
import math
import time

from src.autopilot.geometry import angle_diff, bearing, unit
from src.autopilot.guidance import project, yaw_pixels
from src.map.daily_patrol import segment_allowed
from src.map.input_timeline import Edge, ReplayDenied, compile_timeline, require
from src.map.patrol_routes import plan_authored_departure, validate_route
from src.tasks.input_track_guard import ReplayRoom


FOCUS_WAIT_SECONDS = 10


def identify_game_window(hwnd):
    """只读 PID 与创建时刻，拒绝非游戏窗口和重用的句柄。"""
    import psutil
    import win32gui
    import win32process
    from src.core.game_window import DEFAULT_WINDOW_CONFIG

    try:
        if not (hwnd and win32gui.IsWindow(hwnd) and win32gui.IsWindowVisible(hwnd)
                and win32gui.GetClassName(hwnd) == DEFAULT_WINDOW_CONFIG['hwnd_class']):
            return None
        pid = win32process.GetWindowThreadProcessId(hwnd)[1]
        process = psutil.Process(pid)
        if process.name().casefold() not in {name.casefold() for name in DEFAULT_WINDOW_CONFIG['exe']}:
            return None
        return hwnd, pid, process.create_time()
    except (OSError, psutil.Error, win32gui.error):
        return None


def wait_for_foreground(*, hwnd, identify, foreground, active, publish, activate=None,
                        revalidate=None, clock=time.monotonic, wait=time.sleep):
    """仅在启动时可请求一次前台，之后只观察已选定窗口。"""
    identity = identify(hwnd) if hwnd else None
    if identity is None:
        raise ReplayDenied('未找到可确认的游戏窗口，请打开游戏后重试。')
    manual_from = clock()
    current = foreground()
    if activate is not None and current != hwnd:
        if current and identify(current) is not None:
            raise ReplayDenied('切到了另一个游戏窗口，请重新开始。')
        publish('正在尝试自动切回游戏；此时不会发送按键。')
        if not active():
            raise ReplayDenied('跟飞前台交接已取消或暂停。')
        if identify(hwnd) != identity:
            raise ReplayDenied('跟飞等待期间游戏窗口已变化，请重新开始。')
        current = foreground()
        if current != hwnd:
            if current and identify(current) is not None:
                raise ReplayDenied('切到了另一个游戏窗口，请重新开始。')
            activate(hwnd)
            manual_from = clock()+.30  # 先让前台请求生效，再提示手切。
    deadline = manual_from+FOCUS_WAIT_SECONDS
    stable_since = None
    shown = None
    while True:
        if not active():
            raise ReplayDenied('跟飞前台交接已取消或暂停。')
        if identify(hwnd) != identity:
            raise ReplayDenied('跟飞等待期间游戏窗口已变化，请重新开始。')
        current = foreground()
        if current != hwnd and current and identify(current) is not None:
            raise ReplayDenied('切到了另一个游戏窗口，请重新开始。')
        now = clock()
        if now >= deadline:
            raise ReplayDenied('跟飞等待超时：10 秒内未确认游戏在前台。')
        if current == hwnd:
            if stable_since is None:
                stable_since = now
            elif now-stable_since >= .20:
                if active() and identify(hwnd) == identity and foreground() == hwnd and clock() < deadline:
                    if revalidate is not None:
                        revalidate()
                    if active() and identify(hwnd) == identity and foreground() == hwnd and clock() < deadline:
                        return identity
                    shown = None
                stable_since = None
        else:
            stable_since = None
        remaining = math.ceil(deadline-now)
        if current != hwnd and now >= manual_from and remaining != shown:
            publish(f'请切回游戏 · 剩余 {remaining} 秒；等待期间不会发送按键')
            shown = remaining
        wait(min(.05, deadline-now))


_EVIDENCE_REASONS = {
    'position': '跟飞定位连续缺失或不可靠，未恢复',
    'heading': '跟飞实测朝向连续缺失或不可靠，未恢复',
    'phase': '跟飞未能重新确认空地阶段',
    'projection': '跟飞未能重新确认当前航段的位置或前进方向',
    'course': '跟飞实测朝向不能确认继续沿当前航段向前',
}


@dataclass(frozen=True)
class FollowPlan:
    timeline: object
    geometry: tuple
    distances: tuple
    walk: Edge
    vertical: tuple
    brake: Edge | None
    world: object
    room: ReplayRoom
    ppd: float
    invert: bool
    yaw_max_pixels: int = 360

    def distance_at(self, at):
        times = self.timeline.times
        i = min(len(times)-2, max(0, bisect_right(times, at)-1))
        f = min(1., max(0., (at-times[i])/(times[i+1]-times[i])))
        return self.distances[i]+f*(self.distances[i+1]-self.distances[i])


def route_digest(route):
    raw = route.to_dict() if hasattr(route, 'to_dict') else route
    return hashlib.sha256(json.dumps(raw, sort_keys=True, separators=(',', ':'), allow_nan=False).encode()).hexdigest()


def follow_config_digest(config):
    return route_digest(dict(config))


def validate_plan(plan, units):
    phases = tuple(dict.fromkeys(p['phase'] for p in plan.samples))
    require(phases in (('air',), ('ground','air')) and all(p['phase'] == 'air' for p in
            plan.samples[next((i for i,p in enumerate(plan.samples) if p['phase'] == 'air'),len(plan.samples)):]),
            '跟飞试用版只支持起飞后的连续飞行，不支持落地再起飞')
    require(not plan.required_points, '跟飞试用版暂不支持中途必达/停留动作')
    downs = [e for e in plan.edges if e.kind == 'down']
    walks = [e for e in downs if e.value == 'W']
    require(len(walks) == 1 and all(e.value in ('W', 'Space', 'Ctrl', 'S') for e in downs),
            '跟飞需一段连续 W，不支持中途横移、倒飞或分次前进')
    w = walks[0]
    vertical = tuple(e for e in downs if e.value in ('Space', 'Ctrl'))
    if phases[0] == 'ground':
        from src.tasks.input_track_replay import launch_envelope
        envelope = launch_envelope(plan, units)
        require(envelope and vertical and envelope[0] is vertical[0], '起飞阶段缺少可核验的连续 W+Space 手势')
    require(all((w.at <= e.at or e is vertical[0] and e.value == 'Space' and e.at < w.at < e.until
                 and w.at-e.at <= .75) and e.at < e.until <= w.until for e in vertical),
            '升降不在连续前进段内或与首段起飞不重叠')
    require(all(a.until <= b.at for a, b in zip(vertical, vertical[1:])), '升降证据重叠')
    brakes = [e for e in downs if e.value == 'S']
    require(len(brakes) <= 1 and all(w.until <= e.at and e.until-e.at <= .3 for e in brakes),
            '只支持末尾一次短刹车')
    require(math.dist(plan.raw_expected(w.at)[0],plan.raw_expected(0.)[0]) <= 3*units,
            '首段前进前位置不稳定；请从稳定出发点录制')
    return w, vertical, brakes[0] if brakes else None


def _vertical_schedule(timeline, raw, overlay, vertical):
    # 同面板速度下唯一时差就是裁掉的静止源前缀。不重编原轨，保留真实起飞 edge 身份。
    by_id = {row['id']:row for row in raw['intervals']}
    result = list(vertical)
    for edit in overlay['overrides']:
        source = by_id[edit['source_id']]
        matches = [i for i,e in enumerate(vertical) if e.value == source['key']
                   and abs(e.at+timeline.source_start-source['start']) < 1e-8
                   and abs(e.until+timeline.source_start-source['end']) < 1e-8]
        require(len(matches) == 1, '无法将升降编辑对应到原始独立按键')
        start = edit['start']-timeline.source_start
        require(start >= 0., '升降编辑不能落在原始起点之前')
        result[matches[0]] = replace(vertical[matches[0]], at=start, until=start+edit['seconds'], source_at=source['start'])
    require(all(a.until <= b.at+1e-8 for a,b in zip(result,result[1:])), '有效升降动作不能重叠或改变顺序')
    return tuple(result)


def prepare_route(route, world, config):
    require(not config.get('后台运行（实验）', False), '录制跟飞只支持前台')
    route = validate_route(route.to_dict() if hasattr(route, 'to_dict') else route, world)
    require(route.input_track is not None, '缺少完整录制；请使用手动录制保存路线')
    require(not any(p.recording_gap_before for p in route.waypoints), '航线含实际录制缺口')
    units = config.get('米↔单位换算')
    speed = config.get('飞行速度(单位)')
    require(type(units) in (int,float) and math.isfinite(units) and units > 0, '无效的地图换算')
    require(type(speed) in (int,float) and speed == route.input_track['reference_speed'], '请使用与录制相同的飞行面板速度')
    entries, tp = plan_authored_departure(route, world, units)
    require(tp is not None and entries, '没有可核对的路线出发点')
    room = ReplayRoom.freeze(world, speed, units)
    plan = compile_timeline(route.input_track, entries, air_speed=speed, ground_speed=config.get('地面速度(单位)'),
                            allowed=lambda a,b:segment_allowed(a,b,world), clearance=room.clearance)
    if route.departure_input:
        plan = replace(plan, ground_space_confirmed=True)  # validate_route 已检查绑定摘要。
    walk, vertical, brake = validate_plan(plan, units)
    if route.recorded_vertical:
        vertical = _vertical_schedule(plan, route.input_track, route.recorded_vertical, vertical)
        require(all(e.until <= walk.until+1e-8 for e in vertical), '升降编辑超出前进段')
    geometry = [(p['x'], p['y']) for p in plan.samples]
    # 保存的节点包含用户选定的平滑或局部编辑；升降仍从独立的源输入轨读。
    first_movement = min(walk.at, *(e.at for e in vertical)) if vertical else walk.at
    # 平滑后的首、次节点可能夹着两秒原地准备；不能插值出尚未按 W 的位移。
    prep = min(len(plan.times)-1, bisect_right(plan.times, first_movement))
    shape = [(prep, geometry[prep]), *((i, xy) for i, _, xy in plan.shape if i > prep)]
    for (i, a), (j, b) in zip(shape, shape[1:]):
        begin, end = plan.times[i], plan.times[j]
        for index in range(i, j+1):
            f = (plan.times[index]-begin)/(end-begin)
            geometry[index] = tuple(x+f*(y-x) for x,y in zip(a,b))
    source_origin = plan.raw_expected(0.)[0]
    require(math.dist(source_origin,geometry[0]) <= 3*units, '起点与原录制位置不符，请恢复起点附近的编辑')
    forward = next((p for p in geometry if math.dist(p,source_origin) >= 2*units), None)
    require(forward is not None and abs(angle_diff(bearing(*(x-o for x,o in zip(forward,source_origin))),
                                                    plan.origin_heading)) <= 85.,
            '跟飞起步方向与原录制不符；请调整起步段或重新录制')
    require(all(segment_allowed(a,b,world) for a,b in zip(geometry,geometry[1:])), '跟飞路线越出地图可用区')
    distances = [0.]
    for a,b in zip(geometry,geometry[1:]):
        distances.append(distances[-1]+math.dist(a,b))
    ppd = config.get('镜头转向灵敏度(像素/度)',15.)
    invert = config.get('镜头转向反向', False)
    require(type(ppd) in (int,float) and .1 <= ppd <= 50. and type(invert) is bool, '无效的镜头灵敏度或方向')
    yaw_max_pixels = config.get('镜头单次转向上限(像素)', 360)
    require(type(yaw_max_pixels) in (int, float) and 5 <= yaw_max_pixels <= 2000, '无效的镜头单次像素上限')
    result = FollowPlan(plan, tuple(geometry), tuple(distances), walk, vertical, brake, world, room, ppd, invert,
                        int(yaw_max_pixels))
    require(all(result.distance_at(e.until)-result.distance_at(e.at) > .25*units for e in vertical),
            '平滑或编辑后升降区间缺少可用的水平进度')
    return result


class _TurnDeferred(Exception):
    """An optional turn reached the commit gate too close to key release."""


_FOLLOW_CROSS_TRACK_M = 10.
_POSITION_RECALIBRATION_GRACE = .20
_HEADING_HOLD_SECONDS = 1.15
_FAILURE_BRAKE_SECONDS = .12
_OUTSIDE_TRACK = '实测位置超出当前航段纠偏范围'
_RECALIBRATION_START = 'recording_geometry_profile_current_geometry_disagreement'
_VERTICAL_START_ALLOWANCE_M = 6.


def _vertical_start_allowed(distance, start, end, units):
    return start <= distance < end and distance-start <= _VERTICAL_START_ALLOWANCE_M*units


class Progress:
    """从当前里程向前的小窗投影，不把最近的交叉支路当作已走过。"""
    def __init__(self, plan, units):
        self.plan, self.units = plan, units
        self.distance = plan.distance_at(plan.walk.at)
        self.previous = None

    def point(self, s):
        distances, xy = self.plan.distances, self.plan.geometry
        i = min(len(distances)-2, max(0, bisect_right(distances,s)-1))
        length = distances[i+1]-distances[i]
        fraction = min(1., max(0., (s-distances[i])/length)) if length else 0.
        return tuple(a+fraction*(b-a) for a,b in zip(xy[i],xy[i+1]))

    def observe(self, fix, *, advance=True, reanchor=False, reconcile=False, verified_limit=None):
        units, plan = self.units, self.plan
        previous = None if reanchor else self.previous
        moved = math.dist(fix.xy,previous.xy) if previous is not None else 0.
        course = None
        if previous is not None and moved >= .6*units:
            course = bearing(*(c-p for c,p in zip(fix.xy,previous.xy)))
        lo, hi = max(0.,self.distance-2.*units), self.distance+min(moved+1.5*units,6.*units)
        if previous is not None and moved >= .6*units:
            require(moved <= (math.hypot(fix.sigma,previous.sigma)/units+2.5+25*(fix.stamp-previous.stamp))*units,
                    '位移跳变，无法确认有序进度')
        if reanchor or reconcile:
            # 只复核同一路段的短缺帧，不在全路搜索。
            hi = self.distance+6.*units
            if verified_limit is not None:
                hi = max(hi,verified_limit)
        candidates = []
        for i in range(max(0,bisect_right(plan.distances,lo)-1),len(plan.geometry)-1):
            a,b = plan.distances[i:i+2]
            if a > hi:
                break
            if b <= a or b < lo:
                continue
            f,_,length = project(fix.xy,*plan.geometry[i:i+2])
            s = max(a, lo, min(b, hi, a+f*length))
            p = self.point(s)
            heading = bearing(*(y-x for x,y in zip(plan.geometry[i],plan.geometry[i+1])))
            if course is not None and abs(angle_diff(course,heading)) > 95.:
                continue
            candidates.append((math.dist(fix.xy,p),abs(s-self.distance),s))
        require(candidates, '未取得沿当前航段的可信前进方向')
        offset, _, s = min(candidates)
        require(offset+fix.sigma <= _FOLLOW_CROSS_TRACK_M*units, _OUTSIDE_TRACK)
        if advance and previous is not None and moved >= .18*units:
            self.distance = max(self.distance,s)
        if previous is None or moved >= .18*units:
            self.previous = fix
        return offset

    def lookahead(self, target, *, bend=0.):
        # 前视始终从当前有序里程向前；只在接近明显转角时提前看弯，不扩大偏航接受范围。
        if bend:
            return (9., 7., 5., 3., 1.5)
        tail = self.point(self.distance)
        near = self.point(min(target,self.distance+3*self.units))
        far = self.point(min(target,self.distance+9*self.units))
        d1 = tuple(b-a for a,b in zip(tail,near))
        d2 = tuple(b-a for a,b in zip(tail,far))
        if math.hypot(*d1) >= self.units and math.hypot(*d2) >= 2*self.units:
            turn = abs(angle_diff(bearing(*d2),bearing(*d1)))
            if turn >= 14.:
                return (9., 7., 5., 3., 1.5)
        return (5., 3., 1.5)

    def straight_course(self, target):
        a, b, c = (self.point(min(target, self.distance+s*self.units)) for s in (0., 3., 9.))
        if math.dist(a,b) < 2.*self.units or math.dist(b,c) < 4.*self.units:
            return None
        near = bearing(b[0]-a[0], b[1]-a[1])
        far = bearing(c[0]-b[0], c[1]-b[1])
        return far if abs(angle_diff(far,near)) <= 12. else None

    def bend(self, target):
        a, b, c, d = (self.point(min(target, self.distance + s * self.units)) for s in (0., 3., 8., 13.))
        if math.dist(a, b) < 1.5 * self.units or math.dist(c, d) < 2. * self.units:
            return 0.
        near = bearing(*(y-x for x,y in zip(a,b)))
        far = bearing(*(y-x for x,y in zip(c,d)))
        turn = angle_diff(far, near)
        return turn if 35. <= abs(turn) <= 130. else 0.

    def aim_heading(self, fix, aim):
        delta = tuple(g-x for g,x in zip(aim,fix.xy))
        if math.hypot(*delta) < .3*self.units:
            return fix.heading
        heading = bearing(*delta)
        require(abs(angle_diff(heading,fix.heading)) <= 100., '前视点不在可控转向范围内，不回头追点')
        return heading

    def return_heading(self, heading, course):
        # 直段向前并线，不把横偏直接换成大角度回头追点。
        if course is None:
            return heading
        correction = angle_diff(heading, course)
        return (course+max(-25., min(25., correction))) % 360.

    def steering(self, fix, heading, cap):
        degree_limit = (max(1, round(6*self.plan.ppd)) if cap <= 6. else math.floor(cap*self.plan.ppd))
        limit = min(self.plan.yaw_max_pixels, degree_limit)
        correction = yaw_pixels(heading, fix.heading, self.plan.ppd, max_pixels=limit, deadband_deg=3.)
        return -correction if self.plan.invert else correction


class _YawResponse:
    """仅对同向急弯增加单包授权；不把软件回执当作游戏响应。"""
    def __init__(self):
        self.last = None
        self.receipt_at = -math.inf
        self.headings = deque(maxlen=12)

    @staticmethod
    def confident(fix):
        return fix.heading_sigma is not None and 0 < fix.heading_sigma <= 4.

    def clear(self):
        self.last = None
        self.headings.clear()

    def remember(self, fix, now):
        if self.confident(fix) and now-fix.stamp <= .14:
            self.headings.append(fix)
        else:
            self.headings.clear()

    def straight_error(self, fix, now, error):
        # 只减去朝目标转动的趋势，不据此反向发包或加大转向量。
        if fix.stamp <= self.receipt_at:
            return 0., None, 'before_receipt'
        if not self.confident(fix) or now-fix.stamp > .14:
            return error, None, None
        previous = next((p for p in self.headings if .09 <= fix.stamp-p.stamp <= .26), None)
        if previous is None:
            return error, None, None
        delta = angle_diff(fix.heading, previous.heading)
        if abs(delta) < math.hypot(fix.heading_sigma, previous.heading_sigma):
            return error, None, None
        rate = delta/(fix.stamp-previous.stamp)
        if rate*error <= 0.:
            return error, rate, None
        lead = min(12., .24*abs(rate))
        remaining = math.copysign(max(0., abs(error)-lead), error)
        return remaining, rate, 'already_turning' if abs(remaining) < 3. <= abs(error) else None

    def cap(self, fix, now, error, bend):
        prev = self.last
        if (prev is None or not self.confident(fix) or not prev['confident']
                or not .025 <= fix.stamp-prev['receipt_at'] <= .34 or now-fix.stamp > .14):
            return 6.
        delta = angle_diff(fix.heading, prev['heading'])
        prev.setdefault('response', dict(captured_at=fix.stamp, heading=fix.heading, delta=delta))
        if (prev['bend'] * bend <= 0 or prev['error'] * error <= 0 or error * bend <= 0
                or prev['nominal'] * error <= 0 or min(abs(error), abs(prev['error'])) < 15.):
            return 6.
        same_way = delta * math.copysign(1., error)
        if not max(2., math.hypot(fix.heading_sigma, prev['heading_sigma'])) <= same_way <= abs(prev['nominal']) + 4.:
            return 6.
        # 有残余转向预算：不把上一包尚未看到的整段转角再发一次。
        remaining = max(0., abs(prev['nominal']) - same_way)
        return max(6., min(15., abs(error) - remaining - 3.))


def follow(plan, owner, observer, first, *, units, report, clock, wait=time.sleep, watch=True):
    """使用原录制起点门及前台所有者；续租仅由独立原生证据产生。"""
    from src.tasks.input_track_replay import launch_envelope
    source = plan.timeline
    start = clock()
    cutoff = min(owner.deadline, start+max(10., source.duration*1.7+3.))
    report['deadline_s'] = cutoff-start
    w, pending, next_action = plan.walk, None, 0
    progress = Progress(plan, units)
    rows, yaw_rows = [], []
    report.update(mode='recorded_follow', source_duration=source.duration, vertical_actions=rows,
                  corrections=yaw_rows, raw_mouse_replayed=False)
    ground = first.phase == 'ground'
    launch = launch_envelope(source, units) if ground else None
    require(first.phase in ('air','ground') and (not ground or launch is not None),
            '现场在地面且录制缺少连续 W+Space 起飞依据；请从实际起飞前重新录制')
    if launch:
        require(launch[0] is plan.vertical[0], '起飞必须由第一段原始 Space 建立')
    require(ground or not getattr(source, 'samples', ()) or source.samples[0]['phase'] == 'air',
            '录制从地面起飞，但现场已经在空中；请从原出发点重试')
    launch_deadline = max(w.at, launch[0].at)+1.6+start if launch else -math.inf
    if launch:
        owner.hold_until = min(owner.hold_until, launch_deadline)
        owner.hold_expiry_reason = '未在原起飞手势范围内确认离地'
    observe_control = getattr(observer, 'observe_control', observer.observe)
    observe_follow = getattr(observer, 'observe_follow', None)
    airborne = not ground
    walked = False
    endpoint = []
    last_fix = first
    progress_at = (progress.distance,start)
    last_yaw = -math.inf
    yaw = _YawResponse()
    yaw_holds = deque(maxlen=32)
    missing = None
    reanchored = False
    counts = Counter()
    lease_events = deque(maxlen=32)
    observation_report = report['observations'] = dict(skipped=counts, recovered=0)
    position_until = world_until = min(first.expires, cutoff)
    recalibration = False
    heading_hold = None
    last_control = None
    last_heading_miss = None
    last_outside = None
    finished_w = False
    brake_started = False
    target = plan.distance_at(w.until)
    brake_at = plan.distance_at(plan.brake.at) if plan.brake is not None else None
    tail_budget = max(2.5, source.duration-w.until+.65)
    key_deadline = math.nextafter(cutoff, -math.inf)

    def room(fix, aim=None):
        radius = fix.sigma+.4*units
        if not plan.room.clearance(fix.xy) > radius:
            return False
        if aim is None:
            return True
        if not segment_allowed(fix.xy,aim,plan.world):
            return False
        return all(plan.room.clearance(tuple(a+i/8*(b-a) for a,b in zip(fix.xy,aim))) > radius
                   for i in range(1,9))

    def lease_event(event, stamp=None, seq=None, *, issue=None):
        lease_events.append(dict(event=event, captured_at=stamp, frame_seq=seq, evaluated_at=clock(),
                                 position_until=position_until, world_until=world_until,
                                 valid_until=owner.valid_until, issue=issue))

    def refresh_world(stamp, seq):
        nonlocal world_until
        # 刷新世界证据只保当前 W 的旧位置许可，不消费升降、转向或新动作窗口。
        if not (walked and airborne and not finished_w and owner.allowed()):
            return
        with owner.lock:
            now = clock()
            if (owner.error is not None or now >= min(owner.valid_until, cutoff, owner.hold_until)
                    or owner.suspended or 'W' not in owner.held
                    or not 0 <= now-stamp < .55 or stamp+.65 <= world_until):
                return
            world_until = stamp+.65
            owner.valid_until = min(position_until, world_until, cutoff)
        lease_event('world_refreshed', stamp, seq)

    def hold_for_recalibration():
        nonlocal position_until, recalibration
        sample = getattr(observer, 'follow_position_miss', None)
        if (not callable(observe_follow) or not walked or not airborne or finished_w or recalibration
                or not isinstance(sample, tuple) or len(sample) != 3 or sample[2] != _RECALIBRATION_START
                or not owner.allowed()):
            return
        stamp, seq, reason = sample
        with owner.lock:
            now = clock()
            if (owner.error is not None or owner.suspended or 'W' not in owner.held
                    or now >= min(owner.valid_until, owner.hold_until, cutoff)
                    or not last_fix.stamp < stamp <= now or now-stamp >= .38):
                return
            # 给重新建档多两百毫秒，只保持原按键。重复拒绝不能滚动延时。
            position_until += _POSITION_RECALIBRATION_GRACE
            owner.valid_until = min(position_until, world_until, cutoff)
            recalibration = True
        lease_event('recalibration_hold', stamp, seq, issue=reason)

    def straight_hold_projection(fix):
        if heading_hold is None:
            return None
        a,b,course,furthest,end_m,action_window = heading_hold
        fraction, on_line, length = project(fix.xy,a,b)
        dx,dy = b[0]-a[0],b[1]-a[1]
        along = ((fix.xy[0]-a[0])*dx+(fix.xy[1]-a[1])*dy)/length
        if (not 0. < along < length or length*(furthest-fraction) > .6*units
                or math.dist(fix.xy,on_line)+fix.sigma > 3.5*units or not room(fix,b)):
            return None
        return fraction,length,course,action_window

    def hold_straight_without_arrow(fix):
        nonlocal heading_hold, position_until
        if not (walked and airborne and not finished_w and pending is None and last_control is not None
                and fix.world_stamp is not None and owner.allowed()):
            return
        base = last_control
        limit = base.stamp + _HEADING_HOLD_SECONDS
        if clock() >= limit:
            return
        if heading_hold is None:
            until = progress.distance + 12.*units
            action_window = False
            if next_action < len(plan.vertical):
                action = plan.vertical[next_action]
                due = plan.distance_at(action.at)
                if until >= due:
                    if due <= progress.distance:
                        return
                    until = min(until,plan.distance_at(action.until),due+_VERTICAL_START_ALLOWANCE_M*units)
                    action_window = True
            if until >= target:
                return
            start_xy, end_xy = progress.point(progress.distance), progress.point(until)
            if math.dist(start_xy,end_xy) < (5. if action_window else 11.)*units or not room(fix,end_xy):
                return
            course = bearing(end_xy[0]-start_xy[0],end_xy[1]-start_xy[1])
            if abs(angle_diff(base.heading,course)) > 18.:
                return
            if any(math.dist(point, project(point,start_xy,end_xy)[1]) > .6*units
                   for point in (progress.point(progress.distance+(until-progress.distance)*i/6) for i in range(1,6))):
                return
            heading_hold = (start_xy,end_xy,course,0.,until,action_window)
        projected = straight_hold_projection(fix)
        if projected is None:
            return
        a,b,course,furthest,until,action_window = heading_hold
        fraction,length,_,_ = projected
        catchup = (fix.xy[0]-base.xy[0],fix.xy[1]-base.xy[1])
        moved = math.hypot(*catchup)
        if (length*(1.-fraction) < (.5 if action_window else 2.)*units
                or moved < max(.8*units,math.hypot(fix.sigma,base.sigma))
                or abs(angle_diff(bearing(*catchup),course)) > 18.):
            return
        with owner.lock:
            now = clock()
            if (owner.error is not None or owner.suspended or 'W' not in owner.held
                    or now >= min(owner.valid_until, owner.hold_until, cutoff, limit)):
                return
            heading_hold = (a,b,course,max(fraction,furthest),until,action_window)
            new_until = min(limit, fix.stamp+.28)
            if new_until <= position_until:
                return True
            position_until = new_until
            owner.valid_until = min(position_until, world_until, cutoff)
        lease_event('heading_hold',fix.stamp,fix.frame_seq,issue='fresh_straight_motion_only')
        return True

    def verified_straight_limit(fix):
        if heading_hold is None or heading_hold[3] == 0.:
            return None
        projected = straight_hold_projection(fix)
        if projected is None or abs(angle_diff(fix.heading,projected[2])) > 25.:
            return None
        return heading_hold[4]

    def renew(fix):
        nonlocal missing, reanchored, position_until, world_until, recalibration, heading_hold, last_control, last_outside
        world = fix.stamp if fix.world_stamp is None else fix.world_stamp
        with owner.lock:
            require(owner.error is None and clock() < owner.valid_until, owner.error or '跟飞观测租期已过')
            position_until = fix.stamp+.65
            recalibration = False
            heading_hold = None
            last_control = fix
            last_outside = None
            world_until = max(world_until, world+.65)
            owner.valid_until = min(position_until, world_until, cutoff)
        if missing is not None:
            lease_event('recovered', fix.stamp, fix.frame_seq, issue=missing)
            missing, reanchored = None, False
            observation_report['recovered'] += 1

    def down(key, seconds=None):
        now = clock()
        # W 使用同一个绝对截止，不把另一次取时算出的剩余时长加到 now 上。
        end = key_deadline if key == 'W' else now+seconds
        require(now < end <= key_deadline, '剩余跟飞时间不足完成原动作')
        row = {}
        owner.apply(Edge(0.,'down',key,until=end-now), now, row,
                    phase_ok=lambda: key in ('W','S') or key == 'Space' and launch is not None and next_action == 0
                    or 'W' in owner.held)
        return row['send_at'], end

    def release(key, end):
        if key in owner.releasing:
            owner._release(key, end, wait=True)
        row = {}
        owner.release_receipt(key,row,end)
        require(row.get('state') == 'sent', '原动作松键未确认：'+key)
        return row

    def brake_on_rejection(reason):
        seconds = _FAILURE_BRAKE_SECONDS
        if not seconds:
            return
        row = report['failure_brake'] = dict(reason=reason, status='skipped', requested_seconds=seconds,
                                            frame_seq=fix.frame_seq if fix is not None else None)
        # 不在已取消、失焦、定位失效或输入状态未知之后重新取得输入权。
        if (not walked or not airborne or finished_w or fix is None or fix.phase != 'air'
                or fix.world_stamp is None or not room(fix) or 'W' not in owner.held):
            row['skip_reason'] = '未确认正在安全的空中控制状态'
            return
        sent = {}
        stopping = False
        try:
            owner.check()
            now = clock()
            if (not 0. <= now-fix.stamp < .18 or not 0. <= now-fix.world_stamp < .45
                    or now+seconds+.025 >= min(owner.valid_until,owner.hold_until,cutoff)):
                row['skip_reason'] = '新鲜观测不足以完成刹车脉冲'
                return
            row['before_brake'] = {}
            stopping = True
            for key in tuple(owner.held):
                record = owner._release(key,wait=True)
                require(record is not None and record.get('state') == 'sent', '刹车前松键未确认')
                row['before_brake'][key] = record['send_at']
                if pending is not None and pending[0].value == key:
                    _, pressed, _, action_row = pending
                    action_row.update(released=True, interrupted_by_brake=True,
                                      held_seconds=record['send_at']-pressed)
            owner.check()
            at = clock()
            require(at+seconds+.015 < min(owner.valid_until,owner.hold_until,cutoff), '刹车窗口已过')
            owner.apply(Edge(0.,'down','S',until=seconds),at,sent,
                        phase_ok=lambda: not owner.held and not owner.releasing and clock()-fix.stamp < .18
                        and clock()-fix.world_stamp < .45)
            row.update(status='sent', send_at=sent['send_at'])
            end = at+seconds
            wait(max(0.,end-clock()))
            owner.check()
            receipt = release('S',end)
            row.update(status='released', release_at=receipt['send_at'], held_seconds=receipt['send_at']-sent['send_at'])
            return True
        except Exception as exc:
            if 'send_at' in sent and row['status'] != 'sent':
                row.update(status='unconfirmed', send_at=sent['send_at'])
            row['detail'] = str(exc)
            return stopping or owner.error is not None

    def stop_with_brake(reason):
        brake_on_rejection(reason)
        raise ReplayDenied(reason)

    def brake_before_heading_expiry(fix, previous):
        # 两次有效定位仍显示在移动，但没有方向可用于续飞。只在许可将到期时留出一次刹车窗口。
        base = last_control
        seconds = _FAILURE_BRAKE_SECONDS
        now = clock()
        remaining = owner.valid_until-now
        if (not seconds or base is None or previous is None or now-base.stamp < .40
                or not seconds+.025 < remaining <= seconds+.12
                or pending is not None or finished_w or not .0 < fix.stamp-previous.stamp <= .20):
            return False
        dx,dy = fix.xy[0]-base.xy[0],fix.xy[1]-base.xy[1]
        moved = math.hypot(dx,dy)
        sigma = math.hypot(fix.sigma,base.sigma)
        if (not max(1.5*units,sigma) <= moved <= 18.*units*(fix.stamp-base.stamp)+sigma
                or abs(angle_diff(bearing(dx,dy),base.heading)) > 45.
                or math.dist(fix.xy,previous.xy) > (1.+18.*(fix.stamp-previous.stamp))*units):
            return False
        return brake_on_rejection(_EVIDENCE_REASONS['heading'])

    def defer_turn(now):
        if (now-last_yaw < .12-1e-9 or now-fix.stamp > (.14 if cap > 6. else .38)
                or pending is not None and (pending[0].value not in owner.held or pending[2]-now <= .04)):
            raise _TurnDeferred

    def skip(kind):
        nonlocal missing, reanchored, last_heading_miss
        if kind != 'heading':
            last_heading_miss = None
        counts[kind] += 1
        missing, reanchored = kind, False
        yaw.clear()
        endpoint.clear()
        native = getattr(observer, 'diagnostics', {}).get('last', {})
        stamp = fix.stamp if fix is not None else native.get('stamp')
        seq = fix.frame_seq if fix is not None else native.get('frame_seq')
        detail = (native.get('soft_miss') if fix is None else native.get('heading_reason') if kind == 'heading' else None)
        lease_event('skipped', stamp, seq, issue=f'{kind}: {detail}' if detail else kind)

    def reject_projection(exc):
        nonlocal last_outside
        detail = str(exc)
        observation_report['last_projection_issue'] = detail
        previous_outside = last_outside if missing == 'projection' else None
        last_outside = fix if detail.endswith(_OUTSIDE_TRACK) else None
        skip('projection')
        # 仍有连续、可信的原生位置，但已走出巡航包络；在旧许可到期前刹停，不把它当作续飞依据。
        if (last_outside is None or previous_outside is None or last_control is None
                or fix.stamp-last_control.stamp < .15
                or not 0. < fix.stamp-previous_outside.stamp < .25
                or math.dist(fix.xy,previous_outside.xy) > (1.+18.*(fix.stamp-previous_outside.stamp))*units):
            return
        reason = _EVIDENCE_REASONS['projection']
        if brake_on_rejection(reason):
            raise ReplayDenied(reason) from exc

    def check_owner():
        try:
            owner.check()
        except ReplayDenied as exc:
            if missing and '位置心跳或起步证据租期过期' in str(exc) and owner.release_error is None:
                raise ReplayDenied(_EVIDENCE_REASONS[missing]) from exc
            raise

    owner.valid_until = min(position_until, world_until, cutoff)
    fix = first
    try:
        if watch:
            owner.watcher.start()
        while True:
            check_owner()
            require(clock() < cutoff, '跟飞超过本次时限')
            fix = None  # 观察抛错时不把上一候选记成本次失败帧。
            fix = observe_follow(refresh_world) if callable(observe_follow) else observe_control()
            now = clock()
            if fix is None:
                skip('position')
                hold_for_recalibration()
            check_owner()
            if fix is None:
                wait(.005)
                continue
            require(fix.stamp > last_fix.stamp and fix.token == first.token
                    and (fix.frame_id is None or last_fix.frame_id is None or fix.frame_id > last_fix.frame_id),
                    '录制跟飞定位帧重复或所属运行已变化')
            last_fix = fix
            if (fix.source != 'input_track_sift' or not all(math.isfinite(v) for v in fix.xy)
                    or not 0 <= now-fix.stamp < .38 or not 0 <= fix.sigma <= 4*units
                    or fix.world_stamp is not None and not 0 <= now-fix.world_stamp < .55):
                skip('position')
                continue
            confirming_launch = fix.phase == 'air' and not airborne
            if confirming_launch and (next_action == 0 or pending is None or fix.stamp < pending[1]):
                skip('phase')
                continue
            if fix.phase != 'air' and (fix.phase != 'ground' or airborne):
                skip('phase')
                continue
            require(room(fix), '实测位置缺少地图边界余量')
            if fix.heading is None or not math.isfinite(fix.heading):
                skip('heading')
                holding = hold_straight_without_arrow(fix)
                if (holding and now-last_control.stamp >= _HEADING_HOLD_SECONDS-.23
                        and owner.valid_until-clock() > .145):
                    stop_with_brake(_EVIDENCE_REASONS['heading'])
                if not holding and brake_before_heading_expiry(fix,last_heading_miss):
                    raise ReplayDenied(_EVIDENCE_REASONS['heading'])
                last_heading_miss = fix
                projected = straight_hold_projection(fix)
                if (projected is not None and projected[3] and heading_hold[3] > 0.
                        and projected[1]*(1.-projected[0]) <= .5*units):
                    stop_with_brake('跟飞朝向未恢复，已到升降窗口边缘，不补发')
                continue
            last_heading_miss = None
            verified_limit = verified_straight_limit(fix) if missing is not None else None
            if missing is not None and heading_hold is not None and heading_hold[3] > 0. and heading_hold[5] and verified_limit is None:
                stop_with_brake('跟飞恢复位置已离开原升降窗口，不补发')
            if missing is not None and not reanchored:
                # 恢复首帧只建立本段锚点，不把缺帧期间的位移算成连续前进。
                if walked and airborne:
                    try:
                        progress.observe(fix, advance=False, reanchor=True, verified_limit=verified_limit)
                    except ReplayDenied as exc:
                        reject_projection(exc)
                        continue
                reanchored = True
                lease_event('anchor_only', fix.stamp, fix.frame_seq, issue=missing)
                continue
            if confirming_launch:
                with owner.lock:
                    require(owner.error is None and clock() < owner.hold_until,
                            owner.error or owner.hold_expiry_reason)
                    owner.hold_until = math.inf
                    airborne = True
            if walked and not finished_w:
                require('W' in owner.held, '前进已松开，不自动补按')
            if not walked and now >= start+w.at:
                require(abs(angle_diff(fix.heading,source.origin_heading)) <= 20., '跟飞起步实测朝向已改变')
                require(math.dist(fix.xy, progress.point(progress.distance)) <= 3*units,
                        '跟飞离开原始起步范围')
                if not airborne and launch is None:
                    raise ReplayDenied('缺少起飞依据')
                renew(fix)
                down('W')
                walked = True
                progress_at = (progress.distance,now)
            if ground and (not airborne or next_action == 0):
                require(math.dist(fix.xy,progress.point(progress.distance)) <= 3*units,
                        '跟飞起飞前离开原始起步范围')
                renew(fix)
                observer.accept(fix)
                if next_action == 0 and (walked or launch[0].at < w.at) and now >= start+launch[0].at:
                    require(abs(angle_diff(fix.heading,source.origin_heading)) <= 20.
                            and math.dist(fix.xy,progress.point(progress.distance)) <= 3*units,
                            '跟飞起飞前位置或朝向已改变')
                    action = plan.vertical[0]
                    sent,end = down(action.value,action.until-action.at)
                    row = dict(key=action.value, source_at=action.at, seconds=action.until-action.at, launch=True)
                    rows.append(row)
                    pending = action,sent,end,row
                    next_action += 1
                if now >= launch_deadline:
                    raise ReplayDenied('未在原起飞手势范围内确认离地')
                continue
            if not walked:
                renew(fix)
                continue
            previous_distance, previous_fix = progress.distance, progress.previous
            if finished_w and fix.stamp <= endpoint_started:
                continue
            try:
                offset = progress.observe(fix, reconcile=reanchored and (finished_w or 'W' in owner.held),
                                          verified_limit=verified_limit)
            except ReplayDenied as exc:
                reject_projection(exc)
                continue
            dx, cap = 0, 6.
            at_w_end = progress.distance >= target-.35*units and math.dist(fix.xy,progress.point(target)) <= 2*units
            if not finished_w and not at_w_end:
                bend = progress.bend(target)
                course = None if bend else progress.straight_course(target)
                lengths = (9., 7., 5., 3., 1.5) if course is not None else progress.lookahead(target, bend=bend)
                for length in lengths:
                    aim = progress.point(min(target,progress.distance+length*units))
                    if room(fix,aim):
                        if length < 9.:
                            bend = 0.  # 远弦净空不够时，短弦只使用原有力度。
                        if length < 7.:
                            course = None
                        break
                else:
                    stop_with_brake('当前纠偏路径缺少地图边界余量')
                try:
                    aim_heading = progress.aim_heading(fix, aim)
                    heading = progress.return_heading(aim_heading, course)
                    error = angle_diff(heading, fix.heading)
                    command_error, rate = error, None
                    # 急弯的大误差仍按原力度；接近出口时才按实测转速收力。
                    if course is not None or bend and abs(error) <= 28.:
                        command_error, rate, held_for = yaw.straight_error(fix, now, error)
                        if held_for is not None:
                            yaw_holds.append(dict(frame_seq=fix.frame_seq, captured_at=fix.stamp,
                                                  error=error, rate=rate, reason=held_for))
                    cap = yaw.cap(fix, now, error, bend)
                    dx = progress.steering(fix, (fix.heading+command_error) % 360., cap)
                    yaw.remember(fix, now)
                except ReplayDenied:
                    progress.distance, progress.previous = previous_distance, previous_fix
                    skip('course')
                    continue
            if pending is not None and (pending[0].value not in owner.held or now >= pending[2]):
                action, sent, end, row = pending
                receipt = release(action.value, end)
                row.update(released=True, held_seconds=receipt['send_at']-sent,
                           post_release_offset_m=(progress.distance-plan.distance_at(action.until))/units)
                pending = None
            recovered_frame = reanchored
            renew(fix)
            observer.accept(fix)
            observer.publish(fix,now-start)
            if not finished_w:
                if pending is not None and progress.distance > plan.distance_at(pending[0].until)+6*units:
                    stop_with_brake('升降已越出源动作空间范围；松键停止，不延时补做')
                if progress.distance >= progress_at[0]+.7*units:
                    progress_at = (progress.distance,now)
                if now-progress_at[1] > 1.25:
                    stop_with_brake('输入轨回放：跟飞失去实测前进进度')
                if next_action < len(plan.vertical) and pending is None:
                    action = plan.vertical[next_action]
                    due = plan.distance_at(action.at)
                    if progress.distance >= due:
                        action_end = plan.distance_at(action.until)
                        report['vertical_start'] = dict(key=action.value, source_at=action.at, frame_seq=fix.frame_seq,
                            start_m=due/units, end_m=action_end/units, observed_m=progress.distance/units,
                            recovered_frame=recovered_frame, allowance_m=_VERTICAL_START_ALLOWANCE_M)
                        if not _vertical_start_allowed(progress.distance,due,action_end,units):
                            stop_with_brake(f'输入轨回放：已越过源 {action.value} 升降开始窗口，不补发')
                        sent,end = down(action.value,action.until-action.at)
                        row = dict(key=action.value, source_at=action.at, seconds=action.until-action.at,
                                   press_offset_m=(progress.distance-due)/units, recovered_frame=recovered_frame)
                        if action.source_at is not None:
                            row.update(recorded_vertical_edited=True, original_track_at=action.source_at,
                                       trigger_track_at=action.at+getattr(source, 'source_start', 0.))
                        rows.append(row)
                        pending = action,sent,end,row
                        next_action += 1
                if at_w_end and pending is None:
                    require(next_action == len(plan.vertical), '末段升降尚未完成，不在终点补做')
                    require(owner._release('W',wait=True) is not None, '末段停止前进未确认')
                    w_receipt = release('W',key_deadline)
                    finished_w = True
                    endpoint_started = w_receipt['receipt_at']
                    terminal_evidence_after = endpoint_started
                    report['tail'] = dict(w_released_at=w_receipt['send_at']-start)
                    continue
                if pending is not None:
                    require(progress.distance <= target+2*units, '末段升降未松开且超过前进收尾范围')
                if dx and now-last_yaw >= .12-1e-9:
                    row = {}
                    try:
                        defer_turn(clock())
                        owner.apply(Edge(0.,'turn',(dx,0)), clock(), row, phase_ok=lambda: 'W' in owner.held,
                                    defer_near_release=defer_turn)
                    except _TurnDeferred:
                        if row.get('send_at') is not None:
                            raise
                        report['deferred_turns'] = report.get('deferred_turns',0)+1
                        continue
                    finally:
                        if 'send_at' in row:
                            details = dict(at=now-start, pixels=dx, cross_track_m=offset/units,
                                           captured_at=fix.stamp, frame_seq=fix.frame_seq,
                                           heading=fix.heading, heading_sigma=fix.heading_sigma, aim=heading,
                                           chord_heading=aim_heading, error=error, bend=bend, cap=cap, command_error=command_error,
                                           straight_course=course, heading_rate=rate, lookahead_m=length,
                                           saturated=abs(dx) < round(abs(command_error)*plan.ppd),
                                           nominal=(-1 if not plan.invert else 1)*dx/plan.ppd,
                                           confident=yaw.confident(fix), send_at=row['send_at'],
                                           receipt_at=row.get('receipt_at'), state=row['state'])
                            if len(yaw_rows) < 256:
                                yaw_rows.append(details)
                    last_yaw = row['send_at']
                    yaw.receipt_at = row['receipt_at']
                    yaw.last = details
                continue
            require(now-endpoint_started < tail_budget, '终点位置未得到多帧确认')
            if not brake_started and plan.brake is not None:
                brake_seconds = plan.brake.until-plan.brake.at
                brake_delay = plan.brake.at-w.until
                require(now-endpoint_started <= brake_delay+.65, '滑行期间未确认原刹车位置，未派发刹车')
                require(progress.distance <= brake_at+3*units, '已越过原刹车位置，未派发刹车')
                if (progress.distance < brake_at-1.25*units
                        or math.dist(fix.xy,progress.point(brake_at)) > 3*units):
                    continue
                _, brake_end = down('S',brake_seconds)
                brake_started = True
                report['tail'].update(brake_started_at=now-start, brake_offset_m=(progress.distance-brake_at)/units)
                continue
            if brake_started and 'S' in owner.held:
                continue
            if brake_started and not report.get('brake_confirmed'):
                terminal_evidence_after = release('S',brake_end)['receipt_at']
                report['brake_confirmed'] = True
                continue
            if fix.stamp > terminal_evidence_after and math.dist(fix.xy,plan.geometry[-1]) <= 6*units:
                endpoint.append(fix.stamp)
                if len(endpoint) >= 3 and endpoint[-1]-endpoint[0] >= .12:
                    report.update(status='complete', progress_m=progress.distance/units)
                    return dict(status='complete', pulses=1+len(rows)+len(yaw_rows), waypoints=len(plan.geometry), passed=[])
            else:
                endpoint.clear()
    except Exception as exc:
        owner.abort(str(exc))
        reason = str(exc)
        report.update(status='rejected', reason=reason, progress_m=progress.distance/units)
        if owner.error and owner.error != reason:
            report['owner_error'] = owner.error
        if missing:
            observation_report['last_missing'] = missing
        lease_event('stopped', fix.stamp if fix is not None else None,
                    fix.frame_seq if fix is not None else None, issue=owner.error)
        raise
    finally:
        observation_report['lease_events'] = list(lease_events)
        report['yaw_holds'] = list(yaw_holds)
        try:
            owner.close()
        except Exception as exc:
            report['cleanup_error'] = str(exc)
            if report.get('status') != 'rejected':
                raise
        finally:
            if owner.release_error:
                report['release_error'] = owner.release_error
