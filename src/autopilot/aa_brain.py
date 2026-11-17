"""AA有界连续转身：小步转镜头，持W内确认方向，不用S反复打断跟随。"""
from __future__ import annotations

from collections import deque
import math

from .brain import ALIGN, CRUISE, FAILED, PIVOT, Brain, Command
from .camera_course import aa_stationary_evidence
from .geometry import angle_diff
from .guidance import pursuit_course, yaw_pixels


class AABrain(Brain):
    ARROW_MAX_AGE = .6
    ALIGN_BURST_DEGREES = 90.
    PIVOT_DISTANCE_M = 25.
    RECONFIRM_MAX_S = 2.5
    RECOVERY_MAX_S = 9.  # 停键＋唯一一次取证重试的墙钟硬上限，不随resume/phase重置。
    STOP_DRIFT_M = 6.

    def __init__(self, *args, **kwargs):
        super().__init__(*args, **kwargs)
        self._alignment_deadline = None
        self._alignment_cursor = self.cursor
        self._alignment_origin = None
        self._yaw_burst = 0.
        self._turn_arrows = deque(maxlen=16)
        self._reconfirm = None
        self._recovery_deadline = None
        self._retry_used = False
        self._recovery_arrows = deque(maxlen=16)

    def tick(self, t, st, fixes):
        # 恢复态先于基准lost/arrival处理：不能借重锚或resume绕过恢复硬期限。
        if self._recovery_deadline is not None and self.phase != FAILED:
            cmd = self._recovery_tick(t, st, fixes)
            if cmd is not None:
                self._last_t = t
                return self._finish(st, cmd)
        return super().tick(t, st, fixes)

    def _fail_alignment(self, t, st, cmd, reason, *, code=None, diagnostics=None):
        self._pivot = None
        self._pivot_done = False
        self._force_brake = bool(self.cfg.brake_enabled and st.holding)
        self.fail_reason = reason
        self.events.append(dict(event='aa_pivot_recovery_failed', at=t, cursor=self.cursor,
                                reason=reason, code=code, diagnostics=diagnostics))
        self._set(FAILED, t)
        cmd.hold, cmd.yaw_pixels = False, 0
        cmd.request, cmd.reason = 'fail', reason

    def _recovery_tick(self, t, st, fixes):
        cmd = Command()
        recovery = self._reconfirm
        if recovery is None:
            if t >= self._recovery_deadline:
                self._fail_alignment(t, st, cmd, '连续转身重确认超过恢复硬期限',
                                     code='recovery_timeout')
                return cmd
            if self._lost(t, st) or self.phase != PIVOT:
                self._fail_alignment(t, st, cmd, '连续转身取证重试定位丢失/阶段被打断',
                                     code='retry_interrupted')
                return cmd
            return None
        moved = math.dist(st.position, recovery['origin']) / self.g.units
        # 松键后的取证不能先要求KF低速：新SIFT正是修正残余速度的输入。
        # released_since只界定采样代次；quiet_since仍严格控制停稳重试准入。
        released = not st.holding
        if not released:
            recovery['released_since'] = None
        elif recovery['released_since'] is None:
            recovery['released_since'] = t
        slow = math.isfinite(st.speed) and st.speed <= self.cfg.stop_speed_m * self.g.units
        if not released or not slow:
            recovery['quiet_since'] = None
            self._recovery_arrows.clear()
        elif recovery['quiet_since'] is None:
            recovery['quiet_since'] = t
        raw = self._raw_heading(t, st)
        stamp = st.arrow_captured_at
        since = recovery['quiet_since']
        if since is not None and raw is not None and stamp >= since:
            if not self._recovery_arrows or stamp > self._recovery_arrows[-1][0]:
                self._recovery_arrows.append((stamp, raw, st.arrow_sigma or math.inf))
        diagnostics = dict(elapsed_s=t-recovery['started'],
            drift_m=moved if math.isfinite(moved) else None,
            deadline=recovery['deadline'], hard_deadline=self._recovery_deadline,
            released_since=recovery['released_since'], quiet_since=since, holding=st.holding,
            speed_m_s=st.speed/self.g.units if math.isfinite(st.speed) else None)
        evidence = aa_stationary_evidence(t, t if since is None else since,
            self._recovery_arrows, fixes if since is not None else [], self.g.units,
            diagnostics=diagnostics)
        diagnostics['gates'].update(released=released, stop_speed=slow,
            drift=math.isfinite(moved) and moved <= self.STOP_DRIFT_M,
            reconfirm_time=t < recovery['deadline'], hard_time=t < self._recovery_deadline)
        diagnostics['failed_gates'] = [k for k, ok in diagnostics['gates'].items() if not ok]
        recovery['diagnostics'] = diagnostics
        # 只在门状态变化时记一次；失败事件始终包含当前完整指标，避免共用误导错误。
        signature = tuple(diagnostics['failed_gates'])
        if recovery.get('gate_signature') != signature:
            recovery['gate_signature'] = signature
            self.events.append(dict(event='aa_pivot_reconfirm_gate', at=t, cursor=self.cursor,
                                    diagnostics=diagnostics))
        if t >= self._recovery_deadline:
            self._fail_alignment(t, st, cmd, '连续转身重确认超过恢复硬期限',
                                 code='recovery_timeout', diagnostics=diagnostics)
            return cmd
        if not diagnostics['gates']['drift']:
            self._fail_alignment(t, st, cmd, '连续转身停键滑行越界',
                                 code='stop_drift', diagnostics=diagnostics)
            return cmd
        if t >= recovery['deadline']:
            self._fail_alignment(t, st, cmd, '连续转身停键重确认超时',
                                 code='reconfirm_timeout', diagnostics=diagnostics)
            return cmd
        if not released or not slow or evidence is None:
            return cmd
        self.events.append(dict(event='aa_pivot_reconfirmed', at=t, cursor=self.cursor,
                                evidence=evidence, camera=st.camera_yaw))
        self._reconfirm = None
        self._alignment_deadline = min(t+self.cfg.pivot_max_s, self._recovery_deadline)
        self._alignment_origin = st.position
        self._turn_arrows.clear()
        self._set(PIVOT, t)
        self._pivot = dict(started=t, retry=True)
        # 本tick保持松键；下tick才重新采集连续W运动证据，不使用停键前窗口。
        return cmd

    def resume(self, t, reason):
        if self.phase == FAILED:
            return  # 最终失败不可被迟到的守卫松键回调复活。
        if self._recovery_deadline is not None:
            self.events.append(dict(event='brain_resume', at=t, reason=reason, cursor=self.cursor))
            self._turn_arrows.clear()
            if self._reconfirm is not None:
                self._reconfirm['released_since'] = None
                self._reconfirm['quiet_since'] = None
                self._recovery_arrows.clear()
            self._set(PIVOT, t)
            return  # 不重新计时/补鼠标突发；继续停键确认或唯一取证重试。
        return super().resume(t, reason)

    def note_yaw(self, pixels, ppd):
        if self.phase == ALIGN:
            self._yaw_burst += abs(pixels) / max(ppd, .1)

    def _raw_heading(self, t, st):
        heading, captured = st.arrow_heading, st.arrow_captured_at
        if (type(heading) not in (int, float) or type(captured) not in (int, float)
                or not math.isfinite(heading) or not math.isfinite(captured)
                or not 0. <= t - captured <= self.ARROW_MAX_AGE):
            return None
        return heading

    def _alignment_budget(self, t, st, cmd):
        if self._alignment_cursor != self.cursor:
            self._alignment_cursor, self._alignment_deadline = self.cursor, None
            self._alignment_origin = None
            self._yaw_burst = 0.
            self._turn_arrows.clear()
            self._retry_used = False
        if self._alignment_deadline is None:
            self._alignment_deadline = t + self.cfg.pivot_max_s
            self._alignment_origin = st.position
        moved = math.dist(st.position, self._alignment_origin)
        if t < self._alignment_deadline and moved <= self.PIVOT_DISTANCE_M * self.g.units:
            return True
        raw = self._raw_heading(t, st)
        self.events.append(dict(event='aa_pivot_unconfirmed', at=t, cursor=self.cursor,
            arrow=raw, arrow_captured_at=st.arrow_captured_at, camera=st.camera_yaw,
            distance_m=moved/self.g.units,
            gap=None if raw is None else abs(angle_diff(st.camera_yaw, raw))))
        self.events[-1]['budget'] = 'time' if t >= self._alignment_deadline else 'distance'
        self.events[-1]['retry_used'] = self._retry_used
        if self._retry_used:
            self._fail_alignment(t, st, cmd, '连续转身重试仍未获得一致方向证据')
            return False
        self._retry_used = True
        self._recovery_deadline = t + self.RECOVERY_MAX_S
        self._reconfirm = dict(started=t, origin=tuple(st.position),
                               origin_sigma=st.position_sigma,
                               deadline=t+self.RECONFIRM_MAX_S,
                               released_since=None, quiet_since=None)
        self._recovery_arrows.clear()
        self._turn_arrows.clear()
        self._pivot = None
        self._force_brake = bool(self.cfg.brake_enabled and st.holding)
        self.events.append(dict(event='aa_pivot_reconfirm_start', at=t, cursor=self.cursor,
                                deadline=self._reconfirm['deadline'],
                                hard_deadline=self._recovery_deadline, retry_limit=1))
        cmd.hold, cmd.yaw_pixels = False, 0
        return False

    def _begin_pivot(self, t, st, cmd):
        if not self._alignment_budget(t, st, cmd):
            return
        self._pivot = dict(started=t)
        self._turn_arrows.clear()
        self._pivot_done = False
        self.events.append(dict(event='pivot_start', at=t, cursor=self.cursor,
                                source='continuous_raw_arrow', yaw_burst=self._yaw_burst))
        self._set(PIVOT, t)
        cmd.hold = True

    def _align(self, t, st, fixes, wp, dist, dt, cmd):
        if self._alignment_deadline is not None and not self._alignment_budget(t, st, cmd):
            return
        a, b = self.leg()
        desired = pursuit_course(self.g, st.position, a, b, 0.)
        self._course = desired
        if abs(angle_diff(desired, st.camera_yaw)) > self.cfg.align_tolerance_deg:
            remaining = self.ALIGN_BURST_DEGREES - self._yaw_burst
            if remaining < .1:
                self._begin_pivot(t, st, cmd)
                return
            cmd.yaw_pixels = yaw_pixels(desired, st.camera_yaw, st.pixels_per_degree,
                max_pixels=min(self.cfg.align_max_pixels, max(1, int(remaining*st.pixels_per_degree))),
                deadband_deg=.5)
            cmd.hold = st.holding
            self._aligned_since = None
            return
        if self._aligned_since is None:
            self._aligned_since = t
        cmd.hold = st.holding
        if t - self._aligned_since < self.cfg.align_settle_s:
            return
        raw = self._raw_heading(t, st)
        if raw is None:
            self._alignment_budget(t, st, cmd)
            return
        if abs(angle_diff(desired, raw)) > self.cfg.pivot_exit_gap_deg:
            self._begin_pivot(t, st, cmd)
            return
        self._pivot_done = False
        self._alignment_deadline = self._alignment_origin = None
        self._yaw_burst = 0.
        self._set(CRUISE, t)
        self._progress = (self._held_total, dist)
        cmd.hold = st.holding

    def _pivot_tick(self, t, st, fixes, wp, dist, dt, cmd):
        if not self._alignment_budget(t, st, cmd):
            return
        cmd.hold = True
        raw = self._raw_heading(t, st)
        if raw is None or not st.holding:
            self._turn_arrows.clear()
            return
        stamp = st.arrow_captured_at
        if not self._turn_arrows or stamp > self._turn_arrows[-1][0]:
            self._turn_arrows.append((stamp, raw))
        recent = [(at, h) for at, h in self._turn_arrows if stamp-at <= .5]
        if (st.hold_seconds < .4 or len(recent) < 3 or recent[-1][0]-recent[0][0] < .2
                or max(angle_diff(h, raw) for _, h in recent)
                   - min(angle_diff(h, raw) for _, h in recent) > 8.):
            return
        if abs(angle_diff(st.camera_yaw, raw)) > self.cfg.pivot_exit_gap_deg:
            return  # 连续W给既有箭头+SIFT校正器取证；不凭角色稳定就冒充镜头真值。
        a, b = self.leg()
        desired = pursuit_course(self.g, st.position, a, b, st.speed)
        self.events.append(dict(event='pivot_end', at=t, cursor=self.cursor,
            gap=abs(angle_diff(st.camera_yaw, raw)), desired=desired,
            source='continuous_raw_arrow', arrow_captured_at=stamp))
        self._pivot = None
        self._yaw_burst = 0.
        self._turn_arrows.clear()
        self._alignment_deadline = self._alignment_origin = None
        self._recovery_deadline = self._reconfirm = None
        self._set(CRUISE, t)
        self._progress = (self._held_total, dist)
        # 已由真实箭头确认跟随镜头，直接接原小步制导；不松W再被S拉回。
        self._steer(t, st, cmd, dt, reset=True)
