"""v89 个人经验图（Personal Experience Graph）：
将用户在双轨 A 中成功跑通的录制路段、跳跃点、坐骑切换点以及实测卡死点沉淀为本地有向经验图，
供阶段三（双轨 B 抽象拓扑图）优先采信高可靠路段、自动避开历史卡死边。
"""
from __future__ import annotations

from dataclasses import asdict, dataclass, field
import json
import math
from pathlib import Path
import time
from typing import Any


def _cell_key(x: float, y: float, grid_u: float = 24.0) -> str:
    return f'{int(round(x / grid_u))}:{int(round(y / grid_u))}'


@dataclass
class ExperienceEdge:
    edge_id: str
    src: list[float]
    dst: list[float]
    length_m: float
    action_tags: list[str] = field(default_factory=lambda: ['walk'])
    jump_points: list[list[float]] = field(default_factory=list)
    mount_points: list[list[float]] = field(default_factory=list)
    success_count: int = 1
    stuck_count: int = 0
    last_updated: float = 0.0

    @property
    def reliability(self) -> float:
        # Laplace 平滑可靠度：(s + 1) / (s + f + 2)
        return (self.success_count + 1.0) / (self.success_count + self.stuck_count + 2.0)

    def to_dict(self) -> dict[str, Any]:
        d = asdict(self)
        d['reliability'] = round(self.reliability, 4)
        return d

    @classmethod
    def from_dict(cls, data: dict[str, Any]) -> 'ExperienceEdge':
        return cls(
            edge_id=str(data.get('edge_id') or ''),
            src=[float(data['src'][0]), float(data['src'][1])],
            dst=[float(data['dst'][0]), float(data['dst'][1])],
            length_m=float(data.get('length_m', 0.0)),
            action_tags=list(data.get('action_tags') or ['walk']),
            jump_points=[[float(p[0]), float(p[1])] for p in (data.get('jump_points') or [])],
            mount_points=[[float(p[0]), float(p[1])] for p in (data.get('mount_points') or [])],
            success_count=int(data.get('success_count', 1)),
            stuck_count=int(data.get('stuck_count', 0)),
            last_updated=float(data.get('last_updated', 0.0)),
        )


class ExperienceGraphStore:
    """按地图持久化个人经验图（仅存抽象拓扑边与动作提示，不依赖外部原始资源）。"""

    def __init__(self, data_root: Path, map_id: str, *, units_per_meter: float = 3.900952) -> None:
        self.data_root = Path(data_root)
        self.map_id = str(map_id or 'sprout_valley').strip() or 'sprout_valley'
        self.units_per_meter = max(0.5, float(units_per_meter))
        self.path = self.data_root / 'special_kibo_outputs' / 'experience_graph' / f'{self.map_id}.json'
        self.edges: dict[str, ExperienceEdge] = {}
        self.stuck_hotspots: list[dict[str, Any]] = []
        self._load()

    def _load(self) -> None:
        if not self.path.exists():
            return
        try:
            raw = json.loads(self.path.read_text(encoding='utf-8'))
            for item in (raw.get('edges') or []):
                edge = ExperienceEdge.from_dict(item)
                if edge.edge_id:
                    self.edges[edge.edge_id] = edge
            self.stuck_hotspots = list(raw.get('stuck_hotspots') or [])[-120:]
        except Exception:
            pass

    def save(self) -> None:
        self.path.parent.mkdir(parents=True, exist_ok=True)
        payload = {
            'schema': 1,
            'map_id': self.map_id,
            'units_per_meter': self.units_per_meter,
            'updated_at': round(time.time(), 3),
            'edges': [e.to_dict() for e in self.edges.values()],
            'stuck_hotspots': self.stuck_hotspots[-120:],
        }
        self.path.write_text(json.dumps(payload, ensure_ascii=False, indent=2), encoding='utf-8')

    def ingest_polyline(
        self,
        points: list[tuple[float, float]],
        *,
        jump_points: list[tuple[float, float]] | None = None,
        mount_points: list[tuple[float, float]] | None = None,
        action_tags: list[str] | None = None,
        success: bool = True,
    ) -> int:
        """将一条路线拆解为有向经验边并并入个人经验图，返回新增/更新边数。"""
        if len(points) < 2:
            return 0
        now = time.time()
        jumps = list(jump_points or [])
        mounts = list(mount_points or [])
        tags = list(action_tags or ['walk'])
        touched = 0
        for i in range(len(points) - 1):
            a = points[i]
            b = points[i + 1]
            dist_u = math.hypot(b[0] - a[0], b[1] - a[1])
            dist_m = dist_u / self.units_per_meter
            if dist_m < 1.5:
                continue
            eid = f'{_cell_key(a[0], a[1])}->{_cell_key(b[0], b[1])}'
            seg_jumps = [
                [round(jp[0], 2), round(jp[1], 2)]
                for jp in jumps
                if _point_to_seg_dist(jp, a, b) <= 4.0 * self.units_per_meter
            ]
            seg_mounts = [
                [round(mp[0], 2), round(mp[1], 2)]
                for mp in mounts
                if _point_to_seg_dist(mp, a, b) <= 4.0 * self.units_per_meter
            ]
            seg_tags = list(dict.fromkeys(tags + (['jump'] if seg_jumps else []) + (['mount'] if seg_mounts else [])))
            existing = self.edges.get(eid)
            if existing is None:
                self.edges[eid] = ExperienceEdge(
                    edge_id=eid,
                    src=[round(a[0], 2), round(a[1], 2)],
                    dst=[round(b[0], 2), round(b[1], 2)],
                    length_m=round(dist_m, 2),
                    action_tags=seg_tags,
                    jump_points=seg_jumps[:8],
                    mount_points=seg_mounts[:4],
                    success_count=1 if success else 0,
                    stuck_count=0 if success else 1,
                    last_updated=now,
                )
            else:
                if success:
                    existing.success_count += 1
                else:
                    existing.stuck_count += 1
                existing.action_tags = list(dict.fromkeys(existing.action_tags + seg_tags))
                if seg_jumps:
                    existing.jump_points = (existing.jump_points + seg_jumps)[:8]
                if seg_mounts:
                    existing.mount_points = (existing.mount_points + seg_mounts)[:4]
                existing.last_updated = now
            touched += 1
        if touched:
            self.save()
        return touched

    def record_stuck(self, pos: tuple[float, float], *, target: tuple[float, float] | None = None, reason: str = 'stuck') -> None:
        now = time.time()
        self.stuck_hotspots.append({
            'pos': [round(float(pos[0]), 2), round(float(pos[1]), 2)],
            'target': [round(float(target[0]), 2), round(float(target[1]), 2)] if target else None,
            'reason': reason,
            't': round(now, 3),
        })
        if target is not None:
            eid = f'{_cell_key(pos[0], pos[1])}->{_cell_key(target[0], target[1])}'
            if eid in self.edges:
                self.edges[eid].stuck_count += 1
                self.edges[eid].last_updated = now
        self.save()

    def summary(self) -> dict[str, Any]:
        edges = list(self.edges.values())
        trusted = sum(1 for e in edges if e.reliability >= 0.65)
        penalized = sum(1 for e in edges if e.stuck_count > 0)
        jump_total = sum(len(e.jump_points) for e in edges)
        mount_total = sum(len(e.mount_points) for e in edges)
        avg_rel = sum(e.reliability for e in edges) / len(edges) if edges else 0.0
        return {
            'map_id': self.map_id,
            'edge_count': len(edges),
            'trusted_edges': trusted,
            'penalized_edges': penalized,
            'jump_hints': jump_total,
            'mount_hints': mount_total,
            'stuck_hotspots': len(self.stuck_hotspots),
            'avg_reliability': round(avg_rel, 3),
            'recent_edges': [e.to_dict() for e in sorted(edges, key=lambda x: x.last_updated, reverse=True)[:12]],
        }


def _point_to_seg_dist(p: tuple[float, float], a: tuple[float, float], b: tuple[float, float]) -> float:
    vx, vy = b[0] - a[0], b[1] - a[1]
    wx, wy = p[0] - a[0], p[1] - a[1]
    c1 = vx * wx + vy * wy
    if c1 <= 0.0:
        return math.hypot(p[0] - a[0], p[1] - a[1])
    c2 = vx * vx + vy * vy
    if c2 <= c1:
        return math.hypot(p[0] - b[0], p[1] - b[1])
    t = c1 / max(c2, 1e-9)
    px, py = a[0] + t * vx, a[1] + t * vy
    return math.hypot(p[0] - px, p[1] - py)
