"""手动巡航观测；只存相对时间、方向组合和同帧世界坐标，不保留原始键流或图像。"""
from __future__ import annotations

import math
from bisect import bisect_left, bisect_right
from collections import Counter, defaultdict
from copy import deepcopy
from itertools import groupby
from types import SimpleNamespace
from uuid import uuid4

from src.map.patrol_routes import RouteError, validate_route
from src.map.input_track import MAX_TURNS, number
from src.map.input_origin import ORIGIN_ISSUE, OriginWindow, track_origin
from skibo.recording_input_track import build_track

MODES = ('双击空格', '长按空格')
HORIZONTAL = ('W', 'A', 'S', 'D')
VERTICAL = ('Space', 'Ctrl')
MAX_TIME = 1800.
MAX_POINTS = 4096
MAX_INTERVALS = 2048
MAX_CHANGES = 2048
FIX_GAP = 5.0
KEY_GAP = .16


class FullTrace(Exception):
    pass


def idle():
    return dict(session_id=None, route_id=None, map_id=None, status='idle', stage='未录制', elapsed=0., seq=0,
                points=[], heading=None, actions=[], issues=[], takeoff_mode='')


def _geometry(xy, pins, smoothing):
    """在固定点之间独立消抖、做 RDP；返回保留的观测下标和几何副本，不改原测量。"""
    strength = smoothing / 100.
    tolerance = .15 + 4.7 * strength
    # 有界邻域：对称三点低通能消除逐帧正负交替；不能把孤立的大跳点拉过整段。
    passes = 0 if not smoothing else 1 + smoothing // 40
    radius = 12 * strength
    shape = xy.copy()
    bounds = sorted(pins)
    keep = set(pins)
    for low, high in zip(bounds, bounds[1:]):
        # 三四个实测点不足以分辨周期锯齿和真实短折返，仅做线段距离抽稀。
        rounds = passes if high-low >= 4 else 0
        for _ in range(rounds):
            filtered = []
            for i in range(low + 1, high):
                x, y = shape[i]
                ax, ay = shape[i-1]
                bx, by = shape[i+1]
                dx, dy = (ax + bx - 2*x)*.25, (ay + by - 2*y)*.25
                # 来回折返不能被均值削平；同一方向连续走过转角两侧才算转角，而非逐帧锯齿。
                if i - low >= 2 and high - i >= 2:
                    px, py = shape[i-2]
                    qx, qy = shape[i+2]
                    ux, uy, vx, vy = x-ax, y-ay, bx-x, by-y
                    aligned = ((ux*(ax-px)+uy*(ay-py)) > .8*math.hypot(ux,uy)*math.hypot(ax-px,ay-py)
                               and (vx*(qx-bx)+vy*(qy-by)) > .8*math.hypot(vx,vy)*math.hypot(qx-bx,qy-by))
                    if aligned and ux*vx+uy*vy <= .25*math.hypot(ux,uy)*math.hypot(vx,vy):
                        dx = dy = 0.
                measured_x, measured_y = xy[i]
                dx, dy = x+dx-measured_x, y+dy-measured_y
                length = math.hypot(dx, dy)
                scale = min(1., radius/length) if length else 0.
                filtered.append((measured_x + scale*dx, measured_y + scale*dy))
            shape[low+1:high] = filtered
        stack = [(low, high)]
        while stack:
            lo, hi = stack.pop()
            x, y = shape[lo]
            dx, dy = shape[hi][0]-x, shape[hi][1]-y
            norm = dx*dx + dy*dy
            best, split = tolerance*tolerance, None
            for i in range(lo+1, hi):
                px, py = shape[i][0]-x, shape[i][1]-y
                u = min(1., max(0., (px*dx+py*dy)/norm)) if norm else 0.
                error = (px-u*dx)**2 + (py-u*dy)**2
                if error > best:
                    best, split = error, i
            if split is not None:
                keep.add(split)
                if len(keep) > 2048:
                    raise ValueError('几何需要超过 2048 个航点；请提高平滑强度或分段生成草稿，不会截断录制。')
                stack.extend(((lo, split), (split, hi)))
    kept = sorted(keep)
    # 有路线尺度支撑的拐角/折返也用原始实测坐标。只平滑无动作的普通几何点。
    for a, b, c in zip(kept, kept[1:], kept[2:]):
        ux, uy = shape[b][0]-shape[a][0], shape[b][1]-shape[a][1]
        vx, vy = shape[c][0]-shape[b][0], shape[c][1]-shape[b][1]
        if ux*vx+uy*vy <= .5 * math.hypot(ux,uy)*math.hypot(vx,vy):
            shape[b] = xy[b]
    return kept, shape


def _vertical_parts(actions):
    """将已确认升降按平移的实际交集划分，不用整段覆盖率猜测 stop/smooth。"""
    horizontal = [a for a in actions if a['confirmed'] and a['kind'] == 'horizontal']
    ends = [h['end'] for h in horizontal]
    for a in actions:
        if not a['confirmed'] or a['kind'] not in ('ascend', 'descend'):
            continue
        cursor, end = a['start'], a['end']
        sign = 1 if a['kind'] == 'ascend' else -1
        j = bisect_right(ends, cursor)
        while j < len(horizontal) and horizontal[j]['start'] < end:
            h = horizontal[j]
            left, right = max(cursor, h['start']), min(end, h['end'])
            if cursor < left:
                yield a['id'], cursor, left, sign, 'stop'
            if left < right:
                yield a['id'], left, right, sign, 'smooth'
            cursor = right
            j += 1
        if cursor < end:
            yield a['id'], cursor, end, sign, 'stop'


class _SegmentDraft:
    """只处理一个连续定位段。下标按观测时间递增，时间分桶绝不越过缺口。"""
    def __init__(self, samples, phases, smoothing):
        self.ids = [f'w{i+1}' for i, _ in samples]
        self.times = [p['t'] for _, p in samples]
        self.xy = [(p['x'], p['y']) for _, p in samples]
        self.last = len(samples)-1
        self.phases = phases
        self.stationary = next((i-1 for i, p in enumerate(self.xy) if math.dist(self.xy[0], p) > 2.5), self.last)
        pins = {0, self.last}
        for t, _ in phases:
            i = min(self.last, bisect_left(self.times, t))
            if i > self.stationary:
                pins.add(i)
        self.pins = pins
        self.smoothing = smoothing
        self.keep, self.shape = _geometry(self.xy, pins, smoothing)

    def shape_rows(self, base):
        # 形状简化不看按键，不需为了容纳兼容字段而移动或新增动作锚。
        rows = []
        for j, i in enumerate(self.keep):
            t = self.times[i]
            mid = (self.times[self.keep[j-1]]+t)/2 if j else t
            k = bisect_right(self.phases, (mid, '\uffff'))-1
            ground = bool(j and k >= 0 and self.phases[k][1] == 'ground')
            x, y = self.shape[i]
            rows.append(dict(id=self.ids[i], x=x, y=y, ground_arrival=ground, track_t=t-base))
        return rows


class Trace:
    """采样与识别由外层锁串行提交；视觉晚于按键返回，语义按原帧时刻而非返回时刻求交。"""

    def __init__(self, mid, mode, origin, *, reference_speed=None, ground_reference_speed=None, units_per_meter=3.2768):
        if mode not in MODES:
            raise ValueError('请选择双击空格或长按空格')
        self.id, self.map_id, self.mode = uuid4().hex, mid, mode
        self.route_id = 'r-' + uuid4().hex[:8]
        if not number(units_per_meter, .0001, 1e4):
            raise ValueError('米与地图单位的换算无效')
        self.units_per_meter = units_per_meter
        self.origin, self.end = origin, None
        self.seq, self.segment = 1, 1
        self.points, self.intervals, self.phases, self.issues = [], [], {}, []
        if type(ground_reference_speed) in (int, float) and ground_reference_speed == 0:
            ground_reference_speed = None
        if any(v is not None and not number(v, 1, 9999) for v in (reference_speed, ground_reference_speed)):
            raise ValueError('录制参考面板速度超出范围')
        self.reference_speed, self.ground_reference_speed = reference_speed, ground_reference_speed
        self.raw_seen, self.raw_turns = set(), []
        self.track_issues, self.segment_issues = set(), defaultdict(set)
        self.nphase = 0
        self.stage, self.heading = '请切换到 1920×1080 游戏前台，手动打开所选冒险地图定位', None
        self.world_at = self.last_key = self.frame_at = -math.inf
        self.armed = False
        self.open = {}
        self.live_segment = False
        self.origin_window = OriginWindow()
        self.first_control = math.inf
        self.early_control = False
        self.relative_ok = None

    def _origin_stage(self):
        origin = self.origin_window.origin
        if self.early_control:
            self._stage('输入早于稳定原点：本段仅供复核，请重新录制')
        elif self.relative_ok is False:
            self._stage('缺少可靠相对转向来源；本段仅供复核，不能确认无鼠标输入')
        elif not self.armed or origin is None or self.relative_ok is not True:
            self._stage('请松开移动键、保持鼠标静止，等待稳定原点')
        elif self.first_control == math.inf:
            self._stage('原点已就绪（' + ('空中' if origin.phase == 'air' else '地面') + '），可以开始手动操作')
        else:
            self._stage('正在录制')

    def _control(self, t):
        if t > self.first_control:
            return
        self.first_control = t
        origin = self.origin_window.origin
        if not self.armed or self.relative_ok is not True or origin is None or origin.confirmed_at >= t:
            self.early_control = True
            self.segment_issues[self.segment].add(ORIGIN_ISSUE)
            self.issue(ORIGIN_ISSUE)
        self._origin_stage()

    def issue(self, text):
        if text not in self.issues and len(self.issues) < 32:
            self.issues.append(text)
            self.seq += 1

    def _stage(self, text):
        if self.stage != text:
            self.stage = text
            self.seq += 1

    def _end_group(self, group, t, complete):
        opened = self.open.pop(group, None)
        if opened:
            keys, start = opened
            if not complete:
                self.segment_issues[self.segment].add('按键在有效采样结束时仍按住，不能推测松开时刻。')
            if t > start and len(self.intervals) < MAX_INTERVALS:
                self.intervals.append((self.segment, keys, start, t, complete))
                self.seq += 1
            if len(self.intervals) >= MAX_INTERVALS:
                raise FullTrace

    def gap(self, why):
        if self.live_segment:
            self.live_segment = False
            self._end_group('h', self.last_key, False)
            self._end_group('v', self.last_key, False)
            self._end_group('sprint', self.last_key, False)
            self._end_group('dismount', self.last_key, False)
            self.segment += 1
            self.seq += 1
        self.heading = None
        self.world_at = self.last_key = -math.inf
        self.armed = False
        self.origin_window = OriginWindow()
        self.first_control = math.inf
        self.early_control = False
        self.relative_ok = None
        self._stage(why)

    def frame(self, stamp, pos, heading, flight, *, anchor=False):
        t = stamp - self.origin
        if not math.isfinite(t) or t < 0 or t <= self.frame_at:
            return
        self.frame_at = t
        if pos is None or not all(math.isfinite(v) and abs(v) <= 1e5 for v in pos):
            self.gap('定位中断，等待新的绝对定位；不连接缺口')
            return
        if self.live_segment:
            last = self.points[-1]
            dt = t-last['t']
            if anchor or dt > FIX_GAP or math.dist(pos, (last['x'], last['y'])) > 20.+100.*dt:
                self.gap('定位跳变，另起一段')
        if len(self.points) >= MAX_POINTS:
            raise FullTrace
        if anchor:
            self.armed = False
            self._stage('已确认玩家锚点；请手动关闭大地图并松开移动键')
            # 开图与等待仅用于锁定地图；不是可回放世界样本，不能凭空赋予空地阶段。
            return
        else:
            self.world_at = t
            self.note_flight(t, flight)
        self.heading = float(heading) if heading is not None and math.isfinite(heading) else None
        self.points.append(dict(x=float(pos[0]), y=float(pos[1]), t=t, segment=self.segment, heading=self.heading))
        if self.first_control == math.inf:
            self.origin_window.observe(len(self.points)-1, dict(self.points[-1], phase={'airborne':'air', 'ground':'ground'}.get(flight)))
        self._origin_stage()
        self.live_segment = True
        self.seq += 1

    def keys(self, stamp, keys):
        t = stamp-self.origin
        if t < self.world_at or not math.isfinite(t) or t <= self.last_key:
            return
        if t-self.world_at > FIX_GAP:
            if self.world_at != -math.inf:
                self.gap('定位超时，按键采样已暂停')
            return
        if self.last_key != -math.inf and t-self.last_key > KEY_GAP:
            self.gap('按键采样不连续，请松开并重新定位')
            return
        if self.open:
            self.seq += 1  # 公开的未结束组合时长随有效采样变化。
        self.last_key = t
        if keys:
            self._control(t)
        if not self.armed:
            if keys:
                self.segment_issues[self.segment].add('起始键状态不为空，不能补造早于观测的动作。')
            if not keys:
                self.armed = True
                self._origin_stage()
            return
        h = tuple(k for k in HORIZONTAL if k in keys)
        v = tuple(k for k in VERTICAL if k in keys)
        # 冲刺与 T 键（上下坐骑）独立记时间线，不截断连续前进或升降。
        sprint = ('Shift', *h, *v) if 'Shift' in keys else ()
        dismount = ('T',) if 'T' in keys else ()
        for group, combo in (('h', h), ('v', v), ('sprint', sprint), ('dismount', dismount)):
            if combo == self.open.get(group, ((), 0))[0]:
                continue
            self._end_group(group, t, True)
            if combo:
                self.open[group] = combo, t

    def turns(self, packets):
        if packets is None:
            self.relative_ok = False
            self.segment_issues[self.segment].add('缺少可靠相对转向来源。')
            self._origin_stage()
            return
        if self.relative_ok is None:
            self.relative_ok = True
            self._origin_stage()
        self.raw_seen.add(self.segment)
        for stamp, dx, dy in packets:
            t = stamp-self.origin
            if len(self.raw_turns) >= MAX_TURNS:
                raise FullTrace
            self._control(t)
            self.raw_turns.append((t, dx, dy, self.segment))

    def finish(self, stamp, reason='已停止，可按分段预览'):
        if self.end is None:
            self.end = stamp
            try:
                self.gap(reason)
            except FullTrace:
                self.open.clear()
                self._stage(reason)
            self.seq += 1

    def note_flight(self, t, flight):
        flight = flight if flight in ('ground', 'airborne') else 'unknown'
        phases = self.phases.setdefault(self.segment, [])
        if not phases or phases[-1][1] != flight:
            if self.nphase >= MAX_CHANGES:
                raise FullTrace
            phases.append((t, flight))
            self.nphase += 1
            self.seq += 1

    def preview_issues(self):
        if not self.points:
            self.issue('没有实测坐标，不能生成草稿。')
        elif len(self.points) == 1:
            self.issue('只有一个实测位置，不能生成航线。')
        elif not any(a['segment'] == b['segment'] for a, b in zip(self.points, self.points[1:])):
            self.issue('各实测点之间均为定位缺口；整条草稿仍保留端点，请逐处复核。')
        if any(not a['confirmed'] for a in self.actions()):
            self.issue('部分按键组合未确认，其时长仅供复核，不自动写入草稿。')

    def phase(self, segment, t):
        phases = self.phases.get(segment, ())
        idx = bisect_right(phases, (t, '\uffff'))-1
        return phases[idx][1] if idx >= 0 and phases[idx][1] != 'unknown' else None

    def actions(self):
        out = []
        def emit(seg, keys, start, end, kind, confirmed):
            if end > start:
                out.append(dict(id=f'a{len(out)+1}', segment=seg, kind=kind, keys=list(keys),
                                start=start, end=end, seconds=end-start, confirmed=confirmed))
        prev = None
        intervals = self.intervals + [(self.segment, keys, t, self.last_key, False) for keys, t in self.open.values()]
        for seg, keys, a, b, complete in sorted(intervals, key=lambda row: row[2]):
            if 'Shift' in keys:
                emit(seg, keys, a, b, 'sprint', complete)
                continue
            if keys == ('T',):
                phase = self.phase(seg, a)
                changes = self.phases.get(seg, [])
                idx = bisect_right(changes, (a, '\uffff'))
                next_change = changes[idx] if idx < len(changes) else None
                if phase == 'airborne' and next_change and next_change[1] == 'ground' and next_change[0] - b <= 1.2:
                    emit(seg, keys, a, b, 'landing', complete)
                else:
                    emit(seg, keys, a, b, 'dismount', complete)
                continue
            if not any(k in VERTICAL for k in keys):
                opposite = {'W','S'}.issubset(keys) or {'A','D'}.issubset(keys)
                emit(seg, keys, a, b, 'horizontal', complete and not opposite)
                continue
            phase = self.phase(seg, a)
            changes = self.phases.get(seg, [])
            idx = bisect_right(changes, (a, '\uffff'))
            next_change = changes[idx] if idx < len(changes) else None
            if phase == 'airborne' and keys in (('Space',), ('Ctrl',)):
                if (keys == ('Ctrl',) and next_change and next_change[1] == 'ground'
                        and abs(next_change[0]-b) <= .35 and (idx+1 == len(changes) or changes[idx+1][0] > b)):
                    # 实测空→地，并且松键靠近落地。保留跨落地的短尾，不补/拆物理边沿。
                    emit(seg, keys, a, b, 'landing', complete)
                else:
                    stable = not next_change or next_change[0] >= b
                    emit(seg, keys, a, b, 'ascend' if keys == ('Space',) else 'descend', complete and stable)
            elif keys == ('Space',) and phase == 'ground':
                double = (self.mode == MODES[0] and prev and prev['segment'] == seg and prev['kind'] == 'space'
                          and prev['seconds'] <= .30 and 0 <= a-prev['end'] <= .45 and prev['_complete'])
                hold = self.mode == MODES[1] and b-a >= .45
                air = next_change[0] if next_change and next_change[1] == 'airborne' else None
                if (double or hold) and air is not None and a <= air <= b+.35:
                    if double:
                        prev['kind'], prev['confirmed'] = 'takeoff_tap', True
                    split = min(b, air)
                    emit(seg, keys, a, split, 'takeoff', complete or air <= b)
                    if b > split:
                        stable = idx+1 >= len(changes) or changes[idx+1][0] >= b
                        emit(seg, keys, split, b, 'ascend', complete and stable)
                else:
                    emit(seg, keys, a, b, 'space', False)
            else:
                emit(seg, keys, a, b, 'vertical_unknown', False)
            prev = out[-1] if out else None
            if prev:
                prev['_complete'] = complete
        out.sort(key=lambda row: row['start'])
        for index, row in enumerate(out, 1):
            row['id'] = f'a{index}'
            row.pop('_complete', None)
        return out

    def snapshot(self, now):
        return dict(session_id=self.id, route_id=self.route_id, map_id=self.map_id, takeoff_mode=self.mode,
                    status='stopped' if self.end is not None else 'recording', stage=self.stage,
                    elapsed=max(0., (self.end if self.end is not None else now)-self.origin), seq=self.seq,
                    heading=self.heading, points=deepcopy(self.points), actions=self.actions(), issues=self.issues[:])

    def draft(self, segment, world):
        """兼容选段草稿；和整条草稿共用位置抽稀与升降复核逻辑。"""
        result = self._draft(world, 50, segment)
        return {key: result[key] for key in ('ok', 'route', 'issues')}

    def full_draft(self, world, smoothing=50):
        return self._draft(world, smoothing, None)

    def _draft(self, world, smoothing, segment):
        if self.end is None:
            raise ValueError('请先结束录制')
        if type(smoothing) is not int or not 0 <= smoothing <= 100:
            raise ValueError('平滑强度须为 0～100 的整数')
        selected = [(i, p) for i, p in enumerate(self.points) if segment is None or p['segment'] == segment]
        if len(selected) < 2:
            raise ValueError('至少需要两个实测位置，不能生成航线')
        from skibo.recording_denoise import denoise_shape
        actions = defaultdict(list)
        for a in self.actions():
            actions[a['segment']].append(a)
        track = build_track(self, selected, actions)
        base = selected[0][1]['t']
        stable = track_origin(track)
        cut = stable.index if stable is not None and all(
            p['segment']==selected[0][1]['segment'] for _, p in selected[:stable.index+1]) else 0
        shape = denoise_shape(track['samples'][cut:], track,
                              protected_times=(stable.source_start,) if stable else ())
        # 几何是仅供预览的副本。保留源索引、实测时刻；raw 的坐标/heading/动作原封不动。
        geometry = [(i, dict(p, x=s['x'], y=s['y'])) for (i, p), s in zip(selected[cut:], shape, strict=True)]
        start = selected[cut][1]
        origin = start['x'], start['y']
        if segment is not None and all(math.dist(origin, (p['x'], p['y'])) < 1 for _, p in selected):
            raise ValueError('该段未观测到实际位移')
        issues = dict.fromkeys(self.issues)
        sites = [*getattr(world, 'teleports', ()), *getattr(world, 'bosses', ())]
        if not sites:
            issues['地图没有有效的 TP / Boss 传送目录；保留实测起点，请在保存前复核。'] = None
        rows, gaps, altitude = [], [], []
        for seg, chunk in groupby(geometry, key=lambda row: row[1]['segment']):
            if rows:
                gaps.append(len(rows))
            samples = list(chunk)
            leg = _SegmentDraft(samples, self.phases.get(seg, ()), smoothing)
            rows.extend(leg.shape_rows(base))
            # 仅展示审核用的实际升降时间；不写入形状点、不舍入、不限制每点 15 秒。
            times = [leg.times[i] for i in leg.keep]
            for aid, a, b, sign, mode in _vertical_parts(actions[seg]):
                owner = max(0, bisect_right(times, a)-1)
                altitude.append(dict(waypoint_id=leg.ids[leg.keep[owner]], mode=mode,
                    inputs=[dict(id=aid, start=a, end=b, seconds=sign*(b-a))], net_seconds=sign*(b-a)))
            if len(rows) > 2048:
                raise ValueError('几何或动作需要超过 2048 个航点；请提高平滑强度或分段生成草稿，不会截断录制。')
        if gaps:
            for index in gaps:
                rows[index]['recording_gap_before'] = True
            issues[f'共 {len(gaps)} 处定位缺口，两端均为实测点；缺口不是实测路线，请在保存前复核。'] = None
        route = dict(id=self.route_id, follow_mode='recorded_path', name=self.route_id, waypoints=rows)
        route['input_track'] = track
        issues.update(dict.fromkeys(route['input_track']['issues']))
        # 独立目录标记不参与录制原轨。沿用运行投影的距离/边界筛选，不把源起点吸附到图标。
        from src.map.patrol_routes import DepartureRef, plan_authored_departure
        from src.map.daily_patrol import map_identity
        route_world = world
        # 生产 WorldMap 必有 source_path。极小离线替身不自动声称已校验目录身份。
        route_map_id = map_identity(world) if hasattr(world, 'source_path') else None
        try:
            # 目录重复坐标没有唯一身份；在最近点选择前剔除，仍复用同一个运行规划器。
            catalogs = {}
            for field in ('teleports', 'bosses'):
                catalog = getattr(route_world, field, ())
                counts = Counter((p['x'], p['y']) for p in catalog)
                catalogs[field] = [p for p in catalog if counts[p['x'], p['y']] == 1]
            planning_world = SimpleNamespace(boundary=world.boundary, holes=world.holes, **catalogs)
            _, target = (plan_authored_departure(validate_route(route), planning_world, self.units_per_meter)
                         if route_map_id == self.map_id else (None, None))
        except (RouteError, TypeError, ValueError):
            target = None
        ref = None
        if target is not None and route_map_id == self.map_id:
            for kind in ('teleport', 'boss'):
                candidate = DepartureRef(route_map_id, kind, target['x'], target['y'])
                if candidate.resolve(route_world) is not None:
                    ref = candidate
                    break
        if ref is not None:
            from src.map.patrol_drafts import landmark_tp_names, _tp_label
            tp_names = landmark_tp_names(route_world)
            label = _tp_label(target, tp_names)
            marker = dict(id='departure', x=ref.x, y=ref.y, must_reach=False,
                          name=('TP · ' + label) if ref.kind == 'teleport' else ('Boss · ' + label),
                          departure_ref=ref.to_dict())
            rows.insert(0, marker)
            gaps = [index+1 for index in gaps]
        elif sites:
            issues['附近没有通过当前地图边界与目录身份校验的 TP / Boss 出发点；保留实测起点。'] = None
        clean = validate_route(route).to_dict()
        try:
            validate_route(clean, route_world)
        except RouteError as exc:
            for issue in exc.issues:
                issues[issue['message']] = None
        return dict(ok=True, route=clean, issues=list(issues), gap_edges=gaps, altitude_groups=altitude,
                    stats=dict(samples=len(selected), waypoints=len(rows), gaps=len(gaps)))
