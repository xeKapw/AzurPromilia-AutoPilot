"""v89 刷闪工坊（Shiny Lab）Phase 1 独立服务控制器。

职责：
1. 管理 Phase 1 加固小地图定位器与防偏航护栏的参数持久化。
2. 提供非破坏性实时监测探针（抓取当前游戏画面并运行加固状态机，不改动旧版巡航流程）。
3. 提供一键离线自检，验证双峰门控、0.2s 失锁急停、2 帧全局共识与防拉怪偏航抑制。
"""
from __future__ import annotations

import json
from pathlib import Path
import threading
import time
from typing import Any

from .ground_localizer import GroundFix, GroundHybridLocalizer
from .hardened_localizer import HardenedFix, HardenedGroundLocalizer, HardenedLocalizerConfig
from .transit_guard import TransitGuard, TransitGuardConfig, TransitGuardDecision
from src.map.experience_graph import ExperienceGraphStore
from src.tasks.track_a_runner import (
    ElectronicFenceZone,
    SpatialActionAnchor,
    TrackAExecutor,
    TrackARoute,
    extract_track_a_from_patrol_route,
)


class ShinyLabService:
    """Phase 1–3 刷闪工坊独立后端服务（单实例托管在 Api 中）。"""

    def __init__(self, root: Path, data_root: Path | None = None) -> None:
        self.root = Path(root)
        self.data_root = Path(data_root) if data_root is not None else self.root
        self._cfg_path = self.data_root / 'special_kibo_outputs' / 'shiny_lab_config.json'
        self._lock = threading.Lock()
        self._loc_cfg = HardenedLocalizerConfig()
        self._guard_cfg = TransitGuardConfig()
        self._load_config()

        self._localizer = HardenedGroundLocalizer(None, self._loc_cfg)
        self._guard = TransitGuard(self._guard_cfg)

        self._probe_thread: threading.Thread | None = None
        self._probe_stop = threading.Event()
        self._probe_running = False
        self._probe_map_id = 'sprout_valley'
        self._probe_error = ''
        self._last_fix: dict[str, Any] | None = None
        self._last_guard: dict[str, Any] | None = None
        self._last_selftest: dict[str, Any] | None = None

    def _load_config(self) -> None:
        if not self._cfg_path.exists():
            return
        try:
            raw = json.loads(self._cfg_path.read_text(encoding='utf-8'))
            if isinstance(raw, dict):
                self._loc_cfg = HardenedLocalizerConfig.from_dict(raw.get('localizer'))
                self._guard_cfg = TransitGuardConfig.from_dict(raw.get('transit_guard'))
        except Exception:
            pass

    def _save_config(self) -> None:
        try:
            self._cfg_path.parent.mkdir(parents=True, exist_ok=True)
            payload = {
                'version': 1,
                'localizer': self._loc_cfg.to_dict(),
                'transit_guard': self._guard_cfg.to_dict(),
            }
            self._cfg_path.write_text(json.dumps(payload, ensure_ascii=False, indent=2), encoding='utf-8')
        except Exception:
            pass

    def update_config(self, body: dict[str, Any]) -> dict[str, Any]:
        with self._lock:
            if isinstance(body.get('localizer'), dict):
                merged = {**self._loc_cfg.to_dict(), **body['localizer']}
                self._loc_cfg = HardenedLocalizerConfig.from_dict(merged)
                self._localizer.update_config(self._loc_cfg)
            if isinstance(body.get('transit_guard'), dict):
                merged = {**self._guard_cfg.to_dict(), **body['transit_guard']}
                self._guard_cfg = TransitGuardConfig.from_dict(merged)
                self._guard.update_config(self._guard_cfg)
            self._save_config()
        return self.get_status()

    def get_status(self) -> dict[str, Any]:
        with self._lock:
            return {
                'ok': True,
                'version': 'v89-phase1',
                'phases': [
                    {'id': 'phase1', 'name': '阶段一：小地图定位加固与防偏航护栏', 'status': 'active'},
                    {'id': 'phase2', 'name': '阶段二：双轨 A 录制回放 + 电子围栏无感战斗', 'status': 'planned'},
                    {'id': 'phase3', 'name': '阶段三：双轨 B 抽象拓扑图 + 空陆混行转场', 'status': 'planned'},
                ],
                'probe': {
                    'running': self._probe_running,
                    'map_id': self._probe_map_id,
                    'error': self._probe_error,
                },
                'localizer': self._localizer.snapshot(),
                'transit_guard': self._guard.snapshot(),
                'last_fix': self._last_fix,
                'last_guard': self._last_guard,
                'last_selftest': self._last_selftest,
            }

    def start_probe(self, map_id: str = 'sprout_valley', *, capture_fn=None) -> dict[str, Any]:
        with self._lock:
            if self._probe_running:
                return self.get_status()
            self._probe_map_id = str(map_id or 'sprout_valley').strip() or 'sprout_valley'
            self._probe_error = ''
            self._probe_stop.clear()
            self._probe_running = True
            self._localizer.reset()
            self._guard.reset()
            self._probe_thread = threading.Thread(
                target=self._run_probe_loop,
                args=(self._probe_map_id, capture_fn),
                daemon=True,
                name='shiny-lab-probe',
            )
            self._probe_thread.start()
        return self.get_status()

    def stop_probe(self) -> dict[str, Any]:
        self._probe_stop.set()
        th = self._probe_thread
        if th is not None and th.is_alive():
            th.join(timeout=1.5)
        with self._lock:
            self._probe_running = False
        return self.get_status()

    def _run_probe_loop(self, map_id: str, capture_fn) -> None:
        try:
            from src.map.map_data import load_map
            map_json = self.data_root / 'assets' / 'map' / f'{map_id}.json'
            if not map_json.exists():
                map_json = self.root / 'assets' / 'map' / f'{map_id}.json'
            world_map = load_map(map_json)
            base_loc = GroundHybridLocalizer.from_world(
                world_map,
                asset_dir=map_json.parent,
            )
            with self._lock:
                self._localizer = HardenedGroundLocalizer(base_loc, self._loc_cfg)
            prior: tuple[float, float] | None = None
            while not self._probe_stop.is_set():
                t0 = time.perf_counter()
                frame = capture_fn() if callable(capture_fn) else None
                if frame is None:
                    with self._lock:
                        self._probe_error = '未检测到可抓取的游戏画面（请先启动游戏或保持窗口可见）'
                    time.sleep(0.35)
                    continue
                with self._lock:
                    self._probe_error = ''
                    fix = self._localizer.locate(frame, t0, prior, moving=True)
                    if fix.position is not None:
                        prior = fix.position
                    gdec = self._guard.step(
                        t0,
                        position=fix.position,
                        heading_deg=fix.heading,
                        target_heading_deg=fix.heading,
                        commanded_turn_deg=0.0,
                        aggro_detected=False,
                        in_combat_zone=False,
                    )
                    self._last_fix = fix.to_dict()
                    self._last_guard = gdec.to_dict()
                elapsed = time.perf_counter() - t0
                time.sleep(max(0.02, 0.08 - elapsed))
        except Exception as exc:
            with self._lock:
                self._probe_error = f'实时探针初始化失败: {exc}'
        finally:
            with self._lock:
                self._probe_running = False

    def run_self_test(self) -> dict[str, Any]:
        """运行 Phase 1 确定性状态机自检，验证 4 项核心护栏是否按预期触发。"""
        loc = HardenedGroundLocalizer(None, self._loc_cfg)
        guard = TransitGuard(self._guard_cfg)
        checks: list[dict[str, Any]] = []

        # 1. 初始 2 帧共识锁定
        f1 = loc.evaluate_raw_fix(GroundFix((-1600.0, 740.0), True, 'sift_anchor', 1.00, heading=0.0, score=0.72, margin=0.14, inliers=18), 1.00)
        f2 = loc.evaluate_raw_fix(GroundFix((-1600.5, 742.0), True, 'sift_anchor', 1.08, heading=0.0, score=0.74, margin=0.15, inliers=20), 1.08)
        checks.append({
            'id': 'initial_consensus',
            'label': '2 帧共识建立初始锁定',
            'passed': (f1.state == 'relocalizing' and f1.dead_man_stop and f2.state == 'locked' and not f2.dead_man_stop),
            'detail': f'帧1={f1.state}(急停={f1.dead_man_stop}) -> 帧2={f2.state}',
        })

        # 2. 双峰分离度不足被拒绝 + 超过 0.2s 触发急停
        f3 = loc.evaluate_raw_fix(GroundFix((-1601.0, 745.0), True, 'fast_patch', 1.16, heading=0.0, score=0.49, margin=0.02), 1.16)
        f4 = loc.evaluate_raw_fix(GroundFix((-1601.5, 748.0), True, 'fast_patch', 1.32, heading=0.0, score=0.47, margin=0.01), 1.32)
        checks.append({
            'id': 'margin_and_dead_man',
            'label': '弱双峰拒锁 + 0.2s 失锁急停',
            'passed': (f3.state == 'degraded' and f4.state == 'dead_man_stop' and f4.dead_man_stop),
            'detail': f'0.08s={f3.state}({f3.reason}) -> 0.24s={f4.state}(急停={f4.dead_man_stop})',
        })

        # 3. 急停后单帧孤立定位不解除，连续 2 帧一致定位才解除
        f5 = loc.evaluate_raw_fix(GroundFix((-1598.0, 744.0), True, 'sift_anchor', 1.42, heading=2.0, score=0.75, margin=0.18, inliers=16), 1.42)
        f6 = loc.evaluate_raw_fix(GroundFix((-1597.5, 745.2), True, 'sift_anchor', 1.50, heading=2.0, score=0.76, margin=0.19, inliers=19), 1.50)
        checks.append({
            'id': 'reloc_recovery',
            'label': '失锁后 2 帧全局共识恢复',
            'passed': (f5.state == 'relocalizing' and f5.dead_man_stop and f6.state == 'locked' and not f6.dead_man_stop),
            'detail': f'恢复帧1={f5.state}(共识1/2) -> 恢复帧2={f6.state}(解除急停)',
        })

        # 4. 赶路防拉怪偏航抑制
        g1 = guard.step(2.00, position=(-1600.0, 740.0), heading_deg=5.0, target_heading_deg=5.0, commanded_turn_deg=0.0)
        g2 = guard.step(2.15, position=(-1600.2, 741.0), heading_deg=68.0, target_heading_deg=5.0, commanded_turn_deg=0.0)
        checks.append({
            'id': 'transit_anti_aggro',
            'label': '非指令偏航识别 + 抑制误重规划',
            'passed': (not g1.triggered and g2.triggered and g2.cause == 'heading_spike' and g2.suppress_replan),
            'detail': f'突偏 {g2.deflection_deg:.1f}° -> 动作={g2.action}, 抑制重规划={g2.suppress_replan}',
        })

        report = {
            'ok': all(c['passed'] for c in checks),
            'passed': sum(1 for c in checks if c['passed']),
            'total': len(checks),
            'ran_at': round(time.time(), 3),
            'checks': checks,
        }
        with self._lock:
            self._last_selftest = report
        return report

    # ── Phase 2：双轨 A 录制路线管理 + 电子围栏 + 个人经验图回流 ────────────────

    def _track_a_store_path(self, map_id: str) -> Path:
        return self.data_root / 'special_kibo_outputs' / 'track_a_routes' / f'{map_id}.json'

    def _load_saved_track_a(self, map_id: str) -> dict[str, TrackARoute]:
        p = self._track_a_store_path(map_id)
        if not p.exists():
            return {}
        try:
            raw = json.loads(p.read_text(encoding='utf-8'))
            return {
                str(item['route_id']): TrackARoute.from_dict(item)
                for item in (raw.get('routes') or [])
                if isinstance(item, dict) and item.get('route_id')
            }
        except Exception:
            return {}

    def _save_track_a_map(self, map_id: str, routes: dict[str, TrackARoute]) -> None:
        p = self._track_a_store_path(map_id)
        p.parent.mkdir(parents=True, exist_ok=True)
        payload = {
            'schema': 1,
            'map_id': map_id,
            'updated_at': round(time.time(), 3),
            'routes': [r.to_dict() for r in routes.values()],
        }
        p.write_text(json.dumps(payload, ensure_ascii=False, indent=2), encoding='utf-8')

    def _load_patrol_routes_for_map(self, map_id: str) -> list[dict[str, Any]]:
        candidates = [
            self.data_root / 'special_kibo_outputs' / 'patrol_routes.json',
            self.root / 'special_kibo_outputs' / 'patrol_routes_baseline.json',
        ]
        for p in candidates:
            if not p.exists():
                continue
            try:
                raw = json.loads(p.read_text(encoding='utf-8'))
                maps = raw.get('maps') if isinstance(raw, dict) else None
                if isinstance(maps, dict) and isinstance(maps.get(map_id), dict):
                    routes_obj = maps[map_id].get('routes')
                    if isinstance(routes_obj, dict):
                        return [v for v in routes_obj.values() if isinstance(v, dict)]
                    if isinstance(routes_obj, list):
                        return [v for v in routes_obj if isinstance(v, dict)]
            except Exception:
                continue
        return []

    def list_track_a_routes(self, map_id: str) -> dict[str, Any]:
        mid = str(map_id or 'sprout_valley').strip() or 'sprout_valley'
        source_routes = self._load_patrol_routes_for_map(mid)
        saved = self._load_saved_track_a(mid)
        sources_summary = []
        for r in source_routes:
            if not isinstance(r, dict) or not r.get('id'):
                continue
            rid = str(r['id'])
            wps = r.get('waypoints') or []
            intervals = ((r.get('input_track') or {}).get('intervals') or []) if isinstance(r.get('input_track'), dict) else []
            sources_summary.append({
                'id': rid,
                'name': str(r.get('name') or rid),
                'waypoint_count': len(wps),
                'has_input_track': bool(intervals),
                'converted': f'tracka:{rid}' in saved,
            })
        exp = ExperienceGraphStore(self.data_root, mid)
        return {
            'ok': True,
            'map_id': mid,
            'source_routes': sources_summary,
            'track_a_routes': [r.to_dict() for r in saved.values()],
            'experience_graph': exp.summary(),
        }

    def convert_source_route(self, *, map_id: str, source_route_id: str) -> dict[str, Any]:
        mid = str(map_id or 'sprout_valley').strip() or 'sprout_valley'
        sources = self._load_patrol_routes_for_map(mid)
        match = next((r for r in sources if isinstance(r, dict) and str(r.get('id')) == source_route_id), None)
        if match is None:
            return {'ok': False, 'error': f'未找到源路线: {source_route_id}'}
        tr = extract_track_a_from_patrol_route(match, map_id=mid)
        saved = self._load_saved_track_a(mid)
        saved[tr.route_id] = tr
        self._save_track_a_map(mid, saved)
        exp = ExperienceGraphStore(self.data_root, mid)
        ingested = exp.ingest_polyline(
            [(p[0], p[1]) for p in tr.waypoints],
            jump_points=[(a.x, a.y) for a in tr.anchors if a.kind == 'jump'],
            mount_points=[(a.x, a.y) for a in tr.anchors if a.kind == 'mount_toggle'],
            success=True,
        )
        return {
            'ok': True,
            'route': tr.to_dict(),
            'ingested_edges': ingested,
            'experience_graph': exp.summary(),
        }

    def save_track_a_fences(self, *, map_id: str, route_id: str, fences: list[dict[str, Any]]) -> dict[str, Any]:
        mid = str(map_id or 'sprout_valley').strip() or 'sprout_valley'
        saved = self._load_saved_track_a(mid)
        tr = saved.get(route_id)
        if tr is None:
            return {'ok': False, 'error': f'未找到双轨 A 路线: {route_id}'}
        tr.fences = [ElectronicFenceZone.from_dict(f) for f in fences if isinstance(f, dict)]
        tr.updated_at = round(time.time(), 3)
        saved[route_id] = tr
        self._save_track_a_map(mid, saved)
        return {'ok': True, 'route': tr.to_dict()}

    def simulate_track_a(self, *, map_id: str, route_id: str) -> dict[str, Any]:
        """端到端干跑验证：Phase 1 定位加固 + 防偏航护栏 + 空间跳跃/坐骑锚点 + 电子围栏无感进出 + 经验图回写。"""
        mid = str(map_id or 'sprout_valley').strip() or 'sprout_valley'
        saved = self._load_saved_track_a(mid)
        tr = saved.get(route_id)
        if tr is None or len(tr.waypoints) < 2:
            return {'ok': False, 'error': '请选择至少包含 2 个航点的双轨 A 路线'}
        exp = ExperienceGraphStore(self.data_root, mid)
        exe = TrackAExecutor(
            tr,
            localizer=HardenedGroundLocalizer(None, self._loc_cfg),
            transit_guard=TransitGuard(self._guard_cfg),
            exp_graph=exp,
        )
        t = 10.0
        # 先 2 帧共识建立初始锁定
        p0 = (tr.waypoints[0][0], tr.waypoints[0][1])
        exe.step(t, GroundFix(p0, True, 'sift_anchor', t, heading=0.0, score=0.78, margin=0.16, inliers=18))
        t += 0.08
        exe.step(t, GroundFix(p0, True, 'sift_anchor', t, heading=0.0, score=0.79, margin=0.17, inliers=19))

        modes_seen: list[str] = []
        anchors_triggered: list[str] = []
        fences_entered = 0
        fences_exited = 0
        prev_pt = tr.waypoints[0]
        for wp in tr.waypoints:
            dist_m = ((wp[0] - prev_pt[0]) ** 2 + (wp[1] - prev_pt[1]) ** 2) ** 0.5 / max(0.5, tr.units_per_meter)
            steps = max(1, int(dist_m / 6.0) + 1)
            for s in range(1, steps + 1):
                frac = s / steps
                cx = prev_pt[0] + (wp[0] - prev_pt[0]) * frac
                cy = prev_pt[1] + (wp[1] - prev_pt[1]) * frac
                t += 0.12
                res = exe.step(t, GroundFix((cx, cy), True, 'sift_anchor', t, heading=15.0, score=0.75, margin=0.15, inliers=16))
                modes_seen.append(res['mode'])
                for a in (res.get('actions') or []):
                    if str(a).startswith('trigger_'):
                        anchors_triggered.append(str(a))
                if res['mode'] == 'fence_combat':
                    fences_entered += 1
                    t += 0.15
                    res_exit = exe.step(
                        t,
                        GroundFix((cx + 4.0, cy + 4.0), True, 'sift_anchor', t, heading=15.0, score=0.75, margin=0.15, inliers=16),
                        fence_cleared=True,
                    )
                    modes_seen.append(res_exit['mode'])
                    fences_exited += 1
            prev_pt = wp

        ingested = exe.commit_experience(success=True)
        return {
            'ok': True,
            'route_id': tr.route_id,
            'waypoints_walked': len(tr.waypoints),
            'fences_entered': fences_entered,
            'fences_exited': fences_exited,
            'anchors_triggered': anchors_triggered,
            'ingested_edges': ingested,
            'events': exe.events[-15:],
            'experience_graph': exp.summary(),
        }

    def get_experience_graph(self, map_id: str) -> dict[str, Any]:
        mid = str(map_id or 'sprout_valley').strip() or 'sprout_valley'
        return {'ok': True, **ExperienceGraphStore(self.data_root, mid).summary()}

    # ── Phase 3：双轨 B 抽象多层有向拓扑图 + 动态卡死边拉黑 + 空陆混行转场 ────

    def _topo(self, map_id: str, *, hybrid_flight_threshold_m: float = 65.0):
        from src.map.topology_graph import AbstractTopologyGraph
        mid = str(map_id or 'sprout_valley').strip() or 'sprout_valley'
        return AbstractTopologyGraph(
            self.data_root,
            self.root,
            mid,
            hybrid_flight_threshold_m=hybrid_flight_threshold_m,
        )

    def track_b_overview(self, map_id: str) -> dict[str, Any]:
        return self._topo(map_id).overview()

    def track_b_plan(
        self,
        *,
        map_id: str,
        target_node_ids: list[str] | None = None,
        hybrid_flight_threshold_m: float = 65.0,
    ) -> dict[str, Any]:
        return self._topo(map_id, hybrid_flight_threshold_m=hybrid_flight_threshold_m).plan_hybrid_route(
            target_node_ids=target_node_ids,
        )

    def track_b_blacklist(self, *, map_id: str, edge_id: str = '', clear: bool = False) -> dict[str, Any]:
        topo = self._topo(map_id)
        if clear:
            return topo.clear_blacklist()
        return topo.blacklist_edge(edge_id)
