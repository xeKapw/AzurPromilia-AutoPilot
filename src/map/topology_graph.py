"""v89 阶段三（双轨 B）：抽象多层有向拓扑图 + 动态卡死边拉黑 + APAP 空陆混行长距转场规划器。

核心安全与原创设计：
1. 轻量化本地拓扑构图：仅基于本地个人经验图（Track A 沉淀）、高程梯度采样（elevation）与地标/刷怪点
   动态构建轻量有向拓扑图（节点 + 有向边 + 通行代价 + 动作标签）。
2. 多层有向边：
   - ground：平缓地面可通行边（经验图高可靠边享 0.65× 代价奖励）
   - jump_up：小落差上跳边（0.5m ~ 1.8m，附加 jump 动作提示）
   - drop_down：单向高台下跳边（1.5m ~ 8.0m，仅向下单向连通，绝不逆向爬崖）
   - flight_transfer：APAP 独有空陆混行长距飞行转场边（跨距 > hybrid_flight_threshold_m 或地形被阻/大爬升时自动起飞跨区）
3. 动态卡死边拉黑：运行时任何卡死边即时加入黑名单（代价 ×8.0 或临时禁行），下次规划立即绕行。
"""
from __future__ import annotations

from dataclasses import asdict, dataclass, field
import heapq
import json
import math
from pathlib import Path
import time
from typing import Any

from src.map.experience_graph import ExperienceGraphStore


@dataclass
class TopoNode:
    node_id: str
    x: float
    y: float
    z: float = 0.0
    kind: str = 'waypoint'  # 'teleport' | 'spawn' | 'exp' | 'waypoint'
    label: str = ''
    species: str = ''

    def to_dict(self) -> dict[str, Any]:
        return asdict(self)


@dataclass
class TopoEdge:
    edge_id: str
    src_id: str
    dst_id: str
    layer: str  # 'ground' | 'jump_up' | 'drop_down' | 'flight_transfer'
    distance_m: float
    base_cost: float
    dz_m: float = 0.0
    from_experience: bool = False
    reliability: float = 0.65
    blacklisted: bool = False
    jump_points: list[list[float]] = field(default_factory=list)

    @property
    def effective_cost(self) -> float:
        c = self.base_cost
        if self.from_experience:
            # 高可靠经验边给显著折扣，低可靠边惩罚
            c *= max(0.55, 1.35 - self.reliability)
        if self.blacklisted:
            c *= 12.0
        return c

    def to_dict(self) -> dict[str, Any]:
        d = asdict(self)
        d['effective_cost'] = round(self.effective_cost, 2)
        return d


class ElevationSampler:
    """轻量读取 APAP 自有高程网格（无则返回 0.0，零外部依赖）。"""

    def __init__(self, data_root: Path, root: Path, map_id: str) -> None:
        self.grid: list[list[float]] | None = None
        self.bounds = (-4096.0, 4096.0, -4096.0, 4096.0)
        self.rows = 0
        self.cols = 0
        for base in (data_root, root):
            p = base / 'assets' / 'map' / 'elevation' / f'{map_id}.json'
            if p.exists():
                try:
                    raw = json.loads(p.read_text(encoding='utf-8'))
                    vals = raw.get('grid') or raw.get('heights')
                    if isinstance(vals, list) and vals and isinstance(vals[0], list):
                        self.grid = vals
                        self.rows = len(vals)
                        self.cols = len(vals[0])
                        b = raw.get('bounds') or {}
                        self.bounds = (
                            float(b.get('min_x', -4096.0)),
                            float(b.get('max_x', 4096.0)),
                            float(b.get('min_y', -4096.0)),
                            float(b.get('max_y', 4096.0)),
                        )
                        break
                except Exception:
                    pass

    def sample_z(self, x: float, y: float) -> float:
        if not self.grid or self.rows < 2 or self.cols < 2:
            return 0.0
        x0, x1, y0, y1 = self.bounds
        fx = (x - x0) / max(x1 - x0, 1e-6)
        fy = (y1 - y) / max(y1 - y0, 1e-6)
        c = max(0, min(self.cols - 1, int(round(fx * (self.cols - 1)))))
        r = max(0, min(self.rows - 1, int(round(fy * (self.rows - 1)))))
        val = self.grid[r][c]
        return float(val) if isinstance(val, (int, float)) and math.isfinite(val) else 0.0


class AbstractTopologyGraph:
    """抽象多层有向拓扑图 + 动态卡死边黑名单 + 空陆混行 A* 规划器。"""

    def __init__(
        self,
        data_root: Path,
        root: Path,
        map_id: str,
        *,
        units_per_meter: float = 3.900952,
        hybrid_flight_threshold_m: float = 65.0,
    ) -> None:
        self.data_root = Path(data_root)
        self.root = Path(root)
        self.map_id = str(map_id or 'sprout_valley').strip() or 'sprout_valley'
        self.units_per_meter = max(0.5, float(units_per_meter))
        self.hybrid_flight_threshold_m = max(25.0, float(hybrid_flight_threshold_m))
        self.exp_store = ExperienceGraphStore(self.data_root, self.map_id, units_per_meter=self.units_per_meter)
        self.elev = ElevationSampler(self.data_root, self.root, self.map_id)
        self._bl_path = self.data_root / 'special_kibo_outputs' / 'experience_graph' / f'{self.map_id}_blacklist.json'
        self.blacklisted_keys: set[str] = self._load_blacklist()
        self.nodes: dict[str, TopoNode] = {}
        self.adj: dict[str, list[TopoEdge]] = {}
        self.teleports: list[TopoNode] = []
        self.spawns: list[TopoNode] = []
        self._build_graph()

    def _load_blacklist(self) -> set[str]:
        if not self._bl_path.exists():
            return set()
        try:
            raw = json.loads(self._bl_path.read_text(encoding='utf-8'))
            return set(str(k) for k in (raw.get('blacklisted_edges') or []))
        except Exception:
            return set()

    def _save_blacklist(self) -> None:
        self._bl_path.parent.mkdir(parents=True, exist_ok=True)
        payload = {
            'schema': 1,
            'map_id': self.map_id,
            'updated_at': round(time.time(), 3),
            'blacklisted_edges': sorted(self.blacklisted_keys),
        }
        self._bl_path.write_text(json.dumps(payload, ensure_ascii=False, indent=2), encoding='utf-8')

    def blacklist_edge(self, edge_id: str, *, pos: tuple[float, float] | None = None, reason: str = 'stuck') -> dict[str, Any]:
        eid = str(edge_id or '').strip()
        if eid:
            self.blacklisted_keys.add(eid)
            self._save_blacklist()
        if pos is not None:
            self.exp_store.record_stuck(pos, reason=reason)
        for elist in self.adj.values():
            for e in elist:
                if e.edge_id == eid:
                    e.blacklisted = True
        return {'ok': True, 'edge_id': eid, 'blacklisted_count': len(self.blacklisted_keys)}

    def clear_blacklist(self) -> dict[str, Any]:
        self.blacklisted_keys.clear()
        self._save_blacklist()
        for elist in self.adj.values():
            for e in elist:
                e.blacklisted = False
        return {'ok': True, 'blacklisted_count': 0}

    def _add_node(self, node: TopoNode) -> None:
        self.nodes[node.node_id] = node
        self.adj.setdefault(node.node_id, [])

    def _add_edge(self, edge: TopoEdge) -> None:
        if edge.edge_id in self.blacklisted_keys:
            edge.blacklisted = True
        self.adj.setdefault(edge.src_id, []).append(edge)

    def _dist_m(self, a: TopoNode, b: TopoNode) -> float:
        return math.hypot(a.x - b.x, a.y - b.y) / self.units_per_meter

    def _build_graph(self) -> None:
        # 1. 加载地图传送点
        for base in (self.data_root, self.root):
            mp = base / 'assets' / 'map' / f'{self.map_id}.json'
            if mp.exists():
                try:
                    raw = json.loads(mp.read_text(encoding='utf-8'))
                    for idx, tp in enumerate(raw.get('teleports') or []):
                        pos = tp.get('position') or tp.get('pos')
                        if isinstance(pos, list) and len(pos) >= 2:
                            x, y = float(pos[0]), float(pos[1])
                            nid = f'tp:{tp.get("id") or idx}'
                            nd = TopoNode(nid, round(x, 2), round(y, 2), round(self.elev.sample_z(x, y), 2), 'teleport', str(tp.get('name') or f'传送点 #{idx + 1}'))
                            self._add_node(nd)
                            self.teleports.append(nd)
                    break
                except Exception:
                    pass

        # 2. 加载奇波栖息/刷新点（仅取前 120 个代表性点位避免图膨胀）
        for base in (self.data_root, self.root):
            hp = base / 'assets' / 'map' / 'habitats' / f'{self.map_id}.json'
            if hp.exists():
                try:
                    raw = json.loads(hp.read_text(encoding='utf-8'))
                    items = raw if isinstance(raw, list) else (raw.get('habitats') or raw.get('points') or raw.get('items') or [])
                    for idx, it in enumerate(items[:140]):
                        if not isinstance(it, dict):
                            continue
                        pos = it.get('position') or it.get('pos')
                        if isinstance(pos, list) and len(pos) >= 2:
                            x, y = float(pos[0]), float(pos[1])
                        elif it.get('x') is not None and it.get('y') is not None:
                            x, y = float(it['x']), float(it['y'])
                        else:
                            continue
                        nid = f'sp:{it.get("id") or idx}'
                        species = str(it.get('species') or it.get('kibo') or it.get('name') or '奇波点位')
                        nd = TopoNode(nid, round(x, 2), round(y, 2), round(self.elev.sample_z(x, y), 2), 'spawn', species, species)
                        self._add_node(nd)
                        self.spawns.append(nd)
                    break
                except Exception:
                    pass

        # 3. 注入个人经验图（Track A 沉淀的高可靠有向边）
        for eid, ee in self.exp_store.edges.items():
            s_id = f'exp:{eid}:s'
            d_id = f'exp:{eid}:d'
            sn = TopoNode(s_id, ee.src[0], ee.src[1], round(self.elev.sample_z(ee.src[0], ee.src[1]), 2), 'exp', '经验节点')
            dn = TopoNode(d_id, ee.dst[0], ee.dst[1], round(self.elev.sample_z(ee.dst[0], ee.dst[1]), 2), 'exp', '经验节点')
            self._add_node(sn)
            self._add_node(dn)
            self._add_edge(TopoEdge(
                edge_id=f'exp:{eid}',
                src_id=s_id,
                dst_id=d_id,
                layer='jump_up' if ee.jump_points else 'ground',
                distance_m=ee.length_m,
                base_cost=max(1.0, ee.length_m),
                dz_m=round(dn.z - sn.z, 2),
                from_experience=True,
                reliability=ee.reliability,
                blacklisted=(ee.stuck_count >= 2 or f'exp:{eid}' in self.blacklisted_keys),
                jump_points=ee.jump_points,
            ))

        # 4. 为相邻节点建立多层有向拓扑边（近距地面/跳跃/单向高台下跳 + 长距空陆混行飞行转场）
        all_nodes = list(self.nodes.values())
        for i, a in enumerate(all_nodes):
            # 找最近的 8 个邻居建边，保持图稀疏高效
            dists = []
            for j, b in enumerate(all_nodes):
                if i == j:
                    continue
                dm = self._dist_m(a, b)
                if dm <= 260.0:
                    dists.append((dm, b))
            dists.sort(key=lambda x: x[0])
            for dm, b in dists[:8]:
                dz = b.z - a.z
                eid = f'{a.node_id}->{b.node_id}'
                if dm <= self.hybrid_flight_threshold_m and -8.0 <= dz <= 1.8:
                    if dz > 0.5:
                        layer, cost = 'jump_up', dm * 1.18 + dz * 2.5
                    elif dz < -1.5:
                        layer, cost = 'drop_down', dm * 1.05
                    else:
                        layer, cost = 'ground', dm
                    self._add_edge(TopoEdge(eid, a.node_id, b.node_id, layer, round(dm, 2), round(cost, 2), round(dz, 2)))
                else:
                    # 超过陆行舒适跨距或陡峭上坡 -> APAP 空陆混行飞行转场边（起飞开销 + 快速飞行）
                    cost = 18.0 + dm * 0.72 + max(0.0, dz) * 0.6
                    self._add_edge(TopoEdge(eid, a.node_id, b.node_id, 'flight_transfer', round(dm, 2), round(cost, 2), round(dz, 2)))

    def _shortest_path(self, src_id: str, dst_id: str) -> list[TopoEdge]:
        if src_id == dst_id or src_id not in self.nodes or dst_id not in self.nodes:
            return []
        pq: list[tuple[float, str]] = [(0.0, src_id)]
        best: dict[str, float] = {src_id: 0.0}
        prev: dict[str, tuple[str, TopoEdge]] = {}
        while pq:
            cost, u = heapq.heappop(pq)
            if u == dst_id:
                break
            if cost > best.get(u, math.inf):
                continue
            for e in self.adj.get(u, ()):
                nc = cost + e.effective_cost
                if nc < best.get(e.dst_id, math.inf):
                    best[e.dst_id] = nc
                    prev[e.dst_id] = (u, e)
                    heapq.heappush(pq, (nc, e.dst_id))
        if dst_id not in prev:
            # 兜底：若目标在孤立群岛，直接生成一条空陆混行飞行转场边
            a, b = self.nodes[src_id], self.nodes[dst_id]
            dm = self._dist_m(a, b)
            return [TopoEdge(
                edge_id=f'{src_id}->{dst_id}:direct_flight',
                src_id=src_id,
                dst_id=dst_id,
                layer='flight_transfer',
                distance_m=round(dm, 2),
                base_cost=round(18.0 + dm * 0.72, 2),
                dz_m=round(b.z - a.z, 2),
            )]
        path: list[TopoEdge] = []
        cur = dst_id
        while cur != src_id:
            u, e = prev[cur]
            path.append(e)
            cur = u
        path.reverse()
        return path

    def plan_hybrid_route(
        self,
        target_node_ids: list[str] | None = None,
        *,
        max_targets: int = 5,
    ) -> dict[str, Any]:
        """为选定奇波刷点规划多段空陆混行拓扑路线（最近传送点起飞/出发 -> 串联各电子围栏）。"""
        if target_node_ids:
            targets = [self.nodes[nid] for nid in target_node_ids if nid in self.nodes]
        else:
            targets = self.spawns[:max(2, min(max_targets, len(self.spawns)))]
        if not targets:
            return {'ok': False, 'error': '当前地图暂无可规划的刷怪点位'}

        # 选离首个目标最近的传送点作为起点
        start_node = min(self.teleports, key=lambda tp: self._dist_m(tp, targets[0])) if self.teleports else targets[0]

        # 最近邻排序串联目标
        remaining = list(targets)
        ordered: list[TopoNode] = [start_node]
        cur = start_node
        while remaining:
            nxt = min(remaining, key=lambda n: self._dist_m(cur, n))
            ordered.append(nxt)
            remaining.remove(nxt)
            cur = nxt

        legs: list[dict[str, Any]] = []
        total_m = 0.0
        ground_m = 0.0
        flight_m = 0.0
        exp_used = 0
        blacklisted_hit = 0

        for i in range(len(ordered) - 1):
            a, b = ordered[i], ordered[i + 1]
            edges = self._shortest_path(a.node_id, b.node_id)
            for e in edges:
                na, nb = self.nodes[e.src_id], self.nodes[e.dst_id]
                total_m += e.distance_m
                if e.layer == 'flight_transfer':
                    flight_m += e.distance_m
                else:
                    ground_m += e.distance_m
                if e.from_experience:
                    exp_used += 1
                if e.blacklisted:
                    blacklisted_hit += 1
                legs.append({
                    'edge_id': e.edge_id,
                    'layer': e.layer,
                    'from': [na.x, na.y],
                    'to': [nb.x, nb.y],
                    'distance_m': e.distance_m,
                    'dz_m': e.dz_m,
                    'from_experience': e.from_experience,
                    'blacklisted': e.blacklisted,
                    'jump_points': e.jump_points,
                })

        fences = [
            {
                'zone_id': f'tb-fence-{idx + 1}',
                'node_id': n.node_id,
                'name': n.label or f'目标 #{idx + 1}',
                'x': n.x,
                'y': n.y,
                'radius_m': 22.0,
            }
            for idx, n in enumerate(ordered[1:])
        ]
        return {
            'ok': True,
            'map_id': self.map_id,
            'start_teleport': start_node.to_dict(),
            'ordered_targets': [n.to_dict() for n in ordered[1:]],
            'legs': legs,
            'fences': fences,
            'stats': {
                'total_m': round(total_m, 1),
                'ground_m': round(ground_m, 1),
                'flight_m': round(flight_m, 1),
                'leg_count': len(legs),
                'flight_legs': sum(1 for l in legs if l['layer'] == 'flight_transfer'),
                'exp_edges_used': exp_used,
                'blacklisted_avoided': len(self.blacklisted_keys),
                'blacklisted_hit': blacklisted_hit,
            },
        }

    def overview(self) -> dict[str, Any]:
        all_edges = [e for el in self.adj.values() for e in el]
        return {
            'ok': True,
            'map_id': self.map_id,
            'world_size': [8192, 8192],
            'units_per_meter': self.units_per_meter,
            'image_url': f'/api/maps/{self.map_id}/image',
            'teleports': [t.to_dict() for t in self.teleports],
            'spawns': [s.to_dict() for s in self.spawns],
            'experience_edges': [e.to_dict() for e in self.exp_store.edges.values()],
            'blacklisted_edges': sorted(self.blacklisted_keys),
            'graph_stats': {
                'nodes': len(self.nodes),
                'directed_edges': len(all_edges),
                'ground_edges': sum(1 for e in all_edges if e.layer == 'ground'),
                'jump_or_drop_edges': sum(1 for e in all_edges if e.layer in ('jump_up', 'drop_down')),
                'flight_edges': sum(1 for e in all_edges if e.layer == 'flight_transfer'),
                'experience_edges': len(self.exp_store.edges),
                'blacklisted_edges': len(self.blacklisted_keys),
            },
        }
