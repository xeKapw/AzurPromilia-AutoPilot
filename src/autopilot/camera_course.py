"""用持续W内的独立箭头与定位航迹校正镜头偏置，不推测鼠标灵敏度。"""
import math
from collections import deque

from .geometry import angle_diff, bearing, wrap360


def aa_stationary_evidence(now, since, arrows, fixes, units, *, diagnostics=None):
    """AA停键重试准入；各门单独诊断，静止箭头绝不用于offset校正。"""
    recent = [r for r in arrows if since <= r[0] <= now and now-r[0] <= .6]
    unique = {f['captured_at']: f for f in fixes if f['source'] == 'sift'
              and since <= f['captured_at'] <= now and now-f['captured_at'] <= .6}
    votes = [unique[t] for t in sorted(unique)][-3:]
    arrow_finite = bool(recent) and all(math.isfinite(v) for row in recent for v in row)
    fix_finite = bool(votes) and all(math.isfinite(v) for f in votes for v in (*f['position'], f['sigma']))
    headings = ([recent[-1][1]+angle_diff(row[1], recent[-1][1]) for row in recent]
                if arrow_finite else [])
    arrow_spread = max(headings)-min(headings) if headings else None
    spread = (max(math.dist(a['position'], b['position']) for a in votes for b in votes)
              if fix_finite else None)
    arrow_span = recent[-1][0]-recent[0][0] if recent else 0.
    fix_span = votes[-1]['captured_at']-votes[0]['captured_at'] if votes else 0.
    gates = dict(arrow_count=len(recent) >= 3, arrow_span=arrow_span >= .2,
        arrow_fresh=bool(recent) and now-recent[-1][0] <= .3,
        arrow_finite=arrow_finite,
        arrow_sigma=arrow_finite and all(0 < r[2] <= CameraCourseObserver.MAX_ARROW_SIGMA for r in recent),
        arrow_spread=arrow_spread is not None and arrow_spread <= CameraCourseObserver.MAX_ARROW_SPREAD,
        fix_count=len(votes) >= 3, fix_span=fix_span >= .35,
        fix_fresh=bool(votes) and now-votes[-1]['captured_at'] <= .3,
        fix_finite=fix_finite,
        fix_sigma=fix_finite and all(0 < f['sigma'] <= 3.*units for f in votes),
        fix_spread=spread is not None and spread <= 2.*units)
    if diagnostics is not None:
        diagnostics.update(gates=gates, failed_gates=[k for k, ok in gates.items() if not ok],
            arrow_count=len(recent), arrow_span_s=arrow_span, arrow_spread_deg=arrow_spread,
            arrow_sigma_max_deg=max(r[2] for r in recent) if arrow_finite else None,
            arrow_age_s=now-recent[-1][0] if recent else None,
            fix_count=len(votes), fix_span_s=fix_span,
            position_spread_m=None if spread is None else spread/units,
            fix_sigma_max_m=max(f['sigma'] for f in votes)/units if fix_finite else None,
            fix_age_s=now-votes[-1]['captured_at'] if votes else None)
    if not all(gates.values()):
        return None
    return dict(arrow_from=recent[0][0], arrow_to=recent[-1][0], arrow_count=len(recent),
                arrow_spread_deg=arrow_spread,
                fix_from=votes[0]['captured_at'], fix_to=votes[-1]['captured_at'],
                fix_count=len(votes), position_spread_m=spread/units,
                purpose='retry_admission_only_not_camera_truth')


class CameraCourseObserver:
    WINDOW = 1.6
    HOLD_SETTLE = .8
    MOUSE_QUIET = .25
    MAX_MOUSE_DEG = 3.
    MAX_ARROW_SIGMA = 4.
    MAX_ARROW_SPREAD = 8.
    COURSE_AGREEMENT = 10.
    COOLDOWN = 4.

    def __init__(self, units, speed):
        self.units, self.speed = units, speed
        self.arrows = deque(maxlen=48)
        self.fixes = deque(maxlen=16)
        self.mouse = deque(maxlen=64)
        self.hold_at = None
        self.cutoff = -math.inf
        self.last_sync = -math.inf
        self.last_mouse = -math.inf
        self.last_stamp = None

    def reset(self, t, *, holding=False):
        self.arrows.clear()
        self.fixes.clear()
        self.mouse.clear()
        self.cutoff = float(t)
        self.hold_at = float(t) if holding else None
        self.last_stamp = None

    def on_mouse(self, pixels, ppd, t):
        if not pixels:
            return
        self.last_mouse = float(t)
        self.mouse.append((float(t), abs(float(pixels))/max(float(ppd), .1)))

    def arrow(self, t, heading, sigma):
        if self.hold_at is None or t < self.cutoff:
            return
        if self.arrows and t <= self.arrows[-1][0]:
            return
        if not 0 < sigma <= self.MAX_ARROW_SIGMA:
            self.arrows.clear()
            return
        self.arrows.append((float(t), float(heading), float(sigma)))

    def fix(self, t, position, sigma):
        if self.hold_at is None or t < self.cutoff:
            return
        if self.fixes and t <= self.fixes[-1][0]:
            return
        self.fixes.append((float(t), tuple(float(v) for v in position), float(sigma)))

    def candidate(self, now, camera):
        if (self.hold_at is None or now-self.hold_at < self.WINDOW+self.HOLD_SETTLE
                or now-self.last_sync < self.COOLDOWN or now-self.last_mouse < self.MOUSE_QUIET):
            return None
        cutoff = max(now-self.WINDOW, self.hold_at+self.HOLD_SETTLE, self.cutoff)
        arrows = [r for r in self.arrows if cutoff <= r[0] <= now]
        fixes = [r for r in self.fixes if cutoff <= r[0] <= now]
        if len(arrows) < 8 or len(fixes) < 4:
            return None
        if (arrows[-1][0]-arrows[0][0] < 1.2 or fixes[-1][0]-fixes[0][0] < 1.
                or now-arrows[-1][0] > .3 or now-fixes[-1][0] > .5
                or self.last_mouse > min(arrows[-1][0], fixes[-1][0])):
            return None
        if (max(b[0]-a[0] for a,b in zip(arrows,arrows[1:])) > .3
                or max(b[0]-a[0] for a,b in zip(fixes,fixes[1:])) > .55):
            return None
        motion = sum(deg for t,deg in self.mouse if cutoff <= t <= now)
        if motion > self.MAX_MOUSE_DEG:
            return None
        reference = arrows[-1][1]
        unwrapped = [reference+angle_diff(r[1],reference) for r in arrows]
        spread = max(unwrapped)-min(unwrapped)
        if spread > self.MAX_ARROW_SPREAD:
            return None
        heading = wrap360(sum(unwrapped)/len(unwrapped))
        innovation = angle_diff(heading,camera)
        if abs(innovation) < max(8., 2.*max(r[2] for r in arrows)):
            return None
        first,last = fixes[0],fixes[-1]
        dx,dy = last[1][0]-first[1][0], last[1][1]-first[1][1]
        distance = math.hypot(dx,dy)
        sigma = max(r[2] for r in fixes)
        duration = last[0]-first[0]
        if (sigma > 3.*self.units or distance < max(6.*self.units, 4.*sigma)
                or not .4*self.speed <= distance/duration <= 1.6*self.speed):
            return None
        course = bearing(dx,dy)
        if abs(angle_diff(course,heading)) > self.COURSE_AGREEMENT:
            return None
        ux,uy = dx/distance,dy/distance
        for (ta,pa,sa),(tb,pb,sb) in zip(fixes,fixes[1:]):
            sx,sy = pb[0]-pa[0],pb[1]-pa[1]
            if math.hypot(sx,sy) > 1.6*self.speed*(tb-ta)+2.*math.hypot(sa,sb):
                return None
            if sx*ux+sy*uy < -math.hypot(sa,sb):
                return None
        residual = max(abs(-(p[0]-first[1][0])*uy+(p[1]-first[1][1])*ux) for _,p,_ in fixes)
        if residual > max(1.*self.units, 2.*sigma):
            return None
        stamp = (arrows[-1][0],fixes[-1][0])
        if stamp == self.last_stamp:
            return None
        return dict(heading=heading, innovation=innovation, course=course,
                    arrow_from=arrows[0][0], arrow_to=arrows[-1][0], arrow_count=len(arrows),
                    arrow_spread_deg=spread, fix_from=first[0], fix_to=last[0], fix_count=len(fixes),
                    displacement_m=distance/self.units, residual_m=residual/self.units,
                    mouse_degrees=motion, sigma_deg=max(3.,max(r[2] for r in arrows)))

    def applied(self, now, evidence):
        self.last_sync = now
        self.last_stamp = (evidence['arrow_to'], evidence['fix_to'])
        self.arrows.clear()
        self.fixes.clear()
        self.cutoff = now
