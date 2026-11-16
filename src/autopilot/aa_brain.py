"""AA有界连续转身：小步转镜头，持W内确认方向，不用S反复打断跟随。"""
from __future__ import annotations

from collections import deque
import math

from .brain import ALIGN, CRUISE, FAILED, PIVOT, Brain
from .geometry import angle_diff
from .guidance import pursuit_course, yaw_pixels


class AABrain(Brain):
    ARROW_MAX_AGE = .6
    ALIGN_BURST_DEGREES = 90.
    PIVOT_DISTANCE_M = 25.

    def __init__(self, *args, **kwargs):
        super().__init__(*args, **kwargs)
        self._alignment_deadline = None
        self._alignment_cursor = self.cursor
        self._alignment_origin = None
        self._yaw_burst = 0.
        self._turn_arrows = deque(maxlen=16)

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
        self._pivot = None
        self._pivot_done = False
        self._force_brake = bool(self.cfg.brake_enabled and st.holding)
        self.fail_reason = '连续转身未在时间/位移预算内获得一致方向证据'
        self._set(FAILED, t)
        cmd.hold = False
        cmd.request, cmd.reason = 'fail', self.fail_reason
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
        self._set(CRUISE, t)
        self._progress = (self._held_total, dist)
        # 已由真实箭头确认跟随镜头，直接接原小步制导；不松W再被S拉回。
        self._steer(t, st, cmd, dt, reset=True)
