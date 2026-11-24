"""已保存跟飞路线的离线回归：整段动作脚本与首弯响应替身，均不接触游戏。"""
from bisect import bisect_right
from collections import deque
from dataclasses import replace
import json
import math
from pathlib import Path
import unittest
from unittest.mock import patch

from src.autopilot.geometry import angle_diff
from src.autopilot.guidance import project
from src.map.input_timeline import ReplayDenied
from src.map.map_data import load_map
from src.tasks.input_track_policy import RECORDED_DEFAULT
from src.tasks.input_track_replay import Observation, Owner
from src.tasks.recorded_follow import Progress, _vertical_start_allowed, _YawResponse, follow, prepare_route
from tests.test_input_track_history_v28 import MemoryIO
from tests.test_input_track_jitter_v28 import Clock


FIXTURE = Path(__file__).resolve().parents[1] / 'out/recorded-tolerant-35-local-20261123'
V41_REPORT = (FIXTURE.parent / 'unified-patrol-41-local-20261123/ready/data/checkpoints/short_full_patrol'
              / '6c3cfc868a9d48979725a3a31bca50ff/summary.json')
V42_REPORT = (FIXTURE.parent / 'recorded-follow-yaw-42-local-20261124/ready/data/checkpoints/short_full_patrol'
              / '980a641c8e0042b1b6025e04c32355f5/summary.json')
V43_REPORT = (FIXTURE.parent / 'recorded-follow-recovery-43-local-20261124/ready/data/checkpoints/short_full_patrol'
              / '1d00cc0464c8490797ebdf00291a7d5a/summary.json')
V44_REPORT = (FIXTURE.parent / 'recorded-follow-exit-44-local-20261124/ready/data/checkpoints/short_full_patrol'
              / '51866e31ba9946f7a47ea3135ecfbda3/summary.json')
V45_REPORT = (FIXTURE.parent / 'recorded-follow-tolerance-45-local-20261124/ready/data/checkpoints/short_full_patrol'
              / '2e2255158289434fb62d2df493b15699/summary.json')
V46_REPORT = (FIXTURE.parent / 'real-v46-browser-7_72qu22/data/checkpoints/short_full_patrol'
              / '11188b0616da497189d7cb1fe1761a0a/summary.json')
V46_BRAKE_REPORT = (FIXTURE.parent / 'real-follow-brake-k50vjx9x/data/checkpoints/short_full_patrol'
                    / '1afde2adedde44b7b248726d21ddf804/summary.json')
V47_REPORT = (FIXTURE.parent / 'recorded-follow-brake-47-local-20261124/ready/data/checkpoints/short_full_patrol'
              / '367ac7fa136e4d73b70eeb479654b9b2/summary.json')
V48_REPORT = (FIXTURE.parent / 'recorded-follow-ascent-48-local-20261124/ready/data/checkpoints/short_full_patrol'
              / '7b5813af42d646c49e543e0f33441bf9/summary.json')
V49_REPORT = (FIXTURE.parent / 'recorded-follow-arrow-49-local-20261125-verified/ready/data/checkpoints/short_full_patrol'
              / '57ffc141ff304ca6bf869c7221dbccd1/summary.json')
ROUTE_ID = 'r-efed79f5'
UNITS = 3.2768
CADENCES = (.05, .12, .18, .24)


def saved_xy(plan, elapsed):
    times = plan.timeline.times
    i = max(0, min(len(times) - 2, bisect_right(times, elapsed) - 1))
    fraction = min(1., max(0., (elapsed - times[i]) / (times[i+1] - times[i])))
    return tuple(a + fraction * (b - a) for a, b in zip(plan.geometry[i], plan.geometry[i+1]))


class StampedMemoryIO(MemoryIO):
    def __init__(self, clock):
        super().__init__()
        self.clock = clock
        self.stamps = []

    def down(self, key, permission):
        ok = super().down(key, permission)
        if ok:
            self.stamps.append(('down', key, self.clock()))
        return ok

    def up(self, key):
        ok = super().up(key)
        self.stamps.append(('up', key, self.clock()))
        return ok


class ScriptedFlight:
    def __init__(self, plan, cadence, shape, fault=None):
        self.plan, self.cadence, self.shape, self.fault = plan, cadence, shape, fault
        self.clock = Clock()
        self.io = StampedMemoryIO(self.clock)
        self.focused = True
        self.owner = Owner(self.io, lambda: self.focused, plan.timeline.duration + 10.,
                           clock=self.clock, policy=RECORDED_DEFAULT)
        self.frame = 0
        self.observed, self.accepted, self.watchdog_ups = [], [], []
        self.watchdog_errors = []
        self.w_released_at = None
        self.report = {}

    def advance(self, until):
        # 观察尚未返回时，独立检查已持键的截止；不等待下一次定位再松键。
        while self.owner.error is None:
            moments = [*self.owner.held.values(), self.owner.valid_until,
                       self.owner.hold_until, self.owner.deadline]
            focus_at = math.inf
            if self.fault == 'focus' and self.w_released_at is not None:
                focus_at = self.w_released_at + self.cadence / 2
            due = min(*moments, focus_at)
            if due > until:
                break
            self.before_clock(due)
            self.clock.now = due
            self.focused = due < focus_at
            old_count = len(self.io.stamps)
            try:
                self.owner.check()
            except ReplayDenied as exc:
                self.watchdog_errors.append((due, str(exc)))
            self.watchdog_ups.extend(self.io.stamps[old_count:])
        self.before_clock(until)
        self.clock.now = until

    def before_clock(self, until):
        pass

    def measure(self, elapsed):
        source = self.plan.timeline
        xy_at = (lambda t: source.raw_expected(t)[0]) if self.shape == 'raw' else (
            lambda t: saved_xy(self.plan, t))
        sample_at = elapsed
        if self.fault == 'stall' and self.w_released_at is not None:
            sample_at = self.w_released_at
        _, phase = source.raw_expected(sample_at)
        xy = xy_at(sample_at)
        heading = source.origin_heading
        if phase == 'air':
            a = saved_xy(self.plan, sample_at - .15)
            b = saved_xy(self.plan, sample_at + .45)
            if a != b:
                heading = math.degrees(math.atan2(b[1] - a[1], b[0] - a[0])) % 360.
        return Observation(elapsed, xy, .10, phase, heading, elapsed,
                           source='input_track_sift', frame_seq=self.frame, frame_id=self.frame,
                           token=(ROUTE_ID,))

    def observe(self):
        if self.w_released_at is None:
            self.w_released_at = next((at for kind, key, at in self.io.stamps
                                       if (kind, key) == ('up', 'W')), None)
        self.frame += 1
        self.advance(self.frame * self.cadence)
        if self.fault == 'short_gap' and self.frame == round(20. / self.cadence):
            return None
        fix = self.measure(self.clock())
        self.observed.append(fix)
        return fix

    def accept(self, fix):
        self.accepted.append(fix)

    def publish(self, fix, elapsed):
        pass

    def run(self):
        return follow(self.plan, self.owner, self, self.measure(0.), units=UNITS,
                      report=self.report, clock=self.clock,
                      wait=lambda delay: self.advance(self.clock() + delay), watch=False)


class DropoutFlight(ScriptedFlight):
    def __init__(self, plan, evidence, fault):
        super().__init__(plan, .06, 'saved')
        self.case = fault
        self.recent, self.last, self.final = evidence
        self.raw_base = self.last['capture_timestamp']
        self.base = 5.027
        self.world = None
        self.frames = iter(self.recent)
        self.next_row = next(self.frames)
        self.events_at_return = {}
        self.post_frames = 0

    def observe_follow(self, world_evidence):
        self.frame += 1
        next_at = self.frame * self.cadence
        if next_at < self.base - .25:
            self.advance(next_at)
            fix = self.measure(next_at)
            self.world = fix.stamp if self.world is None or fix.stamp - self.world >= .20 else self.world
            return replace(fix, world_stamp=self.world)
        raw = self.next_row
        if raw is None:
            if self.case == 'good' and self.post_frames < 5:
                self.post_frames += 1
                t = self.clock() + .045
                self.advance(t)
                # 本段仅验证恢复后可持续接收及原 Space 截止；不是实机的后续轨迹。
                xy = tuple(a + b - c for a, b, c in zip(self.final['fix']['position'],
                            saved_xy(self.plan, 5.55 + .045*self.post_frames), saved_xy(self.plan, 5.55)))
                return replace(self.measure(t), xy=xy, world_stamp=self.world, frame_seq=97+self.post_frames)
            if self.case == 'no_heading':
                self.advance(self.base + .66)  # 没有下一有效帧；看门狗独立到期。
            else:
                self.focused = False  # 事故窗口后仅收尾，不伪造整线结果。
            return None
        self.next_row = next(self.frames, None)
        captured = self.base + raw['stamp'] - self.raw_base
        seq = raw['frame_seq']
        final = self.final
        completed = (captured + final['age_ms'] / 1000 if seq == 97 else captured + .012)
        self.advance(captured)
        if self.case == 'nonworld' and seq == 93:
            raise ReplayDenied('已明确进入非世界界面')
        if seq in (90, 93, 95):
            if seq == 90 or self.case != 'no_world':
                self.world = captured
                if self.case != 'old' and not (self.case == 'late_world' and seq != 90):
                    world_evidence(captured, seq)
        if seq == 97:
            if self.case == 'late':
                completed = self.base + .651
            elif self.case == 'late_world':
                # 世界 OCR 在旧期限过后才完成；即使帧本身较早也不能续期。
                self.advance(completed)
                world_evidence(self.world, 95)
        self.advance(completed)
        self.events_at_return[seq] = len(self.io.events)
        if not raw['accepted']:
            return None
        current = self.measure(captured)
        first_xy = (self.last['x'], self.last['y'])
        final_xy = tuple(final['fix']['position'])
        ratio = (raw['stamp'] - self.raw_base) / (final['stamp'] - self.raw_base)
        xy = tuple(a + ratio * (b-a) for a, b in zip(first_xy, final_xy))
        heading = None if seq in (93, 95) or self.case == 'no_heading' and seq >= 93 else 160. if seq >= 94 else 130.
        if seq == 97 and heading is not None:
            heading = final['heading']
        return replace(current, xy=xy, heading=heading, world_stamp=self.world,
                       frame_seq=seq, frame_id=self.frame, sigma=final['fix']['sigma'])


class RecalibratingFlight(ScriptedFlight):
    def __init__(self, plan, report, *, never_recovers=False):
        super().__init__(plan,.06,'saved')
        run = report['input_track_runs'][0]
        self.last_good = report['trajectory'][-1]
        self.begin = 5.9
        self.capture_base = self.last_good['capture_timestamp']
        self.tape = iter([r for r in run['observer']['geometry_results']['recent'] if r['frame_seq'] >= 117])
        self.worlds = {r['frame_seq'] for r in run['observations']['lease_events'] if r['event']=='world_refreshed'}
        self.delays = {r['frame_seq']: r['evaluated_at']-r['captured_at']
                       for r in run['observations']['lease_events'] if r['event']=='skipped'}
        self.last = run['observer']['last']
        self.world = None
        self.never_recovers = never_recovers
        self.finished_tape = False
        self.follow_position_miss = None

    def observe_follow(self, world_evidence):
        self.follow_position_miss = None
        self.frame += 1
        t = self.frame*self.cadence
        if t < self.begin-.15:
            self.advance(t)
            return self.measure(t)
        row = next(self.tape,None)
        if row is None:
            if self.finished_tape:
                self.focused = False  # 恢复后结束窗口回归，不冒充真实后续轨迹。
                return None
            self.finished_tape = True
            t = self.begin+.782
            self.advance(t)
            if self.never_recovers:
                self.advance(self.begin+.87)
                return None
            final = self.last['fix']['position']
            dx,dy = -1.7,-1.1
            return Observation(t,(final[0]+dx, final[1]+dy),self.last['fix']['sigma'],'air',self.last['heading'],self.world,
                               source='input_track_sift',frame_seq=127,frame_id=self.frame,token=(ROUTE_ID,))
        seq = row['frame_seq']
        stamp = self.begin+row['stamp']-self.capture_base
        self.advance(stamp)
        if seq==117 or seq in self.worlds:
            self.world = stamp
            world_evidence(stamp,seq)
        age = self.last['age_ms']/1000 if seq==126 else self.delays.get(seq,.030)
        self.advance(stamp+age)
        if not row['accepted'] or self.never_recovers and seq==126:
            self.follow_position_miss = (stamp,seq,row['reason'])
            return None
        if seq==117:
            xy, sigma, heading = (self.last_good['x'],self.last_good['y']),self.last_good['uncertainty_world'],213.
        else:
            xy,sigma,heading = tuple(self.last['fix']['position']),self.last['fix']['sigma'],self.last['heading']
        return Observation(stamp,xy,sigma,'air',heading,self.world,source='input_track_sift',
                           frame_seq=seq,frame_id=self.frame,token=(ROUTE_ID,))


class SecondSpaceFlight(ScriptedFlight):
    def __init__(self, plan, report):
        super().__init__(plan, .06, 'saved')
        accepted = {f['frame_seq']: f for f in report['trajectory'] if 180 <= f['frame_seq'] <= 188}
        obs = report['input_track_runs'][0]
        received = {f['frame_seq']: f for f in obs['observations']['lease_events']
                    if f['event'] in ('skipped','anchor_only','recovered')}
        stamps = {f['frame_seq']: f['stamp'] for f in obs['observer']['geometry_results']['recent']}
        first, last = stamps[180], stamps[188]
        self.begin = self.source_time(accepted[180])
        self.cases = []
        self.world = None
        for seq in range(180, 189):
            row = accepted.get(seq)
            if row is None:
                # 报告没有保存拒绝帧的坐标，仅插值用于构造测试替身，时间和拒绝顺序来自日志。
                a,b = accepted[185],accepted[188]
                f = (stamps[seq]-stamps[185])/(last-stamps[185])
                row = {k: a[k]+f*(b[k]-a[k]) for k in ('x','y','uncertainty_world')}
            stamp = self.begin + stamps[seq]-first
            minute = received.get(seq)
            age = minute['evaluated_at']-stamps[seq] if minute else .026
            self.cases.append((stamp, age, seq, row))
        self.shift = self.source_time(accepted[188]) - self.cases[-1][0]
        self.final_heading = obs['observer']['last']['heading']
        self.tape_index = 0

    def source_time(self, row):
        xy = (row['x'],row['y'])
        times = self.plan.timeline.times
        _, at = min((math.dist(xy, p), times[i]+fraction*(times[i+1]-times[i]))
                    for i,(a,b) in enumerate(zip(self.plan.geometry,self.plan.geometry[1:]))
                    for fraction,p,length in (project(xy,a,b),) if length)
        return at

    def observe_follow(self, world_evidence):
        if self.clock()+self.cadence < self.begin or self.tape_index == len(self.cases):
            t = self.clock()+self.cadence
            self.advance(t)
            self.frame += 1
            source_at = t if t < self.begin else t+self.shift
            return replace(self.measure(source_at), stamp=t, world_stamp=t)
        stamp, age, seq, row = self.cases[self.tape_index]
        self.tape_index += 1
        self.frame += 1
        self.advance(stamp)
        if self.world is None or stamp-self.world >= .20:
            self.world = stamp
            world_evidence(stamp, seq)
        self.advance(stamp+age)
        heading = None if seq == 186 else self.final_heading if seq == 188 else 213.7
        return Observation(stamp,(row['x'],row['y']),row['uncertainty_world'],'air',heading,self.world,
                           source='input_track_sift',frame_seq=seq,frame_id=self.frame,token=(ROUTE_ID,))


class RespondingFlight(ScriptedFlight):
    def __init__(self, plan, cadence, *, lag, gain):
        super().__init__(plan, cadence, 'motion')
        self.xy = list(plan.geometry[0])
        self.heading = plan.timeline.origin_heading
        self.lag, self.gain = lag, gain
        self.motion_at = 0.
        self.yaw = deque()
        self.io.turn = self.turn
        self.past_bend = False
        self.bend = Progress(plan, UNITS).point(plan.distance_at(6.5))

    def turn(self, dx, dy, permission):
        if not StampedMemoryIO.turn(self.io, dx, dy, permission):
            return False
        self.yaw.append((self.clock() + self.lag, -dx / self.plan.ppd * self.gain))
        return True

    def move(self, until):
        held_at = next((t for kind, key, t in self.io.stamps if (kind, key) == ('down', 'W')), None)
        while self.motion_at < until:
            if self.yaw and self.yaw[0][0] <= self.motion_at:
                self.heading = (self.heading + self.yaw.popleft()[1]) % 360.
            step = min(until, self.motion_at + .01, self.yaw[0][0] if self.yaw else math.inf)
            if held_at is not None and 'W' in self.io.held:
                # 只取源轨标量速度：方向、实际位置全由替身收到的 W/转向指令积分。
                start = self.plan.walk.at + max(0., self.motion_at - held_at)
                moved = self.plan.distance_at(start + step - self.motion_at) - self.plan.distance_at(start)
                h = math.radians(self.heading)
                self.xy[0] += moved * math.cos(h)
                self.xy[1] += moved * math.sin(h)
            self.motion_at = step

    def measure(self, elapsed):
        self.move(elapsed)
        return Observation(elapsed, tuple(self.xy), 4.97, 'air', self.heading, elapsed,
                           source='input_track_sift', frame_seq=self.frame, frame_id=self.frame, token=(ROUTE_ID,))

    def accept(self, fix):
        super().accept(fix)
        # 只做首弯动力学；通过首弯后主动失焦，检查不会继续派发动作。
        if math.dist(fix.xy, self.bend) <= 2.5 * UNITS:
            self.past_bend = True
            self.focused = False


class IrregularFlight(RespondingFlight):
    def __init__(self, plan, ticks, *, lag=.14, gain=.85, inertia=.12, speed=8., ramp=.28, fault=None):
        super().__init__(plan, .06, lag=lag, gain=gain)
        self.ticks, self.inertia, self.fault = ticks, inertia, fault
        self.speed, self.ramp = speed, ramp
        self.camera = self.heading
        self.next_capture = 0.
        self.ordered = Progress(plan, UNITS)
        self.bend_fixes = []
        self.yaw_at = []

    def turn(self, dx, dy, permission):
        if not super().turn(dx, dy, permission):
            return False
        self.yaw_at.append((self.clock(), dx))
        return True

    def move(self, until):
        held_at = next((t for kind, key, t in self.io.stamps if (kind, key) == ('down', 'W')), None)
        while self.motion_at < until:
            while self.yaw and self.yaw[0][0] <= self.motion_at:
                self.camera = (self.camera + self.yaw.popleft()[1]) % 360.
            step = min(until, self.motion_at + .01, self.yaw[0][0] if self.yaw else math.inf)
            dt = step - self.motion_at
            self.heading += angle_diff(self.camera, self.heading) * -math.expm1(-dt / self.inertia)
            if held_at is not None and 'W' in self.io.held:
                # 观测由慢起步过渡到约 8 m/s；坐标和转向都由设备替身的输入产生。
                age = (step + self.motion_at) * .5 - held_at
                moved = dt * self.flight_speed() * UNITS * min(1., age / self.ramp)
                angle = math.radians(self.motion_heading(dt))
                self.xy[0] += moved * math.cos(angle)
                self.xy[1] += moved * math.sin(angle)
            self.motion_at = step

    def flight_speed(self):
        return self.speed

    def motion_heading(self, dt):
        return self.heading

    def observe(self):
        gap = self.ticks[self.frame % len(self.ticks)]
        self.frame += 1
        self.next_capture = max(self.clock() + .001, self.next_capture + gap)
        captured = self.next_capture
        self.advance(captured)
        self.move(captured)
        fix = Observation(captured, tuple(self.xy), 5.12, 'air', self.heading, captured,
                          source='input_track_sift', frame_seq=self.frame, frame_id=self.frame,
                          token=(ROUTE_ID,), heading_sigma=1.5)
        delay = (.024, .037, .061, .032)[self.frame % 4]  # 合成分析耗时，非墙钟与单调时钟相减。
        if self.fault == 'blocked' and captured > 4.5:
            delay = .72
        self.advance(captured + delay)
        self.move(self.clock())
        self.observed.append(fix)
        if captured > 11.:
            self.focused = False
        return fix

    def accept(self, fix):
        ScriptedFlight.accept(self, fix)
        offset = self.ordered.observe(fix)
        cursor = self.ordered.distance
        if cursor >= self.plan.distance_at(6.5) and offset < 4. * UNITS:
            self.bend_fixes.append(fix)
            if len(self.bend_fixes) >= 4 and self.bend_fixes[-1].stamp - self.bend_fixes[0].stamp >= .2:
                self.past_bend = True
                self.focused = False
        else:
            self.bend_fixes.clear()


def v43_schedule():
    report = json.loads(V43_REPORT.read_bytes())
    replay = report['input_track_runs'][0]
    stamps = {f['frame_seq']: f['capture_timestamp'] for f in report['trajectory'] if f['kind'] == 'input_track_fix'}
    stamps.update({f['frame_seq']: f['captured_at'] for f in replay['observations']['lease_events'] if f['captured_at'] is not None})
    stamps.update({f['frame_seq']: f['stamp'] for f in replay['observer']['geometry_results']['recent']})
    first = replay['corrections'][0]
    start = first['send_at'] - first['at']
    gaps = {f['frame_seq']: f['issue'].split(':')[0] for f in replay['observations']['lease_events']
            if f['event'] == 'skipped' and f['issue'].split(':')[0] in ('position', 'heading')}
    worlds = {f['frame_seq'] for f in replay['observations']['lease_events'] if f['event'] == 'world_refreshed'}
    # 派发前的原生帧龄含控制计算，只作慢处理上界；不复用原指令或原航向。
    costs = {r['frame_seq']: (r['send_at']-r['captured_at'], r['heading_sigma']) for r in replay['corrections']}
    return {n: s - start for n, s in stamps.items()}, gaps, worlds, costs


class ContinuousFlight(IrregularFlight):
    def __init__(self, plan, schedule, *, speed_after=10.3, timing=1., course_delay=0., checkpoint_m=55., **kwargs):
        super().__init__(plan, (.06,), **kwargs)
        self.stamps, self.gaps, self.worlds, self.costs = schedule
        self.timing, self.speed_after = timing, speed_after
        self.checkpoint_m = checkpoint_m
        self.observer_cutoff = 11. if checkpoint_m <= 55. else 16.
        self.course_delay, self.course = course_delay, self.heading
        self.world = -math.inf
        self.start_frame, self.last_frame = min(self.stamps), max(self.stamps)
        self.after = []
        self.lateral = []
        self.origin = saved_xy(plan, 6.5)
        tail = saved_xy(plan, 9.55)
        distance = math.dist(self.origin, tail)
        self.axis = tuple((b-a) / distance for a,b in zip(self.origin,tail))
        self.origin_m = plan.distance_at(6.5) / UNITS
        self.passed_at = None
        self.observing = False
        self.release_during_capture = False
        self.space_up = False

    def before_clock(self, until):
        self.move(until)

    def flight_speed(self):
        if not self.space_up and any(kind == 'up' and key == 'Space' for kind,key,_ in self.io.stamps):
            self.space_up = True
            self.release_during_capture = self.observing
        return self.speed_after if self.space_up else self.speed

    def motion_heading(self, dt):
        if self.course_delay > 0.:
            self.course += angle_diff(self.heading, self.course) * -math.expm1(-dt / self.course_delay)
            return self.course
        return self.heading

    def observe_follow(self, world_evidence):
        if self.passed_at is not None:
            self.focused = False
            return None
        self.frame += 1
        seq = self.frame
        frame_clock = self.stamps.get(seq)
        if frame_clock is None:
            edge = self.start_frame if seq < self.start_frame else self.last_frame
            frame_clock = self.stamps[edge] + (seq-edge) * .05
        captured = max(self.clock() + .001, frame_clock*self.timing)
        self.observing = True
        self.advance(captured)
        xy = tuple(self.xy)
        h = None if self.gaps.get(seq) == 'heading' else self.heading % 360.
        delay, sigma = self.costs.get(seq, ((.026,.031,.037,.028)[seq % 4], 2.5))
        delay = max(.015, delay-.012)  # 控制计算不伪装成观察耗时。
        if (seq in self.worlds or captured-self.world >= .20) and self.owner.error is None:
            self.world = captured
            world_evidence(captured, seq)
        self.advance(captured + delay)
        self.observing = False
        if captured > self.observer_cutoff:
            self.focused = False
        fix = Observation(captured, xy, 5.12, 'air', h, self.world, source='input_track_sift',
                          frame_seq=seq, frame_id=seq, token=(ROUTE_ID,), heading_sigma=sigma)
        self.observed.append(fix)
        return None if self.gaps.get(seq) == 'position' or self.fault == 'late_blackout' and seq >= 119 else fix

    def accept(self, fix):
        self.accepted.append(fix)
        # 与生产 Progress 独立：从通过首弯后的直线段固定一条截面，测量替身的里程、横偏。
        x,y = ((a-b)/UNITS for a,b in zip(fix.xy,self.origin))
        ex,ey = self.axis
        mileage, offset = self.origin_m+x*ex+y*ey, x*ey-y*ex
        self.lateral.append((fix.stamp,mileage,offset,fix.heading))
        if mileage >= self.checkpoint_m and abs(offset) <= 3.:
            self.after.append(fix)
            if len(self.after) >= 5 and self.after[-1].stamp-self.after[0].stamp >= .25:
                self.passed_at = self.clock()
        else:
            self.after.clear()


class WholeMotionFlight(ContinuousFlight):
    def __init__(self, plan, schedule, *, cadence, brake_decay, **kwargs):
        super().__init__(plan, schedule, **kwargs)
        self.observer_cutoff = 82.
        self.post_cadence, self.brake_decay = cadence, brake_decay

    def observe_follow(self, world_evidence):
        seq = self.frame+1
        if seq > self.last_frame:
            self.stamps[seq] = self.stamps[seq-1]+self.post_cadence
        return super().observe_follow(world_evidence)

    def accept(self, fix):
        self.accepted.append(fix)

    def move(self, until):
        down = next((t for kind,key,t in self.io.stamps if (kind,key)==('down','W')), None)
        up = next((t for kind,key,t in self.io.stamps if (kind,key)==('up','W')), None)
        brake = next((t for kind,key,t in self.io.stamps if (kind,key)==('down','S')), None)
        plan = self.plan
        while self.motion_at < until:
            at = self.motion_at
            while self.yaw and self.yaw[0][0] <= at:
                self.camera = (self.camera+self.yaw.popleft()[1]) % 360.
            step = min(until, at+.015, self.yaw[0][0] if self.yaw else math.inf)
            dt = step-at
            self.heading = (self.heading+angle_diff(self.camera,self.heading)*-math.expm1(-dt/self.inertia)) % 360.
            speed = 0.
            if down is not None and 'W' in self.io.held:
                # 源轨只提供按 W 后的标量速度曲线，绝不喂坐标、绝对角度或摇杆输入。
                src = min(plan.walk.until-.12, plan.walk.at+at-down)
                speed = (plan.distance_at(src+.12)-plan.distance_at(max(plan.walk.at,src-.12)))/(.24*UNITS)
            elif up is not None:
                # 约 4 m/s 是此源轨的尾端速度；衰减为替身假设，S 不会瞬移到终点。
                coast = min(at,brake) if brake is not None else at
                after = max(0.,at-brake) if brake is not None else 0.
                speed = 4.*math.exp(-(coast-up)/4.-after/self.brake_decay)
            if speed:
                moved = speed*dt*UNITS
                h = math.radians(self.motion_heading(dt))
                self.xy[0] += moved*math.cos(h)
                self.xy[1] += moved*math.sin(h)
            self.motion_at = step


class RecordedFollowFullRouteTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        library = FIXTURE / 'selected-routes.json'
        if not library.is_file():
            raise unittest.SkipTest('需要本机 v35 只读路线夹具')
        route = json.loads(library.read_bytes())['maps']['sprout_valley']['routes'][ROUTE_ID]
        world = load_map(FIXTURE / 'ready/data/assets/map/sprout_valley.json')
        cls.plan = prepare_route(route, world, {'飞行速度(单位)': 907., '米↔单位换算': UNITS})
        cls.vertical = [row for row in route['input_track']['intervals'] if row['key'] in ('Space', 'Ctrl')]
        cls.brake = next(row for row in route['input_track']['intervals'] if row['key'] == 'S')

    def assert_released(self, flight):
        self.assertFalse(flight.io.held)
        self.assertFalse(flight.owner.held)
        self.assertFalse(flight.owner.releasing)
        self.assertTrue(flight.owner.done.is_set())
        self.assertNotIn('release_error', flight.report)
        self.assertNotIn('cleanup_error', flight.report)

    def assert_full_route(self, flight):
        result = flight.run()
        report = flight.report
        self.assertEqual((result['status'], report['status']), ('complete', 'complete'))
        self.assertFalse(report['raw_mouse_replayed'])
        self.assertFalse(flight.watchdog_errors)
        keys = [row['key'] for row in self.vertical]
        self.assertEqual([key for edge, key, _ in flight.io.stamps if edge == 'down'], ['W', *keys, 'S'])
        self.assertEqual([key for edge, key, _ in flight.io.stamps if edge == 'up'], [*keys, 'W', 'S'])
        self.assertEqual(len(report['vertical_actions']), 6)
        self.assertEqual([key for _, key, _ in flight.watchdog_ups], [*keys, 'S'])
        for receipt, source in zip(report['vertical_actions'], self.vertical):
            self.assertEqual(receipt['key'], source['key'])
            self.assertTrue(receipt['released'])
            self.assertAlmostEqual(receipt['source_at'] + self.plan.timeline.source_start, source['start'])
            self.assertAlmostEqual(receipt['seconds'], source['end'] - source['start'])
            self.assertAlmostEqual(receipt['held_seconds'], source['end'] - source['start'])
        w_up, s_down, s_up = [at for edge, key, at in flight.io.stamps
                              if (edge, key) in {('up', 'W'), ('down', 'S'), ('up', 'S')}]
        brake_at = self.brake['start'] - self.plan.timeline.source_start
        anchor = saved_xy(self.plan, brake_at)
        brake_fix = next(fix for fix in flight.accepted if fix.stamp == s_down)
        self.assertLess(w_up, s_down)
        self.assertLessEqual(math.dist(brake_fix.xy, anchor) / UNITS, 3.)
        self.assertGreaterEqual(report['tail']['brake_offset_m'], -1.25)
        self.assertLessEqual(report['tail']['brake_offset_m'], 3.)
        self.assertAlmostEqual(s_up - s_down, self.brake['end'] - self.brake['start'])
        self.assertTrue(report['brake_confirmed'])
        self.assertGreaterEqual(sum(fix.stamp > s_up for fix in flight.accepted), 3)
        self.assert_released(flight)
        print('FULL_METRICS', flight.shape, flight.cadence, flight.fault, len(flight.observed),
              w_up, s_down, s_up, flight.clock(), math.dist(brake_fix.xy, anchor) / UNITS,
              report['tail']['brake_offset_m'], report['observations'],
              [r['held_seconds'] for r in report['vertical_actions']])

    def test_raw_and_saved_geometry_finish_at_four_observation_cadences(self):
        for shape in ('raw', 'saved'):
            for cadence in CADENCES:
                with self.subTest(shape=shape, cadence=cadence):
                    self.assert_full_route(ScriptedFlight(self.plan, cadence, shape))

    def test_one_missing_cruise_fix_recovers_without_extra_input(self):
        flight = ScriptedFlight(self.plan, .12, 'raw', fault='short_gap')
        self.assert_full_route(flight)
        self.assertEqual(flight.report['observations']['skipped']['position'], 1)
        self.assertEqual(flight.report['observations']['recovered'], 1)

    def test_v40_measured_rejection_remains_outside_the_control_envelope(self):
        cursor = Progress(self.plan, UNITS)
        cursor.distance = 17.87478455717011 * UNITS
        common = dict(phase='air', source='input_track_sift')
        accepted = Observation(723570.2716339, (1429.996837, 272.807876), 4.9754, **common)
        rejected = Observation(723570.8744623, (1420.81, 285.10), 4.97, heading=132.5103759765625, **common)
        self.assertAlmostEqual(cursor.observe(accepted, reanchor=True) / UNITS, 6.03, places=2)
        for reanchor in (False, True):
            with self.subTest(reanchor=reanchor), self.assertRaisesRegex(ReplayDenied, '超出当前航段纠偏范围'):
                cursor.observe(rejected, reanchor=reanchor)
            self.assertEqual(cursor.distance, 17.87478455717011 * UNITS)
            self.assertIs(cursor.previous, accepted)

    def test_preview_against_steering_delay_and_no_steering_response(self):
        for lag, gain in ((.08, 1.), (.20, 1.), (.20, 0.)):
            with self.subTest(lag=lag, gain=gain):
                flight = RespondingFlight(self.plan, .06, lag=lag, gain=gain)
                with self.assertRaises(ReplayDenied):
                    flight.run()
                self.assert_released(flight)
                self.assertNotIn(('down', 'S'), flight.io.events)
                self.assertEqual(flight.io.events.count(('up', 'W')), 1)
                if gain:
                    self.assertTrue(flight.past_bend)
                    self.assertIn('失焦', flight.report['reason'])
                    self.assertGreater(flight.report['progress_m'], 28.)
                    self.assertEqual([row['key'] for row in flight.report['vertical_actions']], ['Space'])
                    self.assertTrue(flight.report['vertical_actions'][0]['released'])
                else:
                    self.assertFalse(flight.past_bend)
                    self.assertLess(flight.report['progress_m'], 17.87)
                    # 横偏门放宽后，仍不允许一直朝反向追点。
                    self.assertEqual(flight.report['observations']['last_missing'], 'course')
                    self.assertIn('不能确认继续沿当前航段',flight.report['reason'])
                yaw = flight.report['corrections']
                self.assertTrue(yaw)
                self.assertTrue(all(abs(row['pixels']) <= round(6 * self.plan.ppd) for row in yaw))

    def test_v41_last_unpublished_fix_does_not_advance_or_reanchor(self):
        data = json.loads(V41_REPORT.read_bytes())
        report = data['input_track_runs'][0]
        last = next(row for row in reversed(data['trajectory']) if row['kind'] == 'input_track_fix')
        candidate = report['observer']['last']
        self.assertEqual(report['route_id'], ROUTE_ID)
        self.assertEqual(report['observations']['last_missing'], 'projection')
        cursor = Progress(self.plan, UNITS)
        cursor.distance = report['progress_m'] * UNITS
        accepted = Observation(last['capture_timestamp'], (last['x'], last['y']), last['uncertainty_world'], 'air')
        final = Observation(candidate['stamp'], tuple(candidate['fix']['position']), candidate['fix']['sigma'],
                            'air', candidate['heading'])
        cursor.observe(accepted, reanchor=True)
        # 验证几何边界，不推断这帧在现场先命中了哪道门（它也接近租期截止）。
        for reanchor in (False, True):
            with self.subTest(reanchor=reanchor), self.assertRaisesRegex(ReplayDenied, '超出当前航段纠偏范围'):
                cursor.observe(final, reanchor=reanchor)
            self.assertIs(cursor.previous, accepted)
            self.assertEqual(cursor.distance, report['progress_m'] * UNITS)

    def test_v42_world_refresh_only_preserves_the_two_frame_recovery_window(self):
        data = json.loads(V42_REPORT.read_bytes())
        run = data['input_track_runs'][0]
        self.assertEqual(run['route_id'], ROUTE_ID)
        self.assertEqual(run['observations']['last_missing'], 'heading')
        last_accepted = next(row for row in reversed(data['trajectory']) if row['kind'] == 'input_track_fix')
        observer = run['observer']
        recent = [row for row in observer['geometry_results']['recent'] if 90 <= row['frame_seq'] <= 97]
        self.assertEqual([row['frame_seq'] for row in recent], list(range(90, 98)))
        self.assertEqual(last_accepted['frame_seq'], 91)
        self.assertEqual(observer['last']['frame_seq'], 97)
        for fault in ('old', 'good', 'no_world', 'no_heading', 'late', 'late_world', 'nonworld'):
            with self.subTest(fault=fault):
                flight = DropoutFlight(self.plan, (recent, last_accepted, observer['last']), fault)
                reason = '失焦' if fault == 'good' else '非世界界面' if fault == 'nonworld' else '未恢复'
                with self.assertRaisesRegex(ReplayDenied, reason):
                    flight.run()
                events = flight.report['observations']['lease_events']
                actions = [key for kind, key, _ in flight.io.stamps if kind == 'down']
                self.assertEqual(actions, ['W', 'Space'])
                self.assert_released(flight)
                world_frames = [r['frame_seq'] for r in events if r['event'] == 'world_refreshed']
                should_refresh = fault in ('good', 'no_heading', 'late')
                self.assertEqual([n for n in world_frames if n > 91], [93, 95] if should_refresh else [])
                if fault != 'nonworld':
                    # 首个恢复锚点以及中间的世界刷新都不可派发新键或转向。
                    kept = [q for q in flight.events_at_return if 92 <= q <= 96]
                    self.assertEqual(len({flight.events_at_return[q] for q in kept}), 1)
                    for r in events:
                        if r['event'] in ('world_refreshed', 'anchor_only') and r['frame_seq'] > 91:
                            self.assertAlmostEqual(r['position_until'], flight.base + .65)
                if fault == 'good':
                    self.assertFalse(flight.watchdog_errors)
                    self.assertEqual([r['frame_seq'] for r in events if r['event'] == 'recovered'], [97])
                    self.assertEqual([r['frame_seq'] for r in events if r['event'] == 'anchor_only'], [94, 96])
                    self.assertIn(97, [fix.frame_seq for fix in flight.accepted[-7:]])
                    self.assertGreaterEqual(flight.accepted[-1].frame_seq, 100)
                    launch, = flight.report['vertical_actions']
                    self.assertTrue(launch['released'])
                    self.assertAlmostEqual(launch['held_seconds'], launch['seconds'])
                else:
                    self.assertFalse(any(r['event'] == 'recovered' for r in events))
                    if fault != 'nonworld':
                        expiry = flight.base + .65 + (0. if should_refresh else recent[0]['stamp']-last_accepted['capture_timestamp'])
                        [(released_at, why)] = flight.watchdog_errors
                        self.assertAlmostEqual(released_at, expiry)
                        self.assertIn('租期过期', why)
                        self.assertIn(('up', 'W', released_at), flight.watchdog_ups)
                        self.assertIn(('up', 'Space', released_at), flight.watchdog_ups)
                print('V42_DROP', fault, reason, flight.report['progress_m'])

    def irregular_ticks(self):
        data = json.loads(V41_REPORT.read_bytes())
        stamps = [row['capture_timestamp'] for row in data['trajectory'] if row['kind'] == 'input_track_fix']
        return tuple(b - a for a, b in zip(stamps, stamps[1:]))

    def test_v41_irregular_mock_reproduces_old_stop_and_new_control_passes_the_bend(self):
        ticks = self.irregular_ticks()
        for lag, gain, inertia in ((.14, .85, .12), (.11, .8, .09), (.18, .85, .12), (.11, 1., .09)):
            with self.subTest(lag=lag, gain=gain, inertia=inertia):
                def exercise():
                    flight = IrregularFlight(self.plan, ticks, lag=lag, gain=gain, inertia=inertia)
                    with self.assertRaises(ReplayDenied):
                        flight.run()
                    self.assert_released(flight)
                    self.assertNotIn(('down', 'S'), flight.io.events)
                    self.assertEqual(flight.io.events.count(('down', 'W')), 1)
                    self.assertEqual(flight.io.events.count(('up', 'W')), 1)
                    return flight

                with (patch.object(Progress, 'bend', return_value=0.), patch.object(_YawResponse, 'cap', return_value=6.),
                      patch('src.tasks.recorded_follow._FOLLOW_CROSS_TRACK_M', 8.),
                      patch('src.tasks.recorded_follow._FAILURE_BRAKE_SECONDS', 0.)):
                    old = exercise()
                self.assertFalse(old.past_bend)
                self.assertEqual(old.report['observations']['last_missing'], 'projection')
                last = old.report['corrections'][-7:]
                self.assertEqual([row['pixels'] for row in last], [-90] * 7)
                self.assertGreater(last[-1]['cross_track_m'] - last[0]['cross_track_m'], 4.)
                self.assertGreater(last[-1]['at'] - last[0]['at'], .9)
                new = exercise()
                self.assertTrue(new.past_bend, new.report['reason'])
                self.assertIn('失焦', new.report['reason'])  # 通过首弯之后才注入失焦。
                self.assertGreater(new.report['progress_m'], 32.)
                first, = new.report['vertical_actions']
                self.assertTrue(first['released'])
                self.assertAlmostEqual(first['seconds'], first['held_seconds'])
                rows = new.report['corrections']
                self.assertTrue(any(abs(row['pixels']) > 90 for row in rows))
                for a, b in zip(rows, rows[1:]):
                    self.assertGreaterEqual(b['send_at'] - a['send_at'], .12 - 1e-9)
                    if b['cap'] > 6.:
                        self.assertGreater(b['captured_at'], a['receipt_at'])
                        self.assertGreater(angle_diff(b['heading'], a['heading']) * b['error'], 0.)
                    self.assertLessEqual(abs(b['pixels']), min(new.plan.yaw_max_pixels, 225))
                print('V41_AB', lag, gain, old.report['progress_m'], new.report['progress_m'], len(new.bend_fixes))

    def test_v41_irregular_mock_zero_wrong_direction_and_blocked_observer_fail_closed(self):
        ticks = self.irregular_ticks()
        for gain, fault in ((0., None), (-1., None), (.85, 'blocked')):
            with self.subTest(gain=gain, fault=fault):
                flight = IrregularFlight(self.plan, ticks, gain=gain, fault=fault)
                with self.assertRaises(ReplayDenied):
                    flight.run()
                self.assertFalse(flight.past_bend)
                self.assert_released(flight)
                self.assertNotIn(('down', 'S'), flight.io.events)
                self.assertEqual(flight.io.events.count(('down', 'W')), 1)
                if fault:
                    expired, reason = flight.watchdog_errors[-1]
                    self.assertIn('租期过期', reason)
                    self.assertLess(expired, flight.clock())
                    self.assertTrue(all(at < expired for at, _ in flight.yaw_at))
                    self.assertIn(('up', 'W', expired), flight.watchdog_ups)
                else:
                    self.assertTrue(all(row['cap'] == 6. for row in flight.report['corrections']))

    def test_v43_failing_candidate_cannot_be_rescued_by_searching_another_segment(self):
        data = json.loads(V43_REPORT.read_bytes())
        run = data['input_track_runs'][0]
        row = next(f for f in reversed(data['trajectory']) if f['kind'] == 'input_track_fix')
        native = run['observer']['last']
        cursor = Progress(self.plan, UNITS)
        cursor.distance = run['progress_m'] * UNITS
        good = Observation(row['capture_timestamp'], (row['x'],row['y']), row['uncertainty_world'], 'air')
        bad = Observation(native['stamp'], tuple(native['fix']['position']), native['fix']['sigma'], 'air', native['heading'])
        self.assertAlmostEqual(cursor.observe(good, reanchor=True) / UNITS, 6.27, places=2)
        # 单独核对几何，不能据此赋予终帧当时已经失效的输入许可。
        with self.assertRaisesRegex(ReplayDenied, '超出当前航段纠偏范围'):
            cursor.observe(bad, reanchor=True)
        self.assertIs(cursor.previous, good)
        self.assertEqual(cursor.distance, run['progress_m'] * UNITS)

    def test_v43_same_continuous_motion_clears_failed_countersteer(self):
        schedule = v43_schedule()
        self.assertEqual(schedule[1], {107: 'position', 117: 'heading'})
        # 两个方向的贴近扰动沿用相同硬件假设；不是对游戏灵敏度、时滞的现场标定。
        for lag, timing in ((.22,.96), (.22,.97), (.23,.96), (.22,1.)):
            with self.subTest(lag=lag, timing=timing):
                def exercise():
                    flight = ContinuousFlight(self.plan, schedule, lag=lag, inertia=.24, gain=1.24,
                                              speed_after=10.55, course_delay=.13, timing=timing)
                    with self.assertRaises(ReplayDenied):
                        flight.run()
                    self.assert_released(flight)
                    self.assertEqual([key for kind,key,_ in flight.io.stamps if kind == 'down'], ['W','Space'])
                    self.assertEqual(flight.io.events.count(('up','W')), 1)
                    self.assertTrue(flight.release_during_capture)
                    [action] = flight.report['vertical_actions']
                    self.assertTrue(action['released'])
                    self.assertAlmostEqual(action['held_seconds'], self.plan.vertical[0].until-self.plan.vertical[0].at)
                    self.assertEqual(flight.report['observations']['recovered'], 2)
                    return flight

                with (patch.object(Progress, 'straight_course', return_value=None),
                      patch('src.tasks.recorded_follow._FOLLOW_CROSS_TRACK_M', 8.),
                      patch('src.tasks.recorded_follow._FAILURE_BRAKE_SECONDS', 0.)):
                    old = exercise()
                new = exercise()
                late_peak = lambda f: max(abs(offset) for _,s,offset,_ in f.lateral if s >= 34.)
                if timing != 1.:
                    self.assertIsNone(old.passed_at)
                    self.assertTrue(45. <= old.report['progress_m'] <= 51.)
                    self.assertEqual(old.report['observations']['last_missing'], 'projection')
                    tail = old.report['corrections'][-5:]
                    self.assertEqual([r['pixels'] for r in tail], [90]*5)
                    self.assertGreater(tail[-1]['cross_track_m']-tail[0]['cross_track_m'], 3.)
                    self.assertTrue(old.watchdog_errors)
                self.assertIsNotNone(new.passed_at)
                self.assertIn('失焦', new.report['reason'])  # 测试通过截面后主动收尾。
                self.assertFalse(new.watchdog_errors)
                self.assertGreaterEqual(len(new.after), 5)
                self.assertLess(late_peak(new), min(3., late_peak(old)))
                self.assertTrue(any(row['reason'] == 'already_turning' for row in new.report['yaw_holds']))
                rows = new.report['corrections']
                self.assertFalse({row['frame_seq'] for row in rows} & {107,108,117,118})
                self.assertTrue(all(abs(r['pixels']) <= min(new.plan.yaw_max_pixels, 225) for r in rows))
                self.assertTrue(all(b['send_at']-a['send_at'] >= .12-1e-9 for a,b in zip(rows,rows[1:])))
                print('V43_AB', lag, timing, round(old.report['progress_m'],2), round(new.report['progress_m'],2),
                      round(late_peak(old),2), round(late_peak(new),2), len(new.after))

    def test_v43_late_position_blackout_with_fresh_world_must_still_release(self):
        flight = ContinuousFlight(self.plan, v43_schedule(), lag=.22, inertia=.24, gain=1.24,
                                  speed_after=10.55, course_delay=.13, timing=.96, fault='late_blackout')
        with self.assertRaises(ReplayDenied):
            flight.run()
        self.assertIsNone(flight.passed_at)
        self.assert_released(flight)
        last = flight.report['observations']['lease_events'][-1]
        self.assertEqual(last['event'], 'stopped')
        self.assertLess(last['position_until'], last['world_until'])
        [(expired, reason)] = flight.watchdog_errors
        self.assertIn('租期过期', reason)
        self.assertAlmostEqual(expired, last['position_until'])
        self.assertIn(('up','W',expired), flight.watchdog_ups)
        self.assertTrue(all(row['frame_seq'] < 117 for row in flight.report['corrections']))
        self.assertEqual([key for kind,key,_ in flight.io.stamps if kind == 'down'], ['W','Space'])

    def test_v44_second_space_dropout_then_all_actions_and_brake(self):
        data = json.loads(V44_REPORT.read_bytes())
        old = SecondSpaceFlight(self.plan,data)
        with patch('src.tasks.recorded_follow._vertical_start_allowed',
                   side_effect=lambda distance,start,end,units: start <= distance < end and distance-start <= 3.*units):
            with self.assertRaisesRegex(ReplayDenied, '已越过源 Space 升降开始窗口'):
                old.run()
        self.assert_released(old)
        self.assertEqual(old.report['vertical_start']['frame_seq'],188)
        self.assertAlmostEqual(old.report['progress_m'],68.7363,places=3)
        self.assertEqual([key for kind,key,_ in old.io.stamps if kind=='down'],['W','Space','S'])
        self.assertEqual(old.report['failure_brake']['status'],'released')
        self.assertAlmostEqual(old.report['failure_brake']['held_seconds'],.12)
        self.assertLess(next(t for e,k,t in old.io.stamps if (e,k)==('up','W')),
                        next(t for e,k,t in old.io.stamps if (e,k)==('up','S')))

        new = SecondSpaceFlight(self.plan,data)
        self.assert_full_route(new)
        second = new.report['vertical_actions'][1]
        self.assertTrue(second['recovered_frame'])
        self.assertAlmostEqual(second['press_offset_m'],3.537,places=3)
        self.assertTrue(second['released'])
        self.assertFalse(_vertical_start_allowed(21.,14.,23.,1.))
        self.assertFalse(_vertical_start_allowed(18.,14.,18.,1.))
        self.assertFalse(_vertical_start_allowed(13.99,14.,18.,1.))
        print('V44_WINDOW',old.report['progress_m'],second['press_offset_m'],new.report['status'])

    def test_v44_command_driven_mock_passes_both_ascents_and_continues(self):
        for timing in (.96, 1.):
            flight = ContinuousFlight(self.plan,v43_schedule(),lag=.22,inertia=.24,gain=1.24,
                                      speed_after=10.55,course_delay=.13,timing=timing,checkpoint_m=86.)
            with self.subTest(timing=timing), self.assertRaisesRegex(ReplayDenied,'失焦'):
                flight.run()
            self.assertIsNotNone(flight.passed_at)
            self.assert_released(flight)
            self.assertFalse(flight.watchdog_errors)
            self.assertEqual([key for kind,key,_ in flight.io.stamps if kind=='down'],['W','Space','Space'])
            self.assertEqual(flight.report['observations']['recovered'],2)
            for row in flight.report['vertical_actions']:
                self.assertTrue(row['released'])
                self.assertAlmostEqual(row['held_seconds'],row['seconds'])
            self.assertGreater(flight.report['progress_m'],86.)
            print('V44_CONTINUOUS',timing,flight.report['progress_m'])

    def test_command_driven_mock_completes_whole_route_with_brake(self):
        for lag,inertia,gain,course,cadence,decay in (
            (.17,.14,1.08,.08,.06,2.6), (.10,.09,1.05,0.,.08,2.), (.13,.16,1.15,.06,.10,2.),
        ):
            with self.subTest(lag=lag,cadence=cadence):
                flight = WholeMotionFlight(self.plan,v43_schedule(),lag=lag,inertia=inertia,gain=gain,
                    course_delay=course,timing=.96,cadence=cadence,brake_decay=decay)
                self.assertEqual(flight.run()['status'],'complete')
                self.assertEqual([key for kind,key,_ in flight.io.stamps if kind=='down'],['W', *[a.value for a in self.plan.vertical], 'S'])
                self.assertEqual([key for kind,key,_ in flight.io.stamps if kind=='up'],[*[a.value for a in self.plan.vertical], 'W', 'S'])
                self.assertEqual(flight.report['observations']['recovered'],2)
                self.assertTrue(flight.report['brake_confirmed'])
                self.assertLessEqual(math.dist(flight.accepted[-1].xy,self.plan.geometry[-1])/UNITS,6.)
                self.assertFalse(flight.watchdog_errors)
                for action,row in zip(self.plan.vertical,flight.report['vertical_actions'],strict=True):
                    self.assertTrue(row['released'])
                    self.assertAlmostEqual(row['held_seconds'],action.until-action.at)
                self.assert_released(flight)
                print('WHOLE_MOTION',lag,cadence,flight.report['progress_m'])

    def test_v45_recalibration_uses_one_bounded_hold_then_fresh_confirmation(self):
        data = json.loads(V45_REPORT.read_bytes())
        for case in ('old','recovered','never'):
            with self.subTest(case=case):
                flight = RecalibratingFlight(self.plan,data,never_recovers=case=='never')
                with patch('src.tasks.recorded_follow._POSITION_RECALIBRATION_GRACE',0. if case=='old' else .20):
                    with self.assertRaises(ReplayDenied):
                        flight.run()
                obs = flight.report['observations']
                events = obs['lease_events']
                holds = [row for row in events if row['event']=='recalibration_hold']
                self.assertEqual([row['frame_seq'] for row in holds],[118])
                advanced = [fix.frame_seq for fix in flight.accepted[-5:]]
                self.assertNotIn(126,advanced)  # 真实首个新位置只是锚点。
                self.assertEqual(127 in advanced,case=='recovered')
                self.assertEqual(obs['recovered'],int(case=='recovered'))
                self.assertEqual([key for kind,key,_ in flight.io.stamps if kind=='down'],['W','Space'])
                self.assertFalse(set(range(118,127)) & {r['frame_seq'] for r in flight.report['corrections']})
                if case!='recovered':
                    [(stopped, reason)] = flight.watchdog_errors
                    self.assertIn('租期过期',reason)
                    self.assertIn(('up','W',stopped),flight.watchdog_ups)
                    self.assertAlmostEqual(stopped,flight.begin+(.65 if case=='old' else .85))
                self.assert_released(flight)

    def test_v46_measured_straight_motion_can_wait_for_arrow_but_never_steers_blind(self):
        data = json.loads(V46_REPORT.read_bytes())
        run = data['input_track_runs'][0]
        base, final = data['trajectory'][-1], run['observer']['last']
        self.assertEqual((base['frame_seq'],final['frame_seq']), (394,404))
        self.assertEqual(final['heading_reason'],'score')
        self.assertTrue(final['fix']['accepted'])
        stamps = {row['frame_seq']:row['stamp'] for row in run['observer']['geometry_results']['recent']}
        start = base['capture_timestamp']
        last = final['stamp']
        plan = self.plan
        point = (base['x'],base['y'])
        finish = tuple(final['fix']['position'])
        index = bisect_right(plan.distances,run['progress_m']*UNITS)-1
        dist = plan.distances[index:index+2]
        u = (run['progress_m']*UNITS-dist[0])/(dist[1]-dist[0])
        begin = plan.timeline.times[index]+u*(plan.timeline.times[index+1]-plan.timeline.times[index])

        class ArrowGap(ScriptedFlight):
            def __init__(self, fault):
                super().__init__(plan,.06,'saved')
                self.fault = None
                self.case = fault
                self.index = 0

            def observe_follow(self, world_evidence):
                if self.clock()+self.cadence < begin:
                    fix = self.observe()
                    return replace(fix,frame_seq=None) if fix is not None else None
                seq = 394+self.index
                self.index += 1
                self.frame += 1
                if seq > 410 and self.case == 'recovered':
                    self.focused = False
                    return None
                t = stamps[seq]-start if seq <= 404 else last-start+.05*(seq-404)
                capture = begin+t
                self.advance(capture)
                # 中间几何判决和帧时间来自实测；未保存的坐标和恢复帧显式用线性替身。
                f = t/(last-start)
                x,y = (a+f*(b-a) for a,b in zip(point,finish))
                if self.case == 'sideways' and 394 < seq <= 404:
                    x,y = point[0]-f*(finish[1]-point[1]), point[1]+f*(finish[0]-point[0])
                world_evidence(capture,seq)
                self.advance(capture + (final['age_ms']/1000 if seq == 404 else .027))
                heading = 43. if seq == 394 or self.case == 'recovered' and seq >= 405 else None
                return Observation(capture,(x,y),final['fix']['sigma'],'air',heading,capture,
                                   source='input_track_sift',frame_seq=seq,frame_id=self.frame,token=(ROUTE_ID,))

        for case in ('old','recovered','sideways','persistent'):
            with self.subTest(case=case):
                flight = ArrowGap(case)
                with (patch('src.tasks.recorded_follow._HEADING_HOLD_SECONDS',0. if case=='old' else 1.15),
                      patch('src.tasks.recorded_follow._FAILURE_BRAKE_SECONDS',0. if case=='old' else .12)):
                    with self.assertRaises(ReplayDenied):
                        flight.run()
                events = flight.report['observations']['lease_events']
                holds = [e for e in events if e['event']=='heading_hold']
                self.assertEqual(bool(holds),case in ('recovered','persistent'))
                self.assertEqual(any(e['event']=='recovered' and e['frame_seq']==406 for e in events),case=='recovered')
                self.assertFalse(set(range(395,406)) & {r['frame_seq'] for r in flight.report['corrections']})
                self.assertEqual([key for kind,key,_ in flight.io.stamps if kind=='down'],
                                 ['W', *['Space']*5, *(['S'] if case=='persistent' else [])])
                self.assert_released(flight)
                if case != 'recovered':
                    self.assertIn('朝向连续缺失',flight.report['reason'])
                    if case=='persistent':
                        self.assertEqual(flight.report['failure_brake']['status'],'released')
                        self.assertAlmostEqual(flight.report['failure_brake']['held_seconds'],.12)
                        w_up = next(i for i,(e,k,_) in enumerate(flight.io.stamps) if (e,k)==('up','W'))
                        self.assertEqual([(e,k) for e,k,_ in flight.io.stamps[w_up:]], [('up','W'),('down','S'),('up','S')])
                    else:
                        self.assertTrue(flight.watchdog_errors)
                        self.assertLessEqual(flight.watchdog_errors[-1][0],begin+.65+1e-7)

    def test_real_217m_failure_brakes_before_the_position_lease_expires(self):
        data = json.loads(V46_BRAKE_REPORT.read_bytes())
        run = data['input_track_runs'][0]
        accepted = data['trajectory'][-24:]
        first, last = accepted[0], accepted[-1]
        final = run['observer']['last']
        self.assertAlmostEqual(run['progress_m'],217.29,places=2)
        self.assertNotIn('failure_brake',run)
        plan = self.plan
        start_xy = (first['x'],first['y'])
        _, begin = min((math.dist(start_xy,p), plan.timeline.times[i]+t*(plan.timeline.times[i+1]-plan.timeline.times[i]))
                       for i,(a,b) in enumerate(zip(plan.geometry,plan.geometry[1:]))
                       for t,p,length in (project(start_xy,a,b),) if length)
        stamps = {row['frame_seq']:row['stamp'] for row in run['observer']['geometry_results']['recent']}
        delays = {row['frame_seq']:row['evaluated_at']-row['captured_at'] for row in run['observations']['lease_events']
                  if row['event'] in ('skipped','anchor_only','stopped')}
        angles = {row['frame_seq']:row['heading'] for row in run['corrections']}
        a,b = (last['x'],last['y']),tuple(final['fix']['position'])
        span = final['stamp']-last['capture_timestamp']
        samples = [(r['frame_seq'],r['capture_timestamp'],(r['x'],r['y']),r['uncertainty_world']) for r in accepted]
        for seq in range(last['frame_seq']+1,final['frame_seq']+1):
            stamp = stamps[seq]
            # 被拒绝的中间坐标未留存：保留真实时序，以末两次有坐标的帧构造运动替身。
            ratio = (stamp-last['capture_timestamp'])/span
            samples.append((seq,stamp,tuple(x+(y-x)*ratio for x,y in zip(a,b)),final['fix']['sigma']))

        class LateDrift(ScriptedFlight):
            def __init__(self, fault):
                super().__init__(plan,.06,'saved')
                self.case, self.index = fault, 0

            def observe_follow(self, world_evidence):
                if self.clock()+self.cadence < begin:
                    return self.observe()
                if self.index == len(samples):
                    self.advance(max(self.clock(),self.owner.valid_until)+.001)
                    return None
                seq,stamp,xy,sigma = samples[self.index]
                self.index += 1
                self.frame += 1
                captured = begin+stamp-first['capture_timestamp']
                self.advance(captured)
                world_evidence(captured,seq)
                self.advance(captured+delays.get(seq,.027))
                if self.case == 'blind' and seq > last['frame_seq']:
                    return None
                heading = angles.get(seq,angles[max(k for k in angles if k <= seq)])
                return Observation(captured,xy,sigma,'air',heading,captured,
                                   source='input_track_sift',frame_seq=seq,frame_id=self.frame,token=(ROUTE_ID,))

        for case in ('old','brake','blind'):
            with self.subTest(case=case), patch('src.tasks.recorded_follow._FAILURE_BRAKE_SECONDS',0. if case=='old' else .12):
                flight = LateDrift(case)
                with self.assertRaisesRegex(ReplayDenied,'未恢复|未能重新确认'):
                    flight.run()
                self.assert_released(flight)
                down = [k for e,k,_ in flight.io.stamps if e=='down']
                self.assertEqual(down,['W',*['Space']*5,*(['S'] if case=='brake' else [])],
                                 (flight.report.get('failure_brake'),flight.report['observations']['lease_events'][-12:]))
                if case == 'brake':
                    receipt = flight.report['failure_brake']
                    self.assertEqual(receipt['status'],'released')
                    self.assertLessEqual(receipt['before_brake']['W'],receipt['send_at'])
                    self.assertAlmostEqual(receipt['held_seconds'],.12)
                    self.assertLess(receipt['frame_seq'],final['frame_seq'])
                    self.assertFalse(flight.watchdog_errors)
                else:
                    self.assertTrue(flight.watchdog_errors)

    def test_v47_arrow_recovery_before_the_second_ascent_stays_in_the_original_window(self):
        data = json.loads(V47_REPORT.read_bytes())
        run = data['input_track_runs'][0]
        events = run['observations']['lease_events']
        base = data['trajectory'][-1]
        final = run['observer']['last']
        self.assertEqual((base['frame_seq'],final['frame_seq']),(178,196))
        self.assertEqual(run['observations']['last_missing'],'heading')
        plan = self.plan
        x0,y0 = base['x'],base['y']
        x1,y1 = final['fix']['position']
        span = final['stamp']-base['capture_timestamp']
        by_seq = {r['frame_seq']:r for r in events if r['event'] in ('skipped','anchor_only','stopped')}
        world_frames = {r['frame_seq'] for r in events if r['event']=='world_refreshed'}
        s = run['progress_m']*UNITS
        i = bisect_right(plan.distances,s)-1
        fraction = (s-plan.distances[i])/(plan.distances[i+1]-plan.distances[i])
        begin = plan.timeline.times[i]+fraction*(plan.timeline.times[i+1]-plan.timeline.times[i])
        _, source_end = min((math.dist((x1,y1),p),plan.timeline.times[j]+t*(plan.timeline.times[j+1]-plan.timeline.times[j]))
                            for j,(a,b) in enumerate(zip(plan.geometry,plan.geometry[1:]))
                            for t,p,length in (project((x1,y1),a,b),) if length)

        class AscentGap(ScriptedFlight):
            def __init__(self, case):
                super().__init__(plan,.06,'saved')
                self.case, self.index, self.world = case,0,None
                self.shift = source_end-(begin+span+final['age_ms']/1000)

            def observe_follow(self, world_evidence):
                if self.clock()+self.cadence < begin:
                    fix = self.observe()
                    return replace(fix,frame_seq=None) if fix is not None else None
                seq = 178+self.index
                self.index += 1
                self.frame += 1
                if seq > 196:
                    t = self.clock()+self.cadence
                    self.advance(t)
                    if self.case == 'position_lost':
                        return None
                    src = t+self.shift
                    return replace(self.measure(src),stamp=t,world_stamp=t,frame_seq=seq)
                row = by_seq.get(seq)
                delta = row['captured_at']-base['capture_timestamp'] if row else (seq-178)*.035
                stamp = begin+delta
                age = row['evaluated_at']-row['captured_at'] if row else .025
                self.advance(stamp)
                if seq==178 or seq in world_frames:
                    self.world = stamp
                    world_evidence(stamp,seq)
                self.advance(stamp+age)
                if row and row.get('issue','').startswith('position:') or self.case=='position_lost' and seq>178:
                    return None
                # 日志只保存了两端坐标，中间位置逐帧插值，不冒充已保留的实测点。
                f = delta/span
                x,y = x0+f*(x1-x0),y0+f*(y1-y0)
                heading = 213. if seq==178 or seq in (192,195,196) else None
                if self.case=='outside' and seq >= 195:
                    x,y = x1-12.,y1-8.
                return Observation(stamp,(x,y),final['fix']['sigma'],'air',heading,self.world,
                                   source='input_track_sift',frame_seq=seq,frame_id=self.frame,token=(ROUTE_ID,))

        for case in ('old','recover','outside','position_lost'):
            with (self.subTest(case=case),
                  patch('src.tasks.recorded_follow._HEADING_HOLD_SECONDS',0. if case=='old' else 1.15),
                  patch('src.tasks.recorded_follow._FAILURE_BRAKE_SECONDS',0. if case=='old' else .12)):
                flight = AscentGap(case)
                if case=='recover':
                    self.assertEqual(flight.run()['status'],'complete')
                    second = flight.report['vertical_actions'][1]
                    self.assertTrue(second['released'])
                    self.assertTrue(second['recovered_frame'])
                    self.assertAlmostEqual(second['press_offset_m'],4.626,places=2)
                    self.assertAlmostEqual(second['held_seconds'],second['seconds'])
                    self.assertTrue(flight.report['brake_confirmed'])
                else:
                    with self.assertRaises(ReplayDenied):
                        flight.run()
                    self.assertEqual([k for e,k,_ in flight.io.stamps if e=='down' and k=='Space'],['Space'])
                    if case == 'outside':
                        self.assertEqual(flight.report['failure_brake']['status'],'released')
                    else:
                        self.assertNotIn(('down','S'),flight.io.events)
                self.assertFalse(set(range(179,196)) & {r['frame_seq'] for r in flight.report['corrections']})
                self.assert_released(flight)

    def test_retained_arrow_rejects_use_only_a_fresh_consistent_bright_core(self):
        import hashlib
        import cv2
        import numpy as np
        from src.autopilot.arrow import ArrowReader
        from src.tasks import input_track_replay

        for report,progress,prior,expected,reason,source,sigma in (
            (V48_REPORT,327.75,82.6,66.4,'off_center','altitude_core_sprite',8.),
            (V49_REPORT,323.76,117.6,107.1,'score','follow_core_sprite',10.),
        ):
            data = json.loads(report.read_bytes())
            run = data['input_track_runs'][0]
            native = run['observer']['last']
            self.assertAlmostEqual(run['progress_m'],progress,places=2)
            self.assertEqual(native['fix']['reason'],'recording_geometry_geometry_budget')
            debug, = data['failure_debug']
            meta = debug['frames']['latest_capture']
            frame = cv2.imdecode(np.fromfile(Path(debug['output_dir'])/meta['image'],dtype=np.uint8),cv2.IMREAD_COLOR)
            self.assertEqual(hashlib.sha256(frame.tobytes()).hexdigest(),meta['sha256'])
            observer = object.__new__(input_track_replay.TaskObserver)
            observer.arrow = ArrowReader(asset_dir=FIXTURE.parents[1]/'assets/map')
            stamp = native['stamp']
            for enabled,age,delay,reference,expect in (
                (False,.46,.153,prior,False),(True,.46,.153,prior,True),(True,.46,.299,prior,False),
                (True,.90,.153,prior,False),(True,.46,.153,170.,False),
            ):
                with self.subTest(reason=reason,enabled=enabled,age=age,delay=delay,reference=reference), patch.object(
                    input_track_replay,'CLOCK',return_value=stamp+delay,
                ):
                    observer._last_reliable_arrow = (stamp-age,reference)
                    row = {'ms':{}}
                    heading = observer._heading(frame,stamp,row,required=True,soft=True,follow_core=enabled)
                    if expect:
                        self.assertAlmostEqual(heading,expected,delta=2.)
                        self.assertEqual(row['heading_source'],source)
                        self.assertEqual(row['heading_baseline_reason'],reason)
                        self.assertGreaterEqual(row['heading_sigma'],sigma)
                    else:
                        self.assertIsNone(heading)
                        self.assertEqual(row['heading_reason'],reason)

    def test_v49_heading_gap_recovers_before_expiry_or_brakes_with_live_position(self):
        data = json.loads(V49_REPORT.read_bytes())
        report, = data['input_track_runs']
        base = data['trajectory'][-1]
        final = report['observer']['last']
        self.assertEqual((base['frame_seq'],final['frame_seq']),(506,515))
        self.assertFalse(final['fix']['accepted'])
        raw_start = base['capture_timestamp']
        span = final['stamp']-raw_start
        self.assertGreater(span+final['age_ms']/1000,.65)
        events = report['observations']['lease_events']
        decisions = {r['frame_seq']: r for r in events if r['event'] in ('skipped','anchor_only')}
        world = {r['frame_seq']: r for r in events if r['event']=='world_refreshed'}
        s = report['progress_m']*UNITS
        plan = self.plan
        i = bisect_right(plan.distances,s)-1
        a,b = plan.distances[i:i+2]
        t0,t1 = plan.timeline.times[i:i+2]
        begin = t0+(s-a)/(b-a)*(t1-t0)
        x0,y0 = base['x'],base['y']
        x1,y1 = final['fix']['position']
        reference = report['corrections'][-1]['heading']

        class BendGap(ScriptedFlight):
            def __init__(self, case):
                super().__init__(plan,.06,'saved')
                self.seq, self.world, self.case = 505,begin,case

            def observe_follow(self, set_world):
                if self.clock()+self.cadence < begin:
                    fix = self.observe()
                    return replace(fix,frame_seq=None) if fix is not None else None
                self.seq += 1
                self.frame += 1
                seq = self.seq
                if seq > 515:
                    self.focused = False
                    return None
                row = decisions.get(seq)
                delta = row['captured_at']-raw_start if row is not None else 0.
                stamp = begin+delta
                self.advance(stamp)
                if seq in world:
                    self.advance(begin+world[seq]['evaluated_at']-raw_start)
                    self.world = stamp
                    set_world(stamp,seq)
                age = row['evaluated_at']-row['captured_at'] if row is not None else .075
                self.advance(stamp+age)
                if (self.case=='blackout' and seq>=511) or seq==515 and self.case!='late_core':
                    return None
                # 507–514 的位置未留存；在已保存两端之间插值只用于验证控制时序。
                f = delta/span
                xy = (x0+f*(x1-x0),y0+f*(y1-y0))
                core = self.case=='recovered' and 511<=seq<=514 or self.case=='late_core' and seq==515
                heading = 107.1 if core else reference if seq in (506,510) else None
                return Observation(stamp,xy,base['uncertainty_world'],'air',heading,self.world,
                                   source='input_track_sift',frame_seq=seq,frame_id=self.frame,token=(ROUTE_ID,),
                                   heading_sigma=10. if core else 3. if heading is not None else None)

        for case in ('recovered','brake','late_core','blackout'):
            with self.subTest(case=case), patch('src.tasks.recorded_follow._FAILURE_BRAKE_SECONDS',
                                                0. if case=='late_core' else .12):
                flight = BendGap(case)
                with self.assertRaises(ReplayDenied):
                    flight.run()
                rows = flight.report['observations']['lease_events']
                self.assertFalse(any(row['event']=='heading_hold' and row['frame_seq'] in range(506,516) for row in rows))
                self.assertFalse(any(row['frame_seq'] in range(507,511) for row in flight.report['corrections']))
                self.assertEqual([k for e,k,_ in flight.io.stamps if e=='down'],
                                 ['W',*['Space']*5,*(['S'] if case=='brake' else [])])
                self.assert_released(flight)
                if case=='recovered':
                    self.assertTrue(any(row['event']=='recovered' and row['frame_seq']==511 for row in rows))
                    self.assertNotIn('failure_brake',flight.report)
                    turns = [row for row in flight.report['corrections'] if row['frame_seq'] in range(511,515)]
                    self.assertTrue(turns)
                    self.assertTrue(all(row['cap']==6. and not row['confident'] for row in turns))
                elif case=='brake':
                    receipt = flight.report['failure_brake']
                    self.assertEqual(receipt['status'],'released')
                    self.assertEqual(receipt['frame_seq'],514)
                    self.assertLess(receipt['release_at'],begin+.65)
                else:
                    self.assertTrue(flight.watchdog_errors)
                    self.assertFalse(any(f.frame_seq==515 for f in flight.accepted))

    def test_stalled_coast_expires_without_brake(self):
        flight = ScriptedFlight(self.plan, .12, 'saved', fault='stall')
        with self.assertRaisesRegex(ReplayDenied, '滑行期间未确认原刹车位置'):
            flight.run()
        self.assert_no_brake(flight)
        self.assertFalse(flight.watchdog_errors)
        self.assertTrue(any(fix.stamp > flight.w_released_at for fix in flight.accepted))
        print('STALL_METRICS', flight.w_released_at, flight.clock(), flight.report['reason'])

    def test_focus_loss_between_w_release_and_next_fix_prevents_brake(self):
        flight = ScriptedFlight(self.plan, .12, 'saved', fault='focus')
        with self.assertRaisesRegex(ReplayDenied, '失焦'):
            flight.run()
        self.assert_no_brake(flight)
        [(lost_at, reason)] = flight.watchdog_errors
        self.assertIn('失焦', reason)
        self.assertLess(flight.w_released_at, lost_at)
        self.assertLess(lost_at, flight.observed[-1].stamp)
        self.assertEqual(flight.accepted[-1].stamp, flight.w_released_at)
        print('FOCUS_METRICS', flight.w_released_at, lost_at, flight.observed[-1].stamp)

    def assert_no_brake(self, flight):
        self.assertEqual(flight.report['status'], 'rejected')
        self.assertIsNotNone(flight.w_released_at)
        self.assertEqual(flight.io.events.count(('down', 'W')), 1)
        self.assertEqual(flight.io.events.count(('up', 'W')), 1)
        self.assertNotIn(('down', 'S'), flight.io.events)
        self.assertEqual(len(flight.report['vertical_actions']), 6)
        self.assert_released(flight)
