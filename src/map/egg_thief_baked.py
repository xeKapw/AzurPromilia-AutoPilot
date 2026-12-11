"""Offline 3D-mesh-to-static-route baker and mesh-free runtime loader for Egg Thief.

Bakes TP-partitioned fixed routes (open-sky straight drop + covered-egg minimal
straight corridor entry) for both Sprout Valley and Felis so mesh-free PCs can
execute safe, deterministic routes without shipping multi-MB 3D nav meshes.
"""
from __future__ import annotations

import heapq
import json
import math
import time
from collections import deque
from pathlib import Path

import numpy as np

from src.map.egg_thief_plan import (
    CORRIDOR_M,
    EggThiefPlanError,
    FlightTerrain,
    _align_teleports_to_world,
    build_leg,
    load_teleports,
)
from src.map.fixed_sites import load_fixed_sites

BAKED_REL_PATH = 'assets/map/official_tables/egg_thief_baked_routes.json'
OVERHEAD_THRESHOLD_M = 6.0
CROSS_ZONE_LINK_MAX_M = 160.0
_BAKED_CACHE: dict[tuple[str, str], tuple[tuple[int, int] | None, dict | None]] = {}

# Hand-tuned low-altitude corridor overrides for special arch/overhang eggs where
# 2D heightfield/walkable-mesh planners cannot see an open-air underpass flight line.
CUSTOM_EGG_ROUTES: dict[tuple[str, str], dict] = {
    ('sprout_valley', 'promilia:100:egg:150134'): dict(
        tp_id='teleport:1000005',
        cruise_z=147.5,
        entry_z=147.5,
        climb_mode='stop',
        pop_climb_seconds=1.9,
        # TP5 (-345.27, 1920.63) -> climb ~1.9s -> fly East to (-65.0, 1920.63) -> arc turn in open valley to (-95.0, 1825.0) -> straight SSW into under-platform egg (-132.6, 1740.1)
        waypoints=[[-65.0, 1920.63, 147.5], [-95.0, 1825.0, 147.5]],
        ceiling_z=190.02,
        bearing_deg=90,
    ),
}


def _load_world_dict(data_root: Path, map_id: str) -> dict:
    p = Path(data_root) / 'assets' / 'map' / f'{map_id}.json'
    doc = json.loads(p.read_text(encoding='utf-8'))
    doc['map_id'] = map_id
    doc['source_path'] = str(p)
    return doc


class _NavMesh3D:
    """Offline 3D walkable navmesh loader for exact vertical roof checks & doorway BFS."""

    def __init__(self, path: Path):
        data = np.load(path)
        self.V = data['vertices']
        self.T = data['triangles']
        self.LS = data['link_starts']
        self.L = data['links']
        self.C = self.V[self.T].mean(axis=1)
        self.v0 = self.V[self.T[:, 0]]
        self.v1 = self.V[self.T[:, 1]]
        self.v2 = self.V[self.T[:, 2]]
        self.xmin = np.minimum(np.minimum(self.v0[:, 0], self.v1[:, 0]), self.v2[:, 0])
        self.xmax = np.maximum(np.maximum(self.v0[:, 0], self.v1[:, 0]), self.v2[:, 0])
        self.zmin = np.minimum(np.minimum(self.v0[:, 2], self.v1[:, 2]), self.v2[:, 2])
        self.zmax = np.maximum(np.maximum(self.v0[:, 2], self.v1[:, 2]), self.v2[:, 2])

    def vertical_hits(self, wx: float, wz: float) -> list[float]:
        mask = (self.xmin <= wx) & (self.xmax >= wx) & (self.zmin <= wz) & (self.zmax >= wz)
        idx = np.where(mask)[0]
        if len(idx) == 0:
            return []
        a, b, c_ = self.v0[idx], self.v1[idx], self.v2[idx]
        v0x, v0z = c_[:, 0] - a[:, 0], c_[:, 2] - a[:, 2]
        v1x, v1z = b[:, 0] - a[:, 0], b[:, 2] - a[:, 2]
        v2x, v2z = wx - a[:, 0], wz - a[:, 2]
        dot00 = v0x * v0x + v0z * v0z
        dot01 = v0x * v1x + v0z * v1z
        dot02 = v0x * v2x + v0z * v2z
        dot11 = v1x * v1x + v1z * v1z
        dot12 = v1x * v2x + v1z * v2z
        denom = dot00 * dot11 - dot01 * dot01
        ok = np.abs(denom) > 1e-8
        safe_d = np.where(ok, denom, 1.0)
        u = np.where(ok, (dot11 * dot02 - dot01 * dot12) / safe_d, -1.0)
        v = np.where(ok, (dot00 * dot12 - dot01 * dot02) / safe_d, -1.0)
        hit = (u >= -1e-4) & (v >= -1e-4) & (u + v <= 1.0001)
        if not np.any(hit):
            return []
        yh = a[hit, 1] + u[hit] * (c_[hit, 1] - a[hit, 1]) + v[hit] * (b[hit, 1] - a[hit, 1])
        return sorted(float(val) for val in yh)

    def ceiling_above(self, wx: float, wz: float, z: float) -> float | None:
        center_hits = [h for h in self.vertical_hits(wx, wz) if h > z + 4.0]
        if not center_hits:
            return None
        # Confirm at least 1 cardinal neighbor (±1.5m) is also covered to reject triangle slivers
        neighbor_hits = []
        for ox, oz in ((1.5, 0.0), (-1.5, 0.0), (0.0, 1.5), (0.0, -1.5)):
            hs = [h for h in self.vertical_hits(wx + ox, wz + oz) if h > z + 4.0]
            if hs:
                neighbor_hits.extend(hs)
        if not neighbor_hits:
            return None
        return round(max(center_hits + neighbor_hits), 2)

    def is_open_sky_pad(self, wx: float, wz: float, y: float, r: float = 4.0) -> bool:
        if any(h > y + 4.0 for h in self.vertical_hits(wx, wz)):
            return False
        for ox, oz in ((r, 0.0), (-r, 0.0), (0.0, r), (0.0, -r)):
            ys = self.vertical_hits(wx + ox, wz + oz)
            if ys and (max(ys) - min(ys)) >= 5.0:
                return False
            if any(h > y + 8.0 for h in ys):
                return False
        return True

    def seg_walkable(self, p1: tuple[float, float], p2: tuple[float, float], y_lo: float, y_hi: float, margin_r: float = 1.0) -> bool:
        dist = math.hypot(p2[0] - p1[0], p2[1] - p1[1])
        steps = max(2, int(math.ceil(dist / 1.0)))
        dx = (p2[0] - p1[0]) / max(dist, 1e-6)
        dz = (p2[1] - p1[1]) / max(dist, 1e-6)
        nx, nz = -dz, dx
        for i in range(steps + 1):
            f = i / steps
            px = p1[0] + (p2[0] - p1[0]) * f
            pz = p1[1] + (p2[1] - p1[1]) * f
            if not any(y_lo <= h <= y_hi for h in self.vertical_hits(px, pz)):
                return False
            if margin_r > 0.0 and 0 < i < steps:
                for side in (-margin_r, margin_r):
                    if not any(y_lo <= h <= y_hi for h in self.vertical_hits(px + nx * side, pz + nz * side)):
                        return False
        return True

    def plan_walkable_corridor(self, wx: float, ey: float, wz: float, nav, world: dict, units: float, ceiling_z: float, *, primary_tp_w: tuple[float, float] | None = None) -> dict | None:
        from src.map.egg_thief_plan import _geometry_check

        d2 = (self.C[:, 0] - wx) ** 2 + (self.C[:, 2] - wz) ** 2
        cand = np.where((d2 < 36.0) & (np.abs(self.C[:, 1] - ey) < 5.0))[0]
        cand = cand[np.argsort(d2[cand])]
        start_tri = None
        for ti in cand:
            vis = {int(ti)}
            q = deque([int(ti)])
            while q and len(vis) < 50:
                u = q.popleft()
                for w in self.L[self.LS[u]:self.LS[u + 1]]:
                    wi = int(w)
                    if wi not in vis:
                        vis.add(wi)
                        q.append(wi)
            if len(vis) >= 50:
                start_tri = int(ti)
                break
        if start_tri is None:
            return None

        dist = {start_tri: 0.0}
        parent = {start_tri: -1}
        pq = [(0.0, start_tri)]
        sector_exits: dict[int, tuple[float, int]] = {}
        while pq:
            d, u = heapq.heappop(pq)
            if d > dist[u] + 1e-6 or d > 75.0:
                continue
            ux, uy, uz = float(self.C[u, 0]), float(self.C[u, 1]), float(self.C[u, 2])
            if d >= 10.0 and self.is_open_sky_pad(ux, uz, uy, r=4.0):
                deg = int(math.degrees(math.atan2(uz - wz, ux - wx)) % 360)
                sec = deg // 30
                if sec not in sector_exits:
                    sector_exits[sec] = (d, u)
            for w in self.L[self.LS[u]:self.LS[u + 1]]:
                wi = int(w)
                step = math.dist((ux, uy, uz), (float(self.C[wi, 0]), float(self.C[wi, 1]), float(self.C[wi, 2])))
                nd = d + step
                if nd < dist.get(wi, 1e9):
                    dist[wi] = nd
                    parent[wi] = u
                    heapq.heappush(pq, (nd, wi))

        if not sector_exits:
            return None

        gap = ceiling_z - ey
        entry_z = round(min(ey + 6.0, max(ey + 3.5, ceiling_z - 4.0)), 2)
        walls = getattr(nav, 'air_wall_mask', None)
        egg_map = [(wx - nav.ox) * nav.scale, (wz - nav.oz) * nav.scale]
        best = None
        for sec, (path_len, u) in sector_exits.items():
            raw = []
            cur = u
            while cur != -1:
                raw.append((float(self.C[cur, 0]), float(self.C[cur, 2])))
                cur = parent[cur]
            # Drop trailing micro-points within 4.5m of the egg so final approach stays clean
            while len(raw) > 2 and math.hypot(raw[-1][0] - wx, raw[-1][1] - wz) < 4.5:
                raw.pop()
            # Greedy line-of-sight simplification from outside -> inside
            simp = [raw[0]]
            i = 0
            while i < len(raw) - 1:
                best_j = i + 1
                for j in range(len(raw) - 1, i, -1):
                    if self.seg_walkable(raw[i], raw[j], ey - 10.0, ey + 10.0, margin_r=1.0):
                        best_j = j
                        break
                simp.append(raw[best_j])
                i = best_j
            # Keep only outer anchor + interior turns (max 5 waypoints)
            if len(simp) > 5:
                continue
            wps_map = []
            valid = True
            prev_xy = None
            for px_w, pz_w in simp:
                mx = round((px_w - nav.ox) * nav.scale, 2)
                my = round((pz_w - nav.oz) * nav.scale, 2)
                c = int(round((px_w - nav.xmin) / nav.cell))
                r = int(round((pz_w - nav.zmin) / nav.cell))
                if not (1 <= r < nav.gw - 1 and 1 <= c < nav.gw - 1):
                    valid = False
                    break
                if walls is not None and bool(walls[r, c]):
                    valid = False
                    break
                if prev_xy is not None:
                    try:
                        _geometry_check(world, prev_xy, [mx, my])
                    except EggThiefPlanError:
                        valid = False
                        break
                wps_map.append([mx, my, entry_z])
                prev_xy = [mx, my]
            if not valid or not wps_map:
                continue
            try:
                _geometry_check(world, wps_map[-1][:2], egg_map)
            except EggThiefPlanError:
                continue
            tp_dist = math.hypot(simp[0][0] - primary_tp_w[0], simp[0][1] - primary_tp_w[1]) if primary_tp_w else 0.0
            deg = int(round(math.degrees(math.atan2(simp[0][1] - wz, simp[0][0] - wx)) % 360))
            score = (len(wps_map), round(path_len + 0.25 * tp_dist, 2))
            if best is None or score < best[0]:
                best = (score, dict(
                    anchor=wps_map[0],
                    waypoints=wps_map,
                    entry_z=entry_z,
                    corridor_m=round(path_len, 1),
                    bearing_deg=deg,
                    ceiling_z=ceiling_z,
                    vertical_gap_m=round(gap, 2),
                ))
        return best[1] if best is not None else None


def _load_nav_mesh(data_root: Path, nav) -> _NavMesh3D | None:
    if nav is None or getattr(nav, 'sid', None) is None:
        return None
    p = Path(data_root) / 'assets' / 'map' / 'nav_exp' / f'nav_mesh_{int(nav.sid)}.npz'
    if not p.is_file():
        return None
    return _NavMesh3D(p)


def _sample_solid_ceiling(nav, x: float, y: float, z: float, *, mesh3d: _NavMesh3D | None = None) -> float | None:
    """Return solid overhead height (platforms/roofs/upper terrain) directly blocking vertical drop."""
    if nav is None:
        return None
    if mesh3d is not None:
        wx = x / nav.scale + nav.ox
        wz = y / nav.scale + nav.oz
        return mesh3d.ceiling_above(wx, wz, z)
    c = int(round((x / nav.scale + nav.ox - nav.xmin) / nav.cell))
    r = int(round((y / nav.scale + nav.oz - nav.zmin) / nav.cell))
    if not (0 <= r < nav.gw and 0 <= c < nav.gw):
        return None
    # Fallback without 3D mesh: check ground_h ONLY (obs_h has +35m tree/cliff padding and causes false roofs)
    hits = []
    for dr in (-1, 0, 1):
        for dc in (-1, 0, 1):
            rr, cc = r + dr, c + dc
            if not (0 <= rr < nav.gw and 0 <= cc < nav.gw):
                continue
            gh = float(nav.ground_h[rr, cc])
            if math.isfinite(gh) and gh > -1e8 and gh > z + 6.0:
                hits.append(gh)
    gh0 = float(nav.ground_h[r, c])
    center_covered = math.isfinite(gh0) and gh0 > -1e8 and gh0 > z + 6.0
    if center_covered and len(hits) >= 2:
        return round(max(hits), 2)
    return None


def _find_corridor_anchor(nav, world: dict, egg_xy: list[float], egg_z: float, ceiling_z: float, units: float, *, mesh3d: _NavMesh3D | None = None, primary_tp_w: tuple[float, float] | None = None):
    """Find the shortest unobstructed horizontal entry anchor + doorway waypoints outside an overhead cover."""
    if mesh3d is not None and nav is not None:
        wx = egg_xy[0] / nav.scale + nav.ox
        wz = egg_xy[1] / nav.scale + nav.oz
        res = mesh3d.plan_walkable_corridor(wx, egg_z, wz, nav, world, units, ceiling_z, primary_tp_w=primary_tp_w)
        if res is not None:
            return res

    from src.map.egg_thief_plan import _geometry_check

    gap = ceiling_z - egg_z
    entry_z = round(min(egg_z + 6.0, max(egg_z + 3.5, ceiling_z - 4.0)), 2)
    best = None
    passable = getattr(nav, 'passable', None)
    # Scan 24 radial directions (15-degree steps) from 8m to 85m outward
    for deg in range(0, 360, 15):
        rad = math.radians(deg)
        dx, dy = math.cos(rad), math.sin(rad)
        for dist_m in range(8, 86, 4):
            ax = egg_xy[0] + dx * dist_m * units
            ay = egg_xy[1] + dy * dist_m * units
            anchor_ceil = _sample_solid_ceiling(nav, ax, ay, entry_z, mesh3d=mesh3d)
            if anchor_ceil is not None:
                continue
            c = int(round((ax / nav.scale + nav.ox - nav.xmin) / nav.cell))
            r = int(round((ay / nav.scale + nav.oz - nav.zmin) / nav.cell))
            if not (1 <= r < nav.gw - 1 and 1 <= c < nav.gw - 1):
                continue
            walls = getattr(nav, 'air_wall_mask', None)
            if walls is not None and bool(walls[r, c]):
                continue
            try:
                _geometry_check(world, [ax, ay], egg_xy)
            except EggThiefPlanError:
                continue
            # Check horizontal corridor from outer anchor to egg stays clear of solid walls & rising ground
            corridor_ok = True
            steps = max(2, int(dist_m / 3))
            for s in range(1, steps):
                f = s / steps
                px = egg_xy[0] + (ax - egg_xy[0]) * f
                py = egg_xy[1] + (ay - egg_xy[1]) * f
                pc = int(round((px / nav.scale + nav.ox - nav.xmin) / nav.cell))
                pr = int(round((py / nav.scale + nav.oz - nav.zmin) / nav.cell))
                if not (0 <= pr < nav.gw and 0 <= pc < nav.gw):
                    corridor_ok = False
                    break
                if walls is not None and bool(walls[pr, pc]):
                    corridor_ok = False
                    break
                gh = float(nav.ground_h[pr, pc])
                if math.isfinite(gh) and gh > -1e8 and gh > entry_z - 1.5:
                    # Only allow high ground_h if it is overhead cover above a passable cell
                    if not (gh >= ceiling_z - 3.0 and passable is not None and bool(passable[pr, pc])):
                        corridor_ok = False
                        break
            if not corridor_ok:
                continue
            score = (dist_m, abs(deg % 90))
            if best is None or score < best[0]:
                anchor = [round(ax, 2), round(ay, 2), entry_z]
                best = (score, dict(
                    anchor=anchor,
                    waypoints=[anchor],
                    entry_z=entry_z,
                    corridor_m=dist_m,
                    bearing_deg=deg,
                    ceiling_z=ceiling_z,
                    vertical_gap_m=round(gap, 2),
                ))
            break
    return best[1] if best is not None else None


def _compact_leg(leg: dict, *, entry_mode: str = 'direct_drop', waypoints: list | None = None) -> dict:
    return dict(
        cruise_z=round(float(leg['cruise_z']), 2),
        distance_m=round(float(leg['distance_m']), 2),
        estimated_seconds=round(float(leg['estimated_seconds']), 2),
        climb_mode=leg['time']['climb_mode'],
        pop_climb_seconds=round(float(leg['time']['pop_climb_seconds']), 2),
        climb_seconds=round(float(leg['time']['climb_seconds']), 2),
        flight_seconds=round(float(leg['time']['flight_seconds']), 2),
        descent_seconds=round(float(leg['time']['descent_seconds']), 2),
        max_ground_z=round(float(leg['clearance']['max_ground_z']), 2),
        max_obstacle_z=(
            round(float(leg['clearance']['max_obstacle_z']), 2)
            if leg['clearance'].get('max_obstacle_z') is not None else None
        ),
        entry_mode=entry_mode,
        waypoints=waypoints or [],
    )


def bake_map_routes(data_root: Path, map_id: str) -> dict:
    data_root = Path(data_root)
    world = _load_world_dict(data_root, map_id)
    terrain = FlightTerrain(data_root, map_id)
    mesh3d = _load_nav_mesh(data_root, terrain.nav)
    teleports = _align_teleports_to_world(load_teleports(data_root, map_id), world)
    catalog = load_fixed_sites(data_root, map_id)
    raw_eggs = catalog.get('eggs', []) if isinstance(catalog, dict) else []

    eggs_out = {}
    zone_members: dict[str, list[str]] = {}
    egg_targets = {}

    for row in raw_eggs:
        sid = str(row.get('site_id') or '')
        pos = row.get('position')
        sw = row.get('source_world')
        if not sid or not pos or len(pos) < 2 or not sw or len(sw) < 2:
            continue
        ex, ey, ez = float(pos[0]), float(pos[1]), float(sw[1])
        target = dict(target_id=sid, site_id=sid, position=[ex, ey], z=ez, label=str(row.get('name') or sid))
        egg_targets[sid] = target

        custom = CUSTOM_EGG_ROUTES.get((map_id, sid))
        if custom is not None:
            entry_mode = 'corridor_entry'
            ceiling_z = custom.get('ceiling_z')
            waypoints = [list(wp) for wp in custom['waypoints']]
            entry_z = float(custom['entry_z'])
            corridor = dict(
                anchor=waypoints[0],
                waypoints=waypoints,
                entry_z=entry_z,
                corridor_m=round(math.dist(waypoints[0][:2], [ex, ey]) / max(terrain.units, 1e-6), 1),
                bearing_deg=int(custom.get('bearing_deg', 0)),
                ceiling_z=ceiling_z,
                vertical_gap_m=round((ceiling_z - ez), 2) if ceiling_z is not None else None,
                custom_override=True,
            )
            tp_legs = {}
            primary_tp = None
            cust_tp_id = custom.get('tp_id')
            for tp in teleports:
                if tp['id'] != cust_tp_id:
                    continue
                d_to_wp = math.dist(tp['landing_position'], waypoints[0][:2]) / max(terrain.units, 1e-6)
                d_wp_egg = math.dist(waypoints[0][:2], [ex, ey]) / max(terrain.units, 1e-6)
                dist_m = round(d_to_wp, 2)
                pop_s = float(custom.get('pop_climb_seconds', 1.9))
                flight_s = round((d_to_wp + d_wp_egg) / 14.0, 2)
                tp_legs[tp['id']] = dict(
                    cruise_z=round(float(custom['cruise_z']), 2),
                    distance_m=dist_m,
                    estimated_seconds=round(16.0 + pop_s + flight_s + 1.0, 2),
                    climb_mode=str(custom.get('climb_mode', 'stop')),
                    pop_climb_seconds=round(pop_s, 2),
                    climb_seconds=round(pop_s, 2),
                    flight_seconds=flight_s,
                    descent_seconds=1.0,
                    max_ground_z=round(ez, 2),
                    max_obstacle_z=None,
                    entry_mode=entry_mode,
                    waypoints=waypoints,
                )
                primary_tp = tp['id']
                break
            if primary_tp is not None:
                zone_members.setdefault(primary_tp, []).append(sid)
            eggs_out[sid] = dict(
                site_id=sid,
                position=[round(ex, 2), round(ey, 2)],
                z=round(ez, 2),
                zone_tp=primary_tp,
                entry_mode=entry_mode,
                ceiling_z=ceiling_z,
                corridor=corridor,
                waypoints=waypoints,
                tp_legs=tp_legs,
            )
            continue

        primary_tp_w = None
        if teleports and terrain.nav is not None:
            nearest_tp = min(teleports, key=lambda tp: (math.dist(tp['landing_position'], [ex, ey]), tp['id']))
            primary_tp_w = (
                nearest_tp['landing_position'][0] / terrain.nav.scale + terrain.nav.ox,
                nearest_tp['landing_position'][1] / terrain.nav.scale + terrain.nav.oz,
            )

        ceiling_z = _sample_solid_ceiling(terrain.nav, ex, ey, ez, mesh3d=mesh3d)
        entry_mode = 'direct_drop'
        corridor = None
        waypoints = []
        leg_target = target
        if ceiling_z is not None:
            corridor = _find_corridor_anchor(
                terrain.nav, world, [ex, ey], ez, ceiling_z, terrain.units,
                mesh3d=mesh3d, primary_tp_w=primary_tp_w,
            )
            if corridor is not None:
                entry_mode = 'corridor_entry'
                waypoints = list(corridor.get('waypoints') or [corridor['anchor']])
                # Plan high-altitude approach to the open-sky outer anchor (waypoints[0])
                leg_target = dict(target, position=waypoints[0][:2], z=waypoints[0][2])

        # Find closest reachable TP (regular or boss) for TP-zone partitioning
        ordered_tps = sorted(teleports, key=lambda tp: (math.dist(tp['landing_position'], leg_target['position']), tp['id']))
        tp_legs = {}
        primary_tp = None
        for tp in ordered_tps:
            dep = dict(kind='teleport', id=tp['id'], name=tp['label'],
                       position=tp['landing_position'], z=tp['landing_z'],
                       departure_ref=tp['departure_ref'])
            try:
                leg = build_leg(world, leg_target, dep, terrain, teleport=tp)
            except EggThiefPlanError:
                continue
            tp_legs[tp['id']] = _compact_leg(leg, entry_mode=entry_mode, waypoints=waypoints)
            if primary_tp is None:
                primary_tp = tp['id']
            if len(tp_legs) >= 2:
                break

        if primary_tp is not None:
            zone_members.setdefault(primary_tp, []).append(sid)

        eggs_out[sid] = dict(
            site_id=sid,
            position=[round(ex, 2), round(ey, 2)],
            z=round(ez, 2),
            zone_tp=primary_tp,
            entry_mode=entry_mode,
            ceiling_z=ceiling_z,
            corridor=corridor,
            waypoints=waypoints,
            tp_legs=tp_legs,
        )

    # Bake intra-zone pairwise edges + close cross-zone straight edges
    edges = {}
    sids = sorted(eggs_out.keys())
    for u in sids:
        eu = eggs_out[u]
        tu = egg_targets[u]
        for v in sids:
            if u == v:
                continue
            ev = eggs_out[v]
            same_zone = eu['zone_tp'] is not None and eu['zone_tp'] == ev['zone_tp']
            dist_m = math.dist(eu['position'], ev['position']) / max(terrain.units, 1e-6)
            if not same_zone and dist_m > CROSS_ZONE_LINK_MAX_M:
                continue
            # If departure egg u is covered, exit via its outer anchor first
            exit_wps = list(eu['waypoints']) if eu['entry_mode'] == 'corridor_entry' else []
            dep_pos = exit_wps[0][:2] if exit_wps else tu['position']
            dep_z = exit_wps[0][2] if exit_wps else tu['z']
            dep = dict(kind='continue', id=u, name=u, position=dep_pos, z=dep_z, departure_ref=None)

            tv = egg_targets[v]
            entry_wps = list(ev['waypoints']) if ev['entry_mode'] == 'corridor_entry' else []
            dst_target = dict(tv, position=entry_wps[0][:2], z=entry_wps[0][2]) if entry_wps else tv
            try:
                leg = build_leg(world, dst_target, dep, terrain)
            except EggThiefPlanError:
                continue
            edges[f'{u}->{v}'] = _compact_leg(leg, entry_mode=ev['entry_mode'], waypoints=entry_wps)

    covered_count = sum(1 for e in eggs_out.values() if e['entry_mode'] == 'corridor_entry')
    unrouted = [sid for sid, e in eggs_out.items() if not e['tp_legs']]
    return dict(
        map_id=map_id,
        units_per_meter=round(float(terrain.units), 6),
        mesh_baked=terrain.nav is not None,
        egg_count=len(eggs_out),
        direct_drop_count=len(eggs_out) - covered_count,
        corridor_entry_count=covered_count,
        unrouted_count=len(unrouted),
        unrouted=unrouted,
        zone_count=len(zone_members),
        edge_count=len(edges),
        zones=zone_members,
        eggs=eggs_out,
        edges=edges,
    )


def bake_all_maps(data_root: Path, map_ids: tuple[str, ...] = ('sprout_valley', 'felis')) -> dict:
    data_root = Path(data_root)
    maps = {mid: bake_map_routes(data_root, mid) for mid in map_ids}
    doc = dict(
        schema_version=1,
        generated_at=int(time.time()),
        maps=maps,
    )
    out_path = data_root / BAKED_REL_PATH
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_text(json.dumps(doc, ensure_ascii=False, separators=(',', ':')), encoding='utf-8')
    _BAKED_CACHE.clear()
    return doc


def load_baked_routes(root: Path, map_id: str) -> dict | None:
    p = Path(root) / BAKED_REL_PATH
    key = (str(p.resolve()), str(map_id))
    try:
        st = p.stat()
        sig = (st.st_size, st.st_mtime_ns)
    except OSError:
        _BAKED_CACHE.pop(key, None)
        return None
    cached = _BAKED_CACHE.get(key)
    if cached is not None and cached[0] == sig:
        return cached[1]
    try:
        doc = json.loads(p.read_text(encoding='utf-8'))
        data = doc.get('maps', {}).get(map_id) if isinstance(doc, dict) else None
    except (OSError, ValueError, TypeError):
        data = None
    _BAKED_CACHE[key] = (sig, data)
    return data
