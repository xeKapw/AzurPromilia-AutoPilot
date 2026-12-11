"""v89 阶段二（双轨 A）：录制路线空间动作回放 + 无感电子围栏战斗 + 经验图回流引擎。

核心设计（区别于简单定时回放）：
1. 空间动作锚点（SpatialActionAnchor）：把录制轨迹中的跳跃（Space）/ 坐骑切换（Mount）按世界坐标锚定到路径上，
   跑图到达对应空间半径内时精准触发，避免纯时间回放因卡顿/掉帧错位。
2. 无感电子围栏（ElectronicFenceZone）：路线经过围栏区且冷却就绪时无缝切入围栏战斗；清完后直接从当前位置
   沿折线最近前向投影点续跑，不强制退回圆心。
3. 底层内置 Phase 1 加固小地图定位（0.2s 失锁急停 + 2 帧全局共识）与赶路防拉怪防偏航护栏。
4. 每段跑通/受阻自动回写个人经验图（ExperienceGraphStore），直接反哺阶段三双轨 B 拓扑寻路。
"""
from __future__ import annotations

from dataclasses import asdict, dataclass, field
import json
import math
from pathlib import Path
import time
from typing import Any

from src.autopilot.ground_localizer import GroundFix
from src.autopilot.hardened_localizer import HardenedGroundLocalizer, HardenedLocalizerConfig
from src.autopilot.transit_guard import TransitGuard, TransitGuardConfig
from src.map.experience_graph import ExperienceGraphStore


@dataclass
class SpatialActionAnchor:
    anchor_id: str
    kind: str  # 'jump' | 'mount_toggle'
    x: float
    y: float
    trigger_radius_m: float = 2.8
    hold_s: float = 0.08
    source: str = 'recorded'

    def to_dict(self) -> dict[str, Any]:
        return asdict(self)

    @classmethod
    def from_dict(cls, d: dict[str, Any]) -> 'SpatialActionAnchor':
        return cls(
            anchor_id=str(d.get('anchor_id') or ''),
            kind=str(d.get('kind') or 'jump'),
            x=float(d['x']),
            y=float(d['y']),
            trigger_radius_m=float(d.get('trigger_radius_m', 2.8)),
            hold_s=float(d.get('hold_s', 0.08)),
            source=str(d.get('source') or 'recorded'),
        )


@dataclass
class ElectronicFenceZone:
    zone_id: str
    name: str
    x: float
    y: float
    radius_m: float = 22.0
    cooldown_s: float = 120.0
    target_species: str = ''
    combat_preset: str = 'single_basic'
    enabled: bool = True

    def to_dict(self) -> dict[str, Any]:
        return asdict(self)

    @classmethod
    def from_dict(cls, d: dict[str, Any]) -> 'ElectronicFenceZone':
        return cls(
            zone_id=str(d.get('zone_id') or ''),
            name=str(d.get('name') or '刷闪围栏'),
            x=float(d['x']),
            y=float(d['y']),
            radius_m=float(d.get('radius_m', 22.0)),
            cooldown_s=float(d.get('cooldown_s', 120.0)),
            target_species=str(d.get('target_species') or ''),
            combat_preset=str(d.get('combat_preset') or 'single_basic'),
            enabled=bool(d.get('enabled', True)),
        )


@dataclass
class TrackARoute:
    route_id: str
    name: str
    map_id: str
    waypoints: list[list[float]]
    anchors: list[SpatialActionAnchor] = field(default_factory=list)
    fences: list[ElectronicFenceZone] = field(default_factory=list)
    units_per_meter: float = 3.900952
    source_route_id: str = ''
    updated_at: float = 0.0

    def to_dict(self) -> dict[str, Any]:
        return {
            'route_id': self.route_id,
            'name': self.name,
            'map_id': self.map_id,
            'waypoints': self.waypoints,
            'anchors': [a.to_dict() for a in self.anchors],
            'fences': [f.to_dict() for f in self.fences],
            'units_per_meter': self.units_per_meter,
            'source_route_id': self.source_route_id,
            'updated_at': self.updated_at,
        }

    @classmethod
    def from_dict(cls, d: dict[str, Any]) -> 'TrackARoute':
        return cls(
            route_id=str(d.get('route_id') or ''),
            name=str(d.get('name') or ''),
            map_id=str(d.get('map_id') or 'sprout_valley'),
            waypoints=[[float(p[0]), float(p[1])] for p in (d.get('waypoints') or [])],
            anchors=[SpatialActionAnchor.from_dict(a) for a in (d.get('anchors') or [])],
            fences=[ElectronicFenceZone.from_dict(f) for f in (d.get('fences') or [])],
            units_per_meter=float(d.get('units_per_meter', 3.900952)),
            source_route_id=str(d.get('source_route_id') or ''),
            updated_at=float(d.get('updated_at', 0.0)),
        )


def extract_track_a_from_patrol_route(
    route_dict: dict[str, Any],
    *,
    map_id: str,
    units_per_meter: float = 3.900952,
) -> TrackARoute:
    """从现有 patrol_routes 路线自动抽取 Track A 折线、跳跃/坐骑空间锚点与电子围栏。"""
    rid = str(route_dict.get('id') or f'track-a-{int(time.time())}')
    name = str(route_dict.get('name') or rid)
    raw_wps = route_dict.get('waypoints') or []
    wps: list[list[float]] = []
    fences: list[ElectronicFenceZone] = []
    anchors: list[SpatialActionAnchor] = []

    for idx, wp in enumerate(raw_wps):
        if not isinstance(wp, dict):
            continue
        if wp.get('x') is None or wp.get('y') is None:
            continue
        x, y = float(wp['x']), float(wp['y'])
        wps.append([round(x, 2), round(y, 2)])
        # 若原路线站点带 farm/combat 标记，自动生成电子围栏
        actions = wp.get('actions') or []
        kind = str(wp.get('kind') or '')
        has_farm = kind == 'farm' or any(
            isinstance(a, dict) and str(a.get('type') or a.get('kind') or '') in ('farm', 'combat', 'farm_zone')
            for a in actions
        )
        if has_farm:
            fences.append(ElectronicFenceZone(
                zone_id=f'fence-{idx + 1}',
                name=str(wp.get('name') or f'刷闪围栏 #{len(fences) + 1}'),
                x=round(x, 2),
                y=round(y, 2),
                radius_m=float(wp.get('radius_m') or 22.0),
                cooldown_s=float(wp.get('cooldown_s') or 120.0),
                target_species=str(wp.get('species') or wp.get('target_species') or ''),
                combat_preset=str(wp.get('combat_preset') or 'single_basic'),
            ))

    # 从录制 input_track 中按时间比例映射跳跃 / 坐骑按键到空间坐标锚点
    input_track = route_dict.get('input_track')
    intervals = (input_track.get('intervals') or []) if isinstance(input_track, dict) else []
    if intervals and len(wps) >= 2:
        t_starts = [float(iv.get('start', 0.0)) for iv in intervals if isinstance(iv, dict)]
        t_min = min(t_starts) if t_starts else 0.0
        t_max = max(t_starts) if t_starts else 1.0
        span = max(0.1, t_max - t_min)
        for j, iv in enumerate(intervals):
            if not isinstance(iv, dict):
                continue
            key = str(iv.get('key') or '').lower()
            phase = str(iv.get('phase') or 'ground').lower()
            if key == 'space' and phase == 'ground':
                kind = 'jump'
            elif key in ('v', 't', 'mount'):
                kind = 'mount_toggle'
            else:
                continue
            frac = max(0.0, min(1.0, (float(iv.get('start', t_min)) - t_min) / span))
            ax, ay = _sample_polyline(wps, frac)
            hold = max(0.05, min(0.35, float(iv.get('end', iv.get('start', 0.0))) - float(iv.get('start', 0.0))))
            anchors.append(SpatialActionAnchor(
                anchor_id=f'{kind}-{j + 1}',
                kind=kind,
                x=round(ax, 2),
                y=round(ay, 2),
                hold_s=round(hold, 3),
                source='input_track',
            ))

    # 若没有任何电子围栏且有航点，默认在末站放一个可编辑围栏方便即开即用
    if not fences and wps:
        lx, ly = wps[-1]
        fences.append(ElectronicFenceZone(
            zone_id='fence-1',
            name='默认刷闪围栏 #1',
            x=lx,
            y=ly,
            radius_m=22.0,
        ))

    return TrackARoute(
        route_id=f'tracka:{rid}',
        name=name,
        map_id=map_id,
        waypoints=wps,
        anchors=anchors,
        fences=fences,
        units_per_meter=units_per_meter,
        source_route_id=rid,
        updated_at=round(time.time(), 3),
    )


def _sample_polyline(wps: list[list[float]], frac: float) -> tuple[float, float]:
    if len(wps) == 1:
        return wps[0][0], wps[0][1]
    segs = [math.hypot(wps[i + 1][0] - wps[i][0], wps[i + 1][1] - wps[i][1]) for i in range(len(wps) - 1)]
    total = sum(segs)
    if total <= 1e-6:
        return wps[0][0], wps[0][1]
    target = frac * total
    acc = 0.0
    for i, d in enumerate(segs):
        if acc + d >= target or i == len(segs) - 1:
            r = (target - acc) / max(d, 1e-6)
            r = max(0.0, min(1.0, r))
            return (
                wps[i][0] + (wps[i + 1][0] - wps[i][0]) * r,
                wps[i][1] + (wps[i + 1][1] - wps[i][1]) * r,
            )
        acc += d
    return wps[-1][0], wps[-1][1]


class TrackAExecutor:
    """双轨 A 步进执行器：融合空间动作锚点、无感电子围栏、Phase 1 护栏与个人经验图回流。"""

    def __init__(
        self,
        route: TrackARoute,
        *,
        localizer: HardenedGroundLocalizer | None = None,
        transit_guard: TransitGuard | None = None,
        exp_graph: ExperienceGraphStore | None = None,
    ) -> None:
        self.route = route
        self.localizer = localizer or HardenedGroundLocalizer(None, HardenedLocalizerConfig(units_per_meter=route.units_per_meter))
        self.transit_guard = transit_guard or TransitGuard(TransitGuardConfig(units_per_meter=route.units_per_meter))
        self.exp_graph = exp_graph
        self.cursor: int = 0
        self.fired_anchors: set[str] = set()
        self.fence_cd_until: dict[str, float] = {}
        self.active_fence_id: str | None = None
        self.events: list[dict[str, Any]] = []

    def _dist_m(self, a: tuple[float, float], b: tuple[float, float]) -> float:
        return math.hypot(a[0] - b[0], a[1] - b[1]) / max(0.5, self.route.units_per_meter)

    def _advance_forward_cursor(self, pos: tuple[float, float]) -> None:
        """无感续跑：围栏清完后直接投影到前方最近航点，绝不回头绕圆心。"""
        while self.cursor < len(self.route.waypoints) - 1:
            cur = (self.route.waypoints[self.cursor][0], self.route.waypoints[self.cursor][1])
            nxt = (self.route.waypoints[self.cursor + 1][0], self.route.waypoints[self.cursor + 1][1])
            if self._dist_m(pos, cur) <= 4.5 or self._dist_m(pos, nxt) < self._dist_m(pos, cur):
                self.cursor += 1
            else:
                break

    def step(
        self,
        stamp: float,
        raw_fix: GroundFix,
        *,
        commanded_turn_deg: float = 0.0,
        aggro_detected: bool = False,
        fence_cleared: bool = False,
    ) -> dict[str, Any]:
        hfix = self.localizer.evaluate_raw_fix(raw_fix, stamp)
        if hfix.dead_man_stop or hfix.position is None:
            return {
                'mode': 'dead_man_stop',
                'dead_man_stop': True,
                'actions': ['release_all_keys'],
                'cursor': self.cursor,
                'fix': hfix.to_dict(),
            }

        pos = hfix.position
        self._advance_forward_cursor(pos)

        # 1. 检查无感电子围栏进出
        if self.active_fence_id is not None:
            fz = next((z for z in self.route.fences if z.zone_id == self.active_fence_id), None)
            if fz is None or fence_cleared:
                if fz is not None:
                    self.fence_cd_until[fz.zone_id] = stamp + fz.cooldown_s
                    self.events.append({'t': round(stamp, 2), 'kind': 'fence_exit', 'zone': fz.name})
                self.active_fence_id = None
                self._advance_forward_cursor(pos)
            else:
                dist = self._dist_m(pos, (fz.x, fz.y))
                out_of_bounds = dist > fz.radius_m
                return {
                    'mode': 'fence_combat',
                    'dead_man_stop': False,
                    'zone_id': fz.zone_id,
                    'zone_name': fz.name,
                    'out_of_fence': out_of_bounds,
                    'actions': ['pull_back_to_fence'] if out_of_bounds else ['combat_rotation', 'shiny_probe'],
                    'cursor': self.cursor,
                    'fix': hfix.to_dict(),
                }

        for fz in self.route.fences:
            if not fz.enabled:
                continue
            if stamp < self.fence_cd_until.get(fz.zone_id, -math.inf):
                continue
            if self._dist_m(pos, (fz.x, fz.y)) <= fz.radius_m:
                self.active_fence_id = fz.zone_id
                self.events.append({'t': round(stamp, 2), 'kind': 'fence_enter', 'zone': fz.name})
                return {
                    'mode': 'fence_combat',
                    'dead_man_stop': False,
                    'zone_id': fz.zone_id,
                    'zone_name': fz.name,
                    'out_of_fence': False,
                    'actions': ['dismount_if_needed', 'combat_rotation', 'shiny_probe'],
                    'cursor': self.cursor,
                    'fix': hfix.to_dict(),
                }

        # 2. 赶路防拉怪/防偏航护栏
        wp = self.route.waypoints[min(self.cursor, len(self.route.waypoints) - 1)]
        target_heading = (math.degrees(math.atan2(wp[0] - pos[0], wp[1] - pos[1])) + 360.0) % 360.0
        gdec = self.transit_guard.step(
            stamp,
            position=pos,
            heading_deg=hfix.heading,
            target_heading_deg=target_heading,
            commanded_turn_deg=commanded_turn_deg,
            aggro_detected=aggro_detected,
            in_combat_zone=False,
        )

        # 3. 空间动作锚点（跳跃 / 坐骑）
        actions: list[str] = ['follow_polyline']
        if gdec.triggered:
            actions.append(gdec.action)
        for anc in self.route.anchors:
            if anc.anchor_id in self.fired_anchors:
                continue
            if self._dist_m(pos, (anc.x, anc.y)) <= anc.trigger_radius_m:
                self.fired_anchors.add(anc.anchor_id)
                actions.append(f'trigger_{anc.kind}')
                self.events.append({'t': round(stamp, 2), 'kind': f'anchor_{anc.kind}', 'id': anc.anchor_id})

        return {
            'mode': 'transit',
            'dead_man_stop': False,
            'target_wp': wp,
            'target_heading': round(target_heading, 1),
            'actions': actions,
            'guard': gdec.to_dict(),
            'cursor': self.cursor,
            'fix': hfix.to_dict(),
        }

    def commit_experience(self, *, success: bool = True) -> int:
        if self.exp_graph is None or len(self.route.waypoints) < 2:
            return 0
        pts = [(p[0], p[1]) for p in self.route.waypoints]
        jumps = [(a.x, a.y) for a in self.route.anchors if a.kind == 'jump']
        mounts = [(a.x, a.y) for a in self.route.anchors if a.kind == 'mount_toggle']
        return self.exp_graph.ingest_polyline(pts, jump_points=jumps, mount_points=mounts, success=success)
