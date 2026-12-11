"""精确到达（must_reach / 偷蛋落点校准）共用的固定镜头 WASD 微调与原地转向模块。

设计要点：
1. 精定位优先使用方案 D（3 层金字塔 4 通道 Lab+梯度 高斯-牛顿直接法 + Huber 鲁棒加权），
   自动压低蛋图标/视野锥等前景遮挡残差，并在大跳跃/冷启动时回退兜底定位器再精修。
2. 空中与地面精校准统一采用固定镜头闭环自适应阻尼 WASD 微脉冲（上限 18m / 12 步），
   绝不在近距回退到「转镜头 + W」避免过冲翻车。
3. 到点确认基于连续多帧静止中位数 + 离散度，不依赖 3~4m 误差的大地图重锚。
4. 落地后若未直接触发交互界面，采用极短 WASD 点按原地转向四向，触发采集同款交互提示。
"""
from __future__ import annotations

from collections.abc import Mapping, Sequence
from dataclasses import asdict, dataclass, is_dataclass
import math
import statistics
import time


GROUND_TURN_KEYS = ('W', 'D', 'S', 'A')
FAST_SPEED_THRESHOLD_M_S = 6.5


@dataclass(frozen=True)
class MicroStepPlan:
    key: str
    duration: float
    max_wall_seconds: float
    distance_m: float
    projection_m: float
    expected_m: float = 0.0
    axis_xy: tuple[float, float] = (0.0, 0.0)


@dataclass(frozen=True)
class MedianFix:
    position: tuple[float, float]
    spread_m: float
    sigma_m: float
    frames: int
    backend: str = ""


class AdaptiveModeLocalizer:
    """按物理运动速度与精度需求自动切换的统一复合定位器（不绑定线路/任务标签）：

    - 慢速 / 静止 / 精确校准态（``precision=True`` 或实测速度 ``<= 8.0 m/s``）：
      以方案 D（4 通道 Lab+梯度 + Huber 鲁棒直接法）为主力，抗图标/特效遮挡且无单帧 SIFT 跳偏；
      偶发大跳跃/冷启动时回退快层（方案 F / SIFT）抓粗位，再立刻用方案 D 精修一遍。
    - 高速运动态（空中巡航或陆行坐骑高速奔跑，``fast_motion=True`` 或实测速度 ``> 8.0 m/s``）：
      以方案 F（频域 FFT 相位相关 + 亚像素精修 + SIFT/E 兜底）为主力，无局部极小值。
    """

    backend = "adaptive_df"

    def __init__(
        self,
        corridor,
        fast_localizer=None,
        *,
        units_per_meter: float = 3.900952,
        icon_mask_enabled: bool = False,
        default_precision: bool = False,
        fast_speed_threshold_m_s: float = FAST_SPEED_THRESHOLD_M_S,
        direct_localizer=None,
    ):
        self.corridor = corridor
        self.fallback = fast_localizer
        self.units = max(0.5, float(units_per_meter or 3.900952))
        self.default_precision = bool(default_precision)
        self.fast_speed_threshold_m_s = float(fast_speed_threshold_m_s)
        if direct_localizer is not None:
            self._direct = direct_localizer
        else:
            from src.autopilot.experimental_localizers import DirectGaussNewtonLocalizer
            self._direct = DirectGaussNewtonLocalizer(corridor, icon_mask_enabled=icon_mask_enabled)
        self._speed_m_s: float = 0.0
        self._last_pos: tuple[float, float] | None = None
        self._last_t: float = 0.0
        self._pending_jump: tuple[float, float, float] | None = None
        self.last_mode: str = "precision" if default_precision else "auto"

    def reset_tracking(self) -> None:
        self._speed_m_s = 0.0
        self._last_pos = None
        self._last_t = 0.0
        self._pending_jump = None

    def set_motion_hint(self, heading_deg: float | None = None, **kw):
        if hasattr(self._direct, "set_motion_hint"):
            self._direct.set_motion_hint(heading_deg=heading_deg, **kw)
        if self.fallback is not None and hasattr(self.fallback, "set_motion_hint"):
            self.fallback.set_motion_hint(heading_deg=heading_deg, **kw)

    def should_use_direct(
        self,
        *,
        precision: bool | None = None,
        fast_motion: bool = False,
        speed_m_s: float | None = None,
    ) -> bool:
        if precision is True:
            return True
        if fast_motion:
            return False
        if precision is None and self.default_precision:
            return True
        eff_speed = float(speed_m_s) if (speed_m_s is not None and math.isfinite(speed_m_s)) else self._speed_m_s
        return eff_speed <= self.fast_speed_threshold_m_s

    def accept_jump(
        self,
        px: float,
        py: float,
        prior,
        captured_at: float,
        *,
        speed_m_s: float | None = None,
    ) -> bool:
        """速度感知跳变共识门控：常规位移零延迟放行，超限跳变须 2 帧一致（<=5m / <=3.5s）才采信。"""
        if prior is None or self._last_t <= 0.0:
            self._pending_jump = None
            return True
        dist_m = math.hypot(px - float(prior[0]), py - float(prior[1])) / self.units
        dt_fix = max(0.08, float(captured_at) - self._last_t)
        eff_speed = float(speed_m_s) if (speed_m_s is not None and math.isfinite(speed_m_s)) else self._speed_m_s
        normal_lim = min(36.0, max(7.0, dt_fix * max(11.0, eff_speed * 1.6)))
        if dist_m <= normal_lim:
            self._pending_jump = None
            return True
        if self._pending_jump is not None:
            jx, jy, jt = self._pending_jump
            if (float(captured_at) - jt) <= 3.5 and (math.hypot(px - jx, py - jy) / self.units) <= 5.0:
                self._pending_jump = None
                return True
        self._pending_jump = (px, py, float(captured_at))
        return False

    def _record_fix(self, position: tuple[float, float], captured_at: float) -> None:
        if self._last_pos is not None and self._last_t > 0.0:
            dt = float(captured_at) - self._last_t
            if 0.04 <= dt <= 1.2:
                inst_speed = (math.hypot(position[0] - self._last_pos[0], position[1] - self._last_pos[1])
                              / self.units / dt)
                if 0.0 <= inst_speed <= 30.0:
                    self._speed_m_s = 0.7 * self._speed_m_s + 0.3 * inst_speed
        self._last_pos = (float(position[0]), float(position[1]))
        self._last_t = float(captured_at)

    def locate(
        self,
        frame,
        captured_at: float,
        *,
        prior=None,
        search_radius=None,
        precision: bool | None = None,
        fast_motion: bool = False,
        speed_m_s: float | None = None,
    ):
        use_direct = self.should_use_direct(
            precision=precision, fast_motion=fast_motion, speed_m_s=speed_m_s,
        )
        self.last_mode = "precision_direct_d" if use_direct else "fast_phase_f"
        if use_direct and prior is not None:
            fix = self._direct.locate(frame, captured_at, prior=prior, search_radius=search_radius)
            if fix is not None and fix.accepted and fix.position is not None:
                self._record_fix(tuple(fix.position), captured_at)
                return fix
        if self.fallback is None:
            fix = self._direct.locate(frame, captured_at, prior=prior, search_radius=search_radius)
            if fix is not None and fix.accepted and fix.position is not None:
                self._record_fix(tuple(fix.position), captured_at)
            return fix
        fb = self.fallback.locate(frame, captured_at, prior=prior, search_radius=search_radius)
        if fb is not None and fb.accepted and fb.position is not None:
            if use_direct:
                refined = self._direct.locate(
                    frame, captured_at, prior=fb.position, search_radius=search_radius,
                )
                if refined is not None and refined.accepted and refined.position is not None:
                    self._record_fix(tuple(refined.position), captured_at)
                    return refined
            self._record_fix(tuple(fb.position), captured_at)
        return fb


class PrecisionLocalizer(AdaptiveModeLocalizer):
    """精调模式预设（默认 ``precision=True``）：方案 D 主力 + 兜底定位器重抓再精修。"""

    backend = "direct_d_precision"

    def __init__(self, corridor, fallback_localizer=None, *, icon_mask_enabled: bool = False, **kw):
        super().__init__(
            corridor,
            fast_localizer=fallback_localizer,
            icon_mask_enabled=icon_mask_enabled,
            default_precision=True,
            **kw,
        )


def median_fix(
    samples: Sequence[tuple[tuple[float, float], float, str]],
    units: float,
) -> MedianFix | None:
    """对连续多帧静止定位取分量中位数，返回稳态坐标与帧间离散度（米）。"""
    if not samples or units <= 0:
        return None
    xs = [float(pos[0]) for pos, _, _ in samples]
    ys = [float(pos[1]) for pos, _, _ in samples]
    sigmas = [float(sig) for _, sig, _ in samples]
    mx = float(statistics.median(xs))
    my = float(statistics.median(ys))
    spread_u = max(math.hypot(x - mx, y - my) for x, y in zip(xs, ys))
    med_sigma_u = float(statistics.median(sigmas))
    return MedianFix(
        position=(mx, my),
        spread_m=spread_u / units,
        sigma_m=med_sigma_u / units,
        frames=len(samples),
        backend=str(samples[-1][2] or ""),
    )


def adapt_micro_step_gain(
    prev_gain: float,
    expected_m: float,
    actual_dx: float,
    actual_dy: float,
    axis_xy: tuple[float, float],
    units: float,
) -> float:
    """根据单步实际位移与预期轴向位移的偏差，闭环自适应调整下一步微调增益。"""
    gain = max(0.35, min(2.2, float(prev_gain or 1.0)))
    if expected_m <= 0.05 or units <= 0:
        return gain
    actual_m = math.hypot(actual_dx, actual_dy) / units
    if actual_m <= 0.05:
        return min(2.2, gain * 1.25)
    ax, ay = float(axis_xy[0]), float(axis_xy[1])
    norm = math.hypot(ax, ay)
    cos_align = ((actual_dx * ax + actual_dy * ay) / (math.hypot(actual_dx, actual_dy) * norm)
                 if norm > 1e-6 else 1.0)
    if cos_align < 0.2 or actual_m > expected_m * 1.35:
        return max(0.35, gain * 0.55)
    if cos_align > 0.7 and actual_m < expected_m * 0.5:
        return min(2.2, gain * 1.3)
    return gain


def plan_wasd_micro_step(
    position: tuple[float, float],
    target: tuple[float, float],
    *,
    axes: Mapping[str, object],
    speed: float,
    units: float,
    ground: bool = False,
    pos_error: float = 0.0,
    stop_radius_m: float = 0.45,
    max_distance_m: float = 18.0,
    gain: float = 1.0,
    safe_leg=None,
    clearance=None,
) -> MicroStepPlan | None:
    """根据小地图圆心当前位置与目标坐标，计算单次阻尼 WASD 微调脉冲。"""
    if not axes or speed <= 0 or units <= 0:
        return None
    dx = float(target[0]) - float(position[0])
    dy = float(target[1]) - float(position[1])
    dist_u = math.hypot(dx, dy)
    dist_m = dist_u / units
    if dist_m <= stop_radius_m or dist_m > max_distance_m:
        return None
    best_proj = -math.inf
    best_key = None
    best_axis = (0.0, 0.0)
    for key, axis in axes.items():
        ax = float(getattr(axis, 'x', axis[0] if isinstance(axis, (tuple, list)) else 0.0))
        ay = float(getattr(axis, 'y', axis[1] if isinstance(axis, (tuple, list)) else 0.0))
        proj = dx * ax + dy * ay
        if proj > best_proj:
            best_proj = proj
            best_key = str(key)
            best_axis = (ax, ay)
    if best_key is None or best_proj <= 0.12 * units:
        return None
    eff_gain = max(0.35, min(2.2, float(gain or 1.0)))
    # Progressive distance-graded pulse schedule: longer press when farther away,
    # progressively shorter & tighter as distance shrinks to prevent overshoot.
    if ground:
        if dist_m > 2.2:
            damping, max_dur, max_step_m = 1.50, 0.14, 0.85
        elif dist_m > 1.0:
            damping, max_dur, max_step_m = 1.60, 0.09, 0.42
        else:
            damping, max_dur, max_step_m = 1.70, 0.06, 0.25
    else:
        if dist_m > 6.0:
            damping, max_dur, max_step_m = 1.35, 0.42, 3.8
        elif dist_m > 2.5:
            damping, max_dur, max_step_m = 1.45, 0.20, 1.6
        elif dist_m > 1.2:
            damping, max_dur, max_step_m = 1.55, 0.11, 0.75
        else:
            damping, max_dur, max_step_m = 1.70, 0.065, 0.32
    raw_dur = (best_proj / (damping * speed)) * eff_gain
    duration = max(0.032, min(max_dur, raw_dur, max_step_m * units / speed))
    wall = min(1.05, max(0.35, duration + 0.24))
    if safe_leg is not None and not safe_leg(position, target):
        return None
    if clearance is not None:
        clr = clearance(position)
        if clr <= 1.5 * speed * wall + max(0.0, float(pos_error)):
            return None
    expected_m = min(best_proj / units, (duration * speed) / units)
    return MicroStepPlan(
        key=best_key,
        duration=float(duration),
        max_wall_seconds=float(wall),
        distance_m=float(dist_m),
        projection_m=float(best_proj / units),
        expected_m=float(expected_m),
        axis_xy=best_axis,
    )


_KEY_HEADING_OFFSET_DEG = {
    'W': 0.0, 'WD': 45.0, 'D': 90.0, 'SD': 135.0,
    'S': 180.0, 'SA': -135.0, 'A': -90.0, 'WA': -45.0,
}
EIGHT_DIR_KEYS = ('W', 'WD', 'D', 'SD', 'S', 'SA', 'A', 'WA')


def _wrap_angle_diff_deg(a: float, b: float) -> float:
    return ((float(a) - float(b) + 180.0) % 360.0) - 180.0


def infer_camera_heading_from_step(
    key: str,
    dx: float,
    dy: float,
    *,
    units: float,
    prev_heading: float | None = None,
    min_displacement_m: float = 0.20,
    max_delta_deg: float = 60.0,
) -> float | None:
    """根据短 WASD 脉冲后的实测位移向量反推真实镜头朝向（世界角度制）。

    - 位移 < min_displacement_m 时说明角色主要在播转身过渡动画，返回 None 不覆盖朝向；
    - 落地自动修偏最大约 45°，若反推结果相对原朝向偏差 > max_delta_deg（多为碰墙滑移）则拒收。
    """
    k = str(key or '').upper()
    if k not in _KEY_HEADING_OFFSET_DEG or units <= 0:
        return None
    disp_m = math.hypot(float(dx), float(dy)) / float(units)
    if disp_m < float(min_displacement_m):
        return None
    move_deg = math.degrees(math.atan2(float(dy), float(dx))) % 360.0
    inferred = (move_deg + _KEY_HEADING_OFFSET_DEG[k]) % 360.0
    if prev_heading is not None and math.isfinite(float(prev_heading)):
        if abs(_wrap_angle_diff_deg(inferred, float(prev_heading))) > float(max_delta_deg):
            return None
    return float(inferred)


def pick_facing_key(
    position: tuple[float, float],
    target: tuple[float, float],
    axes: Mapping[str, object],
    *,
    arrow_heading: float | None = None,
    attempt: int = 0,
) -> str | None:
    """在已知镜头 WASD 轴向与无遮挡小地图箭头朝向下，挑出最适合转向面向蛋的大写按键（W/A/S/D）。"""
    if not axes:
        return None
    dx = float(target[0]) - float(position[0])
    dy = float(target[1]) - float(position[1])
    if math.hypot(dx, dy) < 1e-6:
        return None
    scored = []
    for key, axis in axes.items():
        k = str(key).upper()
        if k not in EIGHT_DIR_KEYS:
            continue
        ax = float(getattr(axis, 'x', axis[0] if isinstance(axis, (tuple, list)) else 0.0))
        ay = float(getattr(axis, 'y', axis[1] if isinstance(axis, (tuple, list)) else 0.0))
        scored.append((dx * ax + dy * ay, k))
    if not scored:
        return None
    scored.sort(key=lambda item: item[0], reverse=True)
    best_key = scored[0][1]
    target_deg = math.degrees(math.atan2(dy, dx)) % 360.0
    already_facing = (
        arrow_heading is not None
        and math.isfinite(float(arrow_heading))
        and abs(_wrap_angle_diff_deg(float(arrow_heading), target_deg)) <= 28.0
    )
    if already_facing:
        # 箭头已基本正对蛋却未出交互：围绕正对键交替微调左右相邻键，应对碰撞箱/站位微偏
        ring = EIGHT_DIR_KEYS if len(scored) >= 8 else GROUND_TURN_KEYS
        idx = ring.index(best_key)
        offset = 1 if (int(attempt) % 2 == 0) else -1
        return ring[(idx + offset) % len(ring)]
    if int(attempt) >= 4:
        return GROUND_TURN_KEYS[int(attempt) % len(GROUND_TURN_KEYS)]
    return best_key


def execute_wasd_micro_step(flight, plan: MicroStepPlan, *, screen_guard=None, jump: bool = False) -> dict:
    """通过 FlightController 执行单次受控四向或八向（WD/WA/SD/SA）WASD 微脉冲并返回标准回执字典。"""
    before = time.monotonic()
    key = str(plan.key).upper()
    eff_max_wall = plan.max_wall_seconds
    if jump and hasattr(flight, 'hop_pulse'):
        eff_max_wall = min(1.5, max(0.75, plan.max_wall_seconds, max(0.24, plan.duration) + 0.38))
        receipt = flight.hop_pulse(
            key,
            plan.duration,
            max_wall_seconds=eff_max_wall,
            screen_guard=screen_guard,
        )
    elif key in ('WA', 'WD', 'SA', 'SD') and hasattr(flight, 'diagonal_pulse'):
        receipt = flight.diagonal_pulse(
            key,
            plan.duration,
            max_wall_seconds=plan.max_wall_seconds,
            screen_guard=screen_guard,
        )
    else:
        receipt = flight.cardinal_pulse(
            key,
            plan.duration,
            max_wall_seconds=plan.max_wall_seconds,
            cruise_test=(plan.max_wall_seconds > 0.5 or plan.duration > 0.48),
            screen_guard=screen_guard,
        )
    raw = asdict(receipt) if is_dataclass(receipt) else receipt
    if not isinstance(raw, Mapping) or raw.get('interruption_reason'):
        reason = raw.get('interruption_reason') if isinstance(raw, Mapping) else 'receipt_none'
        raise RuntimeError(f'精接近脉冲回执未知或被中断 ({reason})') #'精接近脉冲回执未知或被中断')
    out = dict(raw)
    out.setdefault('key', key)
    out.setdefault('reason', 'completed')
    held = float(out.get('held_seconds', 0.0) or 0.0)
    if held > eff_max_wall:
        raise RuntimeError(f'精接近脉冲超过时限 ({held:.3f}s > {plan.max_wall_seconds:.3f}s)')
    out.setdefault('started_at', before)
    return out


def execute_ground_turn_tap(
    flight,
    attempt: int,
    *,
    key: str | None = None,
    screen_guard=None,
    duration: float = 0.06,
    max_wall_seconds: float = 0.45,
    jump: bool = False,
) -> dict:
    """落地后原地极短点按 WASD（支持四向与八向双键 WD/WA/SD/SA），修正角色朝向以触发采集交互界面。"""
    eff_key = str(key).upper() if key else GROUND_TURN_KEYS[int(attempt) % len(GROUND_TURN_KEYS)]
    if eff_key not in EIGHT_DIR_KEYS:
        eff_key = GROUND_TURN_KEYS[int(attempt) % len(GROUND_TURN_KEYS)]
    plan = MicroStepPlan(
        key=eff_key,
        duration=float(duration),
        max_wall_seconds=float(max_wall_seconds),
        distance_m=0.0,
        projection_m=0.0,
    )
    return execute_wasd_micro_step(flight, plan, screen_guard=screen_guard, jump=jump)
