"""Phase 1 加固小地图定位器（v89 刷闪工坊独立模块，不影响旧版巡航）。

核心机制：
1. 双峰分离度门控（Peak-to-Second-Peak Margin Gating）：拒绝平缓/重复纹理下的弱分离假锁。
2. 0.2s 失锁急停（Dead-Man Stop）：超过阈值无有效视觉锁定立即输出 dead_man_stop=True，禁止盲走坠桥。
3. 2 帧全局重定位共识（2-Frame Global Re-Localization Consensus）：失锁或跳变后需连续 2 帧一致视觉定位（间距 <= reloc_max_spread_m）才解除急停。
4. 防漂移预测限幅（Anti-Drift Clamp）：限制单步预测超前量，避免无校验航段出现数米级超前漂移。
"""
from __future__ import annotations

from collections import deque
from dataclasses import asdict, dataclass, field
import math
import time
from typing import Any

import numpy as np

from .ground_localizer import GroundFix, GroundHybridLocalizer


@dataclass
class HardenedLocalizerConfig:
    min_score: float = 0.42
    high_score_override: float = 0.68
    min_peak_margin: float = 0.065
    high_score_floor_margin: float = 0.035
    dead_man_timeout_s: float = 0.20
    reloc_consensus_frames: int = 2
    reloc_max_spread_m: float = 6.0
    max_step_m_per_s: float = 18.0
    max_predict_drift_m: float = 2.5
    units_per_meter: float = 3.900952

    def to_dict(self) -> dict[str, Any]:
        return asdict(self)

    @classmethod
    def from_dict(cls, data: dict[str, Any] | None) -> 'HardenedLocalizerConfig':
        if not isinstance(data, dict):
            return cls()
        kw: dict[str, Any] = {}
        for f in cls.__dataclass_fields__:
            if f in data and data[f] is not None:
                ftype = cls.__dataclass_fields__[f].type
                try:
                    if ftype == 'int':
                        kw[f] = int(data[f])
                    else:
                        kw[f] = float(data[f])
                except (TypeError, ValueError):
                    pass
        return cls(**kw)


@dataclass(frozen=True)
class HardenedFix:
    state: str  # 'locked' | 'degraded' | 'dead_man_stop' | 'relocalizing'
    dead_man_stop: bool
    position: tuple[float, float] | None
    heading: float | None
    captured_at: float
    backend: str
    peak_score: float = 0.0
    peak_margin: float = 0.0
    inliers: int = 0
    lost_fix_age_s: float = 0.0
    reloc_consensus_count: int = 0
    reloc_required_frames: int = 2
    drift_clamped_m: float = 0.0
    elapsed_ms: float = 0.0
    reason: str = 'ok'

    def to_dict(self) -> dict[str, Any]:
        return {
            'state': self.state,
            'dead_man_stop': self.dead_man_stop,
            'position': [round(self.position[0], 2), round(self.position[1], 2)] if self.position else None,
            'heading': round(self.heading, 1) if self.heading is not None else None,
            'captured_at': round(self.captured_at, 3),
            'backend': self.backend,
            'peak_score': round(self.peak_score, 4),
            'peak_margin': round(self.peak_margin, 4),
            'inliers': self.inliers,
            'lost_fix_age_s': round(self.lost_fix_age_s, 3),
            'reloc_consensus_count': self.reloc_consensus_count,
            'reloc_required_frames': self.reloc_required_frames,
            'drift_clamped_m': round(self.drift_clamped_m, 2),
            'elapsed_ms': round(self.elapsed_ms, 2),
            'reason': self.reason,
        }


class HardenedGroundLocalizer:
    """在 GroundHybridLocalizer 外层叠加严格门控、0.2s 失锁急停与 2 帧全局共识状态机。"""

    def __init__(
        self,
        base_localizer: GroundHybridLocalizer | None = None,
        config: HardenedLocalizerConfig | None = None,
    ) -> None:
        self.base = base_localizer
        self.config = config or HardenedLocalizerConfig()
        if self.base is not None:
            self._sync_base_thresholds()
        self.reset()

    def _sync_base_thresholds(self) -> None:
        if self.base is None:
            return
        # 禁止底层 1.6s 盲走滑行，将失锁判定完全交给外层 0.2s 急停状态机
        self.base.MAX_BLIND_COAST_SECONDS = 0.0
        self.base.FAST_MIN_SCORE = float(self.config.min_score)
        self.base.FAST_HIGH_SCORE = float(self.config.high_score_override)
        self.base.FAST_MIN_MARGIN = float(self.config.min_peak_margin)

    def update_config(self, config: HardenedLocalizerConfig) -> None:
        self.config = config
        self._sync_base_thresholds()

    def reset(self) -> None:
        self._last_locked_pos: tuple[float, float] | None = None
        self._last_locked_at: float = -math.inf
        self._last_heading: float | None = None
        self._dead_man_active: bool = False
        self._reloc_buffer: list[tuple[float, float, float]] = []
        self._events: deque[dict[str, Any]] = deque(maxlen=40)
        self.stats: dict[str, int | float] = {
            'total_frames': 0,
            'locked_frames': 0,
            'margin_rejects': 0,
            'jump_rejects': 0,
            'dead_man_stops': 0,
            'reloc_recoveries': 0,
            'max_lost_age_s': 0.0,
        }
        if self.base is not None:
            self.base.reset()

    def _log_event(self, stamp: float, kind: str, detail: str) -> None:
        self._events.append({
            't': round(stamp, 3),
            'kind': kind,
            'detail': detail,
        })

    def _passes_visual_gate(self, raw: GroundFix) -> tuple[bool, str]:
        if not raw.accepted or raw.position is None:
            return False, raw.reason or 'no_visual_fix'
        if raw.backend == 'dead_reckoning':
            return False, 'dead_reckoning_disallowed'
        if raw.backend in ('sift_fused', 'sift_anchor'):
            if raw.inliers >= 6:
                return True, 'ok'
            return False, 'sift_low_inliers'
        # fast_patch 通道必须通过双峰分离度门控
        score = float(raw.score)
        margin = float(raw.margin)
        if score < self.config.min_score:
            return False, 'low_score'
        if score >= self.config.high_score_override:
            if margin < self.config.high_score_floor_margin:
                return False, 'dual_peak_ambiguous'
            return True, 'ok'
        if margin < self.config.min_peak_margin:
            return False, 'low_peak_margin'
        return True, 'ok'

    def _dist_m(self, a: tuple[float, float], b: tuple[float, float]) -> float:
        upm = max(0.5, float(self.config.units_per_meter))
        return math.hypot(a[0] - b[0], a[1] - b[1]) / upm

    def evaluate_raw_fix(self, raw: GroundFix, stamp: float) -> HardenedFix:
        """核心状态机：既供实时 locate() 调用，也供离线回放与自检直接复用。"""
        self.stats['total_frames'] = int(self.stats['total_frames']) + 1
        if raw.heading is not None and math.isfinite(raw.heading):
            self._last_heading = float(raw.heading) % 360.0
        heading = self._last_heading

        visual_ok, reject_reason = self._passes_visual_gate(raw)
        if not visual_ok and reject_reason in ('low_peak_margin', 'dual_peak_ambiguous', 'low_score'):
            self.stats['margin_rejects'] = int(self.stats['margin_rejects']) + 1

        # 处于失锁急停或初始未锁定时，进入 2 帧全局重定位共识流程
        if self._dead_man_active or self._last_locked_pos is None:
            if visual_ok and raw.position is not None:
                pos = (float(raw.position[0]), float(raw.position[1]))
                if self._reloc_buffer:
                    prev_x, prev_y, _ = self._reloc_buffer[-1]
                    spread_m = self._dist_m(pos, (prev_x, prev_y))
                    if spread_m <= self.config.reloc_max_spread_m:
                        self._reloc_buffer.append((pos[0], pos[1], stamp))
                    else:
                        self._reloc_buffer = [(pos[0], pos[1], stamp)]
                else:
                    self._reloc_buffer = [(pos[0], pos[1], stamp)]

                req = max(1, int(self.config.reloc_consensus_frames))
                if len(self._reloc_buffer) >= req:
                    avg_x = sum(p[0] for p in self._reloc_buffer[-req:]) / req
                    avg_y = sum(p[1] for p in self._reloc_buffer[-req:]) / req
                    was_stopped = self._dead_man_active
                    self._last_locked_pos = (avg_x, avg_y)
                    self._last_locked_at = stamp
                    self._dead_man_active = False
                    self._reloc_buffer.clear()
                    self.stats['locked_frames'] = int(self.stats['locked_frames']) + 1
                    if was_stopped:
                        self.stats['reloc_recoveries'] = int(self.stats['reloc_recoveries']) + 1
                        self._log_event(stamp, 'reloc_recovered', f'2帧共识恢复锁定 ({avg_x:.1f}, {avg_y:.1f})')
                    return HardenedFix(
                        state='locked',
                        dead_man_stop=False,
                        position=self._last_locked_pos,
                        heading=heading,
                        captured_at=stamp,
                        backend=raw.backend,
                        peak_score=raw.score,
                        peak_margin=raw.margin,
                        inliers=raw.inliers,
                        lost_fix_age_s=0.0,
                        reloc_consensus_count=req,
                        reloc_required_frames=req,
                        elapsed_ms=raw.elapsed_ms,
                        reason='reloc_consensus_locked' if was_stopped else 'initial_locked',
                    )
                return HardenedFix(
                    state='relocalizing',
                    dead_man_stop=True,
                    position=None,
                    heading=heading,
                    captured_at=stamp,
                    backend='reloc_probe',
                    peak_score=raw.score,
                    peak_margin=raw.margin,
                    inliers=raw.inliers,
                    lost_fix_age_s=max(0.0, stamp - self._last_locked_at) if math.isfinite(self._last_locked_at) else 0.0,
                    reloc_consensus_count=len(self._reloc_buffer),
                    reloc_required_frames=req,
                    elapsed_ms=raw.elapsed_ms,
                    reason='awaiting_consensus',
                )
            else:
                self._reloc_buffer.clear()
                lost_age = max(0.0, stamp - self._last_locked_at) if math.isfinite(self._last_locked_at) else 0.0
                self.stats['max_lost_age_s'] = max(float(self.stats['max_lost_age_s']), lost_age)
                return HardenedFix(
                    state='dead_man_stop',
                    dead_man_stop=True,
                    position=None,
                    heading=heading,
                    captured_at=stamp,
                    backend='dead_man_brake',
                    peak_score=raw.score,
                    peak_margin=raw.margin,
                    inliers=raw.inliers,
                    lost_fix_age_s=lost_age,
                    reloc_consensus_count=0,
                    reloc_required_frames=max(1, int(self.config.reloc_consensus_frames)),
                    elapsed_ms=raw.elapsed_ms,
                    reason=reject_reason,
                )

        # 正常锁定态：检查跳变门控与防漂移限幅
        if visual_ok and raw.position is not None:
            pos = (float(raw.position[0]), float(raw.position[1]))
            dt = max(0.05, stamp - self._last_locked_at)
            step_m = self._dist_m(pos, self._last_locked_pos)
            max_allowed_m = max(4.0, self.config.max_step_m_per_s * min(dt, 1.5))
            if step_m <= max_allowed_m:
                drift_clamped = 0.0
                # 非 SIFT 锚定帧如单步偏移超过防漂移阈值，则做保守限幅，避免超前拉偏
                if raw.backend == 'fast_patch' and step_m > self.config.max_predict_drift_m and dt < 0.25:
                    ratio = self.config.max_predict_drift_m / max(step_m, 1e-6)
                    clamped_x = self._last_locked_pos[0] + (pos[0] - self._last_locked_pos[0]) * ratio
                    clamped_y = self._last_locked_pos[1] + (pos[1] - self._last_locked_pos[1]) * ratio
                    drift_clamped = step_m - self.config.max_predict_drift_m
                    pos = (clamped_x, clamped_y)
                self._last_locked_pos = pos
                self._last_locked_at = stamp
                self.stats['locked_frames'] = int(self.stats['locked_frames']) + 1
                return HardenedFix(
                    state='locked',
                    dead_man_stop=False,
                    position=pos,
                    heading=heading,
                    captured_at=stamp,
                    backend=raw.backend,
                    peak_score=raw.score,
                    peak_margin=raw.margin,
                    inliers=raw.inliers,
                    lost_fix_age_s=0.0,
                    reloc_consensus_count=int(self.config.reloc_consensus_frames),
                    reloc_required_frames=int(self.config.reloc_consensus_frames),
                    drift_clamped_m=drift_clamped,
                    elapsed_ms=raw.elapsed_ms,
                    reason='ok',
                )
            else:
                self.stats['jump_rejects'] = int(self.stats['jump_rejects']) + 1
                reject_reason = f'jump_rejected_{step_m:.1f}m'
                self._log_event(stamp, 'jump_reject', f'拒绝异常跳变 {step_m:.1f}m > {max_allowed_m:.1f}m')

        # 本帧无有效视觉锁定：检查 0.2s 失锁急停计时器
        lost_age = max(0.0, stamp - self._last_locked_at)
        self.stats['max_lost_age_s'] = max(float(self.stats['max_lost_age_s']), lost_age)
        if lost_age >= self.config.dead_man_timeout_s:
            self._dead_man_active = True
            self._reloc_buffer.clear()
            self.stats['dead_man_stops'] = int(self.stats['dead_man_stops']) + 1
            self._log_event(stamp, 'dead_man_stop', f'失锁 {lost_age:.2f}s >= {self.config.dead_man_timeout_s:.2f}s，触发急停 ({reject_reason})')
            return HardenedFix(
                state='dead_man_stop',
                dead_man_stop=True,
                position=None,
                heading=heading,
                captured_at=stamp,
                backend='dead_man_brake',
                peak_score=raw.score,
                peak_margin=raw.margin,
                inliers=raw.inliers,
                lost_fix_age_s=lost_age,
                reloc_consensus_count=0,
                reloc_required_frames=max(1, int(self.config.reloc_consensus_frames)),
                elapsed_ms=raw.elapsed_ms,
                reason=reject_reason,
            )

        # 未超过 0.2s：降级保持上一次已锁位置（不盲目向前外推！）
        return HardenedFix(
            state='degraded',
            dead_man_stop=False,
            position=self._last_locked_pos,
            heading=heading,
            captured_at=stamp,
            backend='hold_last_locked',
            peak_score=raw.score,
            peak_margin=raw.margin,
            inliers=raw.inliers,
            lost_fix_age_s=lost_age,
            reloc_consensus_count=0,
            reloc_required_frames=max(1, int(self.config.reloc_consensus_frames)),
            elapsed_ms=raw.elapsed_ms,
            reason=reject_reason,
        )

    def locate(
        self,
        frame: np.ndarray,
        stamp: float | None = None,
        prior: tuple[float, float] | None = None,
        *,
        moving: bool = False,
        heading_hint: float | None = None,
    ) -> HardenedFix:
        now = float(stamp if stamp is not None else time.perf_counter())
        if self.base is None:
            return HardenedFix(
                state='dead_man_stop',
                dead_man_stop=True,
                position=None,
                heading=heading_hint,
                captured_at=now,
                backend='uninitialized',
                reason='no_base_localizer',
            )
        # 失锁急停时强制触发 SIFT 广域重定位搜索
        force_sift = self._dead_man_active or (self._last_locked_pos is None)
        eff_prior = prior if prior is not None else self._last_locked_pos
        raw = self.base.locate(
            frame,
            now,
            eff_prior,
            force_sift=force_sift,
            moving=moving,
            heading_hint=heading_hint,
        )
        return self.evaluate_raw_fix(raw, now)

    def snapshot(self) -> dict[str, Any]:
        return {
            'config': self.config.to_dict(),
            'stats': dict(self.stats),
            'dead_man_active': self._dead_man_active,
            'last_locked_pos': [round(self._last_locked_pos[0], 2), round(self._last_locked_pos[1], 2)] if self._last_locked_pos else None,
            'reloc_buffer_len': len(self._reloc_buffer),
            'recent_events': list(self._events)[-12:],
        }
