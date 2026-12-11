"""Phase 1 赶路防拉怪与防偏航护栏（v89 刷闪工坊独立模块）。

在非战斗赶路阶段，识别野生奇波主动攻击导致的非预期急转、侧向推挤或仇恨介入：
- 区分正常主动转向（commanded_turn_deg）与被动受击偏航（heading spike / lateral shove）。
- 触发护栏后短暂抑制错误重规划（防止原地打转或回头迎战非目标小怪），输出脱战策略（冲刺穿过 / 上坐骑脱离 / 暂停等待）。
"""
from __future__ import annotations

from collections import deque
from dataclasses import asdict, dataclass
import math
from typing import Any


def _angle_diff_deg(a: float, b: float) -> float:
    d = (a - b + 180.0) % 360.0 - 180.0
    return d


@dataclass
class TransitGuardConfig:
    enabled: bool = True
    deflection_deg_threshold: float = 38.0
    deflection_window_s: float = 0.35
    lateral_shove_m: float = 2.2
    escape_mode: str = 'sprint_through'  # 'sprint_through' | 'mount_escape' | 'pause'
    escape_duration_s: float = 1.4
    suppress_replan_s: float = 1.8
    units_per_meter: float = 3.900952

    def to_dict(self) -> dict[str, Any]:
        return asdict(self)

    @classmethod
    def from_dict(cls, data: dict[str, Any] | None) -> 'TransitGuardConfig':
        if not isinstance(data, dict):
            return cls()
        kw: dict[str, Any] = {}
        for f in cls.__dataclass_fields__:
            if f in data and data[f] is not None:
                ftype = cls.__dataclass_fields__[f].type
                try:
                    if ftype == 'bool':
                        kw[f] = bool(data[f])
                    elif ftype == 'str':
                        kw[f] = str(data[f])
                    else:
                        kw[f] = float(data[f])
                except (TypeError, ValueError):
                    pass
        if kw.get('escape_mode') not in (None, 'sprint_through', 'mount_escape', 'pause'):
            kw['escape_mode'] = 'sprint_through'
        return cls(**kw)


@dataclass(frozen=True)
class TransitGuardDecision:
    triggered: bool
    cause: str  # 'none' | 'heading_spike' | 'lateral_shove' | 'aggro_bar'
    action: str  # 'continue' | 'sprint_through' | 'mount_escape' | 'pause'
    suppress_replan: bool
    escape_remaining_s: float = 0.0
    deflection_deg: float = 0.0
    lateral_offset_m: float = 0.0

    def to_dict(self) -> dict[str, Any]:
        return {
            'triggered': self.triggered,
            'cause': self.cause,
            'action': self.action,
            'suppress_replan': self.suppress_replan,
            'escape_remaining_s': round(self.escape_remaining_s, 2),
            'deflection_deg': round(self.deflection_deg, 1),
            'lateral_offset_m': round(self.lateral_offset_m, 2),
        }


class TransitGuard:
    """赶路防偏航 / 防非目标仇恨干扰状态机。"""

    def __init__(self, config: TransitGuardConfig | None = None) -> None:
        self.config = config or TransitGuardConfig()
        self.reset()

    def update_config(self, config: TransitGuardConfig) -> None:
        self.config = config

    def reset(self) -> None:
        self._heading_hist: deque[tuple[float, float]] = deque(maxlen=16)
        self._pos_hist: deque[tuple[float, float, float]] = deque(maxlen=16)
        self._escape_until: float = -math.inf
        self._suppress_replan_until: float = -math.inf
        self._last_cause: str = 'none'
        self._events: deque[dict[str, Any]] = deque(maxlen=40)
        self.stats: dict[str, int] = {
            'total_steps': 0,
            'deflection_triggers': 0,
            'shove_triggers': 0,
            'aggro_triggers': 0,
            'suppressed_replans': 0,
        }

    def _log(self, stamp: float, cause: str, detail: str) -> None:
        self._events.append({'t': round(stamp, 3), 'cause': cause, 'detail': detail})

    def step(
        self,
        stamp: float,
        *,
        position: tuple[float, float] | None,
        heading_deg: float | None,
        target_heading_deg: float | None = None,
        commanded_turn_deg: float = 0.0,
        aggro_detected: bool = False,
        in_combat_zone: bool = False,
    ) -> TransitGuardDecision:
        self.stats['total_steps'] += 1
        if not self.config.enabled or in_combat_zone:
            return TransitGuardDecision(
                triggered=False, cause='none', action='continue', suppress_replan=False,
            )

        deflection_deg = 0.0
        lateral_offset_m = 0.0
        cause = 'none'

        # 1. 检测短窗内非指令性朝向突变（典型表现：被野生奇波撞击/拉扯镜头转向）
        if heading_deg is not None and math.isfinite(heading_deg):
            h = float(heading_deg) % 360.0
            win = max(0.10, float(self.config.deflection_window_s))
            ref_h = None
            for t_prev, h_prev in self._heading_hist:
                if stamp - t_prev <= win:
                    ref_h = h_prev
                    break
            self._heading_hist.append((stamp, h))
            if ref_h is not None:
                delta_h = abs(_angle_diff_deg(h, ref_h))
                unexplained = max(0.0, delta_h - abs(float(commanded_turn_deg)))
                deflection_deg = unexplained
                if unexplained >= self.config.deflection_deg_threshold:
                    cause = 'heading_spike'

        # 2. 检测垂直于目标航向的突然侧向推挤
        if position is not None and target_heading_deg is not None and math.isfinite(target_heading_deg):
            px, py = float(position[0]), float(position[1])
            ref_p = None
            for t_prev, ox, oy in self._pos_hist:
                if stamp - t_prev <= 0.45:
                    ref_p = (ox, oy)
                    break
            self._pos_hist.append((stamp, px, py))
            if ref_p is not None:
                dx = px - ref_p[0]
                dy = py - ref_p[1]
                rad = math.radians(float(target_heading_deg))
                # 0=N(0,+1), 90=E(+1,0) -> 航向单位向量 (sin, cos), 右法向 (cos, -sin)
                lat_units = abs(dx * math.cos(rad) - dy * math.sin(rad))
                lateral_offset_m = lat_units / max(0.5, float(self.config.units_per_meter))
                if cause == 'none' and lateral_offset_m >= self.config.lateral_shove_m:
                    cause = 'lateral_shove'

        # 3. 外部视觉仇恨信号（非战斗区出现敌方血条/警觉）
        if cause == 'none' and aggro_detected:
            cause = 'aggro_bar'

        if cause != 'none':
            self._last_cause = cause
            self._escape_until = max(self._escape_until, stamp + float(self.config.escape_duration_s))
            self._suppress_replan_until = max(self._suppress_replan_until, stamp + float(self.config.suppress_replan_s))
            if cause == 'heading_spike':
                self.stats['deflection_triggers'] += 1
                self._log(stamp, cause, f'非指令朝向突变 {deflection_deg:.1f}° -> {self.config.escape_mode}')
            elif cause == 'lateral_shove':
                self.stats['shove_triggers'] += 1
                self._log(stamp, cause, f'侧向推挤 {lateral_offset_m:.2f}m -> {self.config.escape_mode}')
            else:
                self.stats['aggro_triggers'] += 1
                self._log(stamp, cause, f'赶路区触发非目标仇恨 -> {self.config.escape_mode}')

        escape_rem = max(0.0, self._escape_until - stamp)
        suppress_replan = stamp < self._suppress_replan_until
        if suppress_replan:
            self.stats['suppressed_replans'] += 1
        active = escape_rem > 0.0
        return TransitGuardDecision(
            triggered=active,
            cause=self._last_cause if active else 'none',
            action=self.config.escape_mode if active else 'continue',
            suppress_replan=suppress_replan,
            escape_remaining_s=escape_rem,
            deflection_deg=deflection_deg,
            lateral_offset_m=lateral_offset_m,
        )

    def snapshot(self) -> dict[str, Any]:
        return {
            'config': self.config.to_dict(),
            'stats': dict(self.stats),
            'recent_events': list(self._events)[-12:],
        }
