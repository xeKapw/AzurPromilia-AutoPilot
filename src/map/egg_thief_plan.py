"""Read-only, CPU-only straight flight planning for the egg thief service."""
from __future__ import annotations

import base64
from copy import deepcopy
import hashlib
import json
import math
from pathlib import Path
import struct

from src.map.geometry import point_in_polygon
from src.map.terrain import load_terrain_heightmap, resolve_map_units_per_meter, sample_terrain_map
from src.autopilot.terrain_altitude import (
    TAKEOFF_BASE_AGL,
    TerrainAltitudeLoop,
    vertical_delta_m,
    vertical_seconds_for_delta,
)

SUPPORTED_MAP = 'sprout_valley'
SUPPORTED_MAPS = ('sprout_valley', 'felis')
MAP_SCENE_IDS = {'sprout_valley': 100, 'felis': 101}
DEFAULT_TELEPORT_SECONDS = 15.0
DEFAULT_FLIGHT_MPS = 12.0
SAMPLE_SPACING_M = 6.0
CORRIDOR_M = 6.0


class EggThiefPlanError(ValueError):
    def __init__(self, reason, detail=''):
        self.reason_code = str(reason)
        self.detail = str(detail)
        super().__init__(self.reason_code + (': ' + self.detail if detail else ''))


def finite(value):
    return isinstance(value, (int, float)) and not isinstance(value, bool) and math.isfinite(value)


def xy(value):
    if isinstance(value, (list, tuple)) and len(value) == 2 and all(finite(v) for v in value):
        return [float(v) for v in value]
    return None


def field(obj, key, default=None):
    return obj.get(key, default) if isinstance(obj, dict) else getattr(obj, key, default)


def map_id_of(world):
    mid = field(world, 'map_id') or field(world, 'id')
    if not mid:
        from src.map.daily_patrol import map_identity
        mid = map_identity(world)
    if mid not in SUPPORTED_MAPS:
        raise EggThiefPlanError('unsupported_map', str(mid))
    return mid


def digest(value):
    try:
        raw = json.dumps(value, sort_keys=True, ensure_ascii=False, allow_nan=False,
                         separators=(',', ':')).encode('utf-8')
    except (ValueError, TypeError) as exc:
        raise EggThiefPlanError('invalid_json_value') from exc
    return hashlib.sha256(raw).hexdigest()


def config_snapshot(config=None):
    if config is not None and not isinstance(config, dict):
        raise EggThiefPlanError('invalid_config')
    result = deepcopy(config or {})
    digest(result)  # Includes caller revision fields, including __egg_thief_map_revision.
    return result


def map_revision(root, world):
    """Geometry plus source file identity; no runtime config or user records are read."""
    root = Path(root)
    mid = map_id_of(world)
    files = [root / 'assets/map/official_tables/map_scale_and_tp.json',
             root / 'assets/map/official_tables/terrain_heightmaps.json',
             root / 'assets/map/elevation' / f'{mid}.json',
             root / 'assets/map/official_tables/egg_thief_baked_routes.json']
    nav_dir = root / 'assets/map/nav_exp'
    if nav_dir.is_dir():
        files.extend(sorted(p for p in nav_dir.iterdir() if p.is_file()
                            and p.suffix in ('.apnav', '.npz', '.json')
                            and not p.name.startswith('stuck_memory')))
    if field(world, 'source_path'):
        files.append(Path(field(world, 'source_path')))
    identities = []
    for path in files:
        try:
            stat = path.stat()
            identities.append([str(path), stat.st_size, stat.st_mtime_ns])
        except FileNotFoundError:
            identities.append([str(path), None])
    return digest(dict(map_id=mid, boundary=field(world, 'boundary'), holes=field(world, 'holes', []),
                       revision=field(world, 'revision'), files=identities))


def load_teleports(root, map_id):
    """Never substitute map icon coordinates for the actual landing coordinates."""
    path = Path(root) / 'assets/map/official_tables/map_scale_and_tp.json'
    try:
        document = json.loads(path.read_text(encoding='utf-8'))
        data = document['maps'][map_id]
    except (OSError, ValueError, KeyError, TypeError) as exc:
        raise EggThiefPlanError('teleport_table_missing_or_invalid') from exc
    result = []
    seen = set()
    for key, kind in (('teleports', 'teleport'), ('boss_teleports', 'boss')):
        for row in data.get(key, []):
            if not isinstance(row, dict) or row.get('cross_map') or row.get('can_teleport') is False:
                continue
            if row.get('target_city_id', data.get('city_id')) != data.get('city_id'):
                continue
            icon = xy([row.get('icon_map_x'), row.get('icon_map_y')])
            landing = xy([row.get('landing_map_x'), row.get('landing_map_y')])
            altitude = row.get('landing_world_y_alt')
            if not icon or not landing or not finite(altitude) or row.get('mark_id') is None:
                continue
            identity = f'{kind}:{row["mark_id"]}'
            if identity in seen:
                raise EggThiefPlanError('duplicate_teleport_id', identity)
            seen.add(identity)
            result.append(dict(id=identity, mark_id=row['mark_id'], kind=kind,
                label=str(row.get('name') or identity), position=icon, landing_position=landing,
                landing_z=float(altitude), landing_yaw_deg=row.get('landing_yaw_deg'),
                departure_ref=dict(map_id=map_id, kind=kind, x=icon[0], y=icon[1])))
    return result


def _cross(a, b, c):
    return (b[0] - a[0]) * (c[1] - a[1]) - (b[1] - a[1]) * (c[0] - a[0])


def _touches(a, b, c, d):
    c1, c2, c3, c4 = _cross(a, b, c), _cross(a, b, d), _cross(c, d, a), _cross(c, d, b)
    if c1 * c2 < 0 and c3 * c4 < 0:
        return True
    for value, p, q, r in ((c1, a, b, c), (c2, a, b, d), (c3, c, d, a), (c4, c, d, b)):
        if abs(value) < 1e-9 and min(p[0], q[0]) <= r[0] <= max(p[0], q[0]) and min(p[1], q[1]) <= r[1] <= max(p[1], q[1]):
            return True
    return False


def _polygon(value):
    if not isinstance(value, (list, tuple)) or len(value) < 3 or any(xy(p) is None for p in value):
        raise EggThiefPlanError('invalid_boundary')
    return [xy(p) for p in value]


class FlightTerrain:
    """Validate raw coverage before calling the existing clipping samplers.

    No navigation failure memory or flight control method is ever invoked here.
    The base terrain is mandatory, even when a fused elevation or mesh exists.
    """
    def __init__(self, root, map_id, config=None):
        self.root = Path(root)
        self.map_id = map_id
        self.config = config_snapshot(config)
        self.units = resolve_map_units_per_meter(map_id, self.root)
        self.terrain = load_terrain_heightmap(self.root, map_id)
        if self.terrain is None:
            raise EggThiefPlanError('terrain_missing')
        self.terrain = dict(self.terrain)
        try:
            self.raw = base64.b64decode(self.terrain['d'], validate=True)
            self.w, self.h = int(self.terrain['w']), int(self.terrain['h'])
            self.cell = float(self.terrain['cell'])
            self.scale = float(self.terrain['scale'])
            if (self.w < 2 or self.h < 2 or self.cell <= 0 or self.scale <= 0
                    or not all(finite(self.terrain[k]) for k in ('x0', 'z0', 'min', 'step', 'ox', 'oz', 'cell', 'scale'))
                    or len(self.raw) != self.w * self.h * (2 if self.terrain.get('u16') else 1)):
                raise ValueError('bad terrain dimensions')
        except (ValueError, TypeError, KeyError) as exc:
            raise EggThiefPlanError('terrain_invalid') from exc
        # Existing terrain caches use only map id and dimensions, so isolate this snapshot.
        self.terrain['map_id'] = 'egg_thief:' + hashlib.sha256(self.raw).hexdigest()
        self.loop = TerrainAltitudeLoop(None, None)
        self.nav = None
        nav_dir = self.root / 'assets/map/nav_exp'
        sid = MAP_SCENE_IDS.get(map_id)
        has_mesh = sid is not None and any((nav_dir / name).is_file() for name in (f'nav_{sid}.apnav', f'nav_mesh_{sid}.npz'))
        if has_mesh:
            from src.map.nav_astar import get_nav_astar
            self.nav = get_nav_astar(self.root, map_id)
            if self.nav is None:
                raise EggThiefPlanError('nav_unavailable')
            if Path(self.nav.root).resolve() != self.root.resolve():
                raise EggThiefPlanError('nav_root_mismatch')
            self.loop._nav = self.nav
        self.warnings = []
        self.ceiling_z = None
        self.ceiling_source = None
        settings = self.config.get('egg_thief', self.config)
        if not isinstance(settings, dict):
            raise EggThiefPlanError('invalid_config')
        for key in ('ceiling_z', 'max_altitude_z'):
            if settings.get(key) is not None:
                if not finite(settings[key]):
                    raise EggThiefPlanError('invalid_ceiling')
                self.ceiling_z = float(settings[key]) if self.ceiling_z is None else min(self.ceiling_z, float(settings[key]))
                self.ceiling_source = 'config'
        p = self.root / 'assets/map/elevation' / f'{map_id}.json'
        if p.is_file():
            try:
                elevation = json.loads(p.read_text(encoding='utf-8'))
            except (ValueError, OSError) as exc:
                raise EggThiefPlanError('elevation_invalid') from exc
            ceiling, alt_max = elevation.get('ceiling_z'), elevation.get('alt_max')
            if finite(ceiling):
                if finite(alt_max) and ceiling < alt_max:
                    self.warnings.append('ceiling_below_terrain_max')
                if self.ceiling_z is None or ceiling < self.ceiling_z:
                    self.ceiling_z = float(ceiling)
                    self.ceiling_source = 'elevation'

    def ground(self, position):
        x, y = position
        t = self.terrain
        c = (x / self.scale + t['ox'] - t['x0']) / self.cell
        r = (y / self.scale + t['oz'] - t['z0']) / self.cell
        if not (0 <= c <= self.w - 1 and 0 <= r <= self.h - 1):
            raise EggThiefPlanError('terrain_out_of_coverage')
        c0, r0 = min(self.w - 2, int(c)), min(self.h - 2, int(r))
        for cc in (c0, c0 + 1):
            for rr in (r0, r0 + 1):
                index = cc * self.h + rr
                value = struct.unpack_from('<H', self.raw, 2 * index)[0] if t.get('u16') else self.raw[index]
                if value == t.get('nodata') or (t.get('u16') and value == 65535):
                    raise EggThiefPlanError('terrain_hole')
        value = sample_terrain_map(t, x, y)
        if not finite(value) or not -10000 < value < 10000:
            raise EggThiefPlanError('terrain_invalid_sample')
        return float(value)

    def _corridor_ground(self, position):
        # Bound the whole square corridor, including its sides and corners. For
        # bilinear terrain, grid-line intersections also capture interior ridges.
        radius = CORRIDOR_M * self.units
        low = [value - radius for value in position]
        high = [value + radius for value in position]
        self.ground(low)
        self.ground(high)  # Reject coverage before any sampler can clip an edge.
        axes = []
        for value, lo, hi, origin, offset in zip(position, low, high,
                (self.terrain['x0'], self.terrain['z0']), (self.terrain['ox'], self.terrain['oz'])):
            first = math.ceil((lo / self.scale + offset - origin) / self.cell)
            last = math.floor((hi / self.scale + offset - origin) / self.cell)
            axes.append([lo, value, hi, *((i * self.cell + origin - offset) * self.scale
                                        for i in range(first, last + 1))])
        return max(self.ground((x, y)) for x in axes[0] for y in axes[1])

    def sample(self, position):
        """Return known height bounds and an independent mesh-completeness flag."""
        ground = self._corridor_ground(position)
        if self.nav is None:
            return ground, None, False
        nav = self.nav
        c = (position[0] / nav.scale + nav.ox - nav.xmin) / nav.cell
        r = (position[1] / nav.scale + nav.oz - nav.zmin) / nav.cell
        rad = CORRIDOR_M * self.units / nav.scale / nav.cell
        c0, c1 = math.floor(c - rad), math.ceil(c + rad)
        r0, r1 = math.floor(r - rad), math.ceil(r + rad)
        complete = 0 <= c0 <= c1 < nav.gw and 0 <= r0 <= r1 < nav.gw
        mesh_ground, known_obstacle = ground, None
        obstacle_grid = getattr(nav, 'air_obs_h', None)
        has_air_obs = obstacle_grid is not None and obstacle_grid is not getattr(nav, 'obs_h', None)
        if obstacle_grid is None:
            obstacle_grid = nav.obs_h
        walls = getattr(nav, 'air_wall_mask', None)
        # Missing cells do not erase independent known terrain, towers or walls.
        for ri in range(max(0, r0), min(nav.gw, r1 + 1)):
            for ci in range(max(0, c0), min(nav.gw, c1 + 1)):
                if walls is not None and walls[ri, ci]:
                    raise EggThiefPlanError('airwall')
                g, obstacle = float(nav.ground_h[ri, ci]), float(obstacle_grid[ri, ci])
                ground_valid = math.isfinite(g) and g > -1e8
                if ground_valid:
                    mesh_ground = max(mesh_ground, g)
                if math.isfinite(obstacle) and obstacle > -1e8:
                    known_obstacle = obstacle if known_obstacle is None else max(known_obstacle, obstacle)
                if has_air_obs:
                    # 实测 3D 空中网格（air_obs_h）已覆盖山体/岩石/树冠/建筑顶高，
                    # 地面不可行走格（tag_grid==255 / ground_h==-1e9）不代表空中网格缺失。
                    if not math.isfinite(obstacle):
                        complete = False
                elif not ground_valid or int(nav.tag_grid[ri, ci]) == 255 or not math.isfinite(obstacle):
                    complete = False
        if complete:
            obstacle, near_wall = self.loop.obstacle_top_z(tuple(position), corridor_m=CORRIDOR_M)
            if near_wall:
                raise EggThiefPlanError('airwall')
            if not finite(obstacle):
                raise EggThiefPlanError('nav_invalid_obstacle')
            known_obstacle = float(obstacle) if known_obstacle is None else max(known_obstacle, float(obstacle))
        return mesh_ground, known_obstacle, complete


def _geometry_check(world, a, b):
    boundary = _polygon(field(world, 'boundary'))
    holes = [_polygon(p) for p in field(world, 'holes', [])]
    if not point_in_polygon(tuple(a), boundary) or not point_in_polygon(tuple(b), boundary):
        raise EggThiefPlanError('outside_boundary')
    for c, d in zip(boundary, boundary[1:] + boundary[:1]):
        if _touches(a, b, c, d):
            raise EggThiefPlanError('boundary_crossing')
    for hole in holes:
        if point_in_polygon(tuple(a), hole) or point_in_polygon(tuple(b), hole) or any(
                _touches(a, b, c, d) for c, d in zip(hole, hole[1:] + hole[:1])):
            raise EggThiefPlanError('hole_crossing')


def _positive_setting(settings, key, default):
    value = settings.get(key, default)
    if not finite(value) or value <= 0:
        raise EggThiefPlanError('invalid_config', key)
    return float(value)


def _align_teleports_to_world(teleports, world):
    """Snap official teleport departure_ref coordinates to exact world catalog entries.

    Official tables store icon_map_x/y rounded slightly differently (0.01-0.06 units)
    from the map catalog, which causes DepartureRef.resolve(world) to reject valid TPs.
    """
    w_tps = field(world, 'teleports') or ()
    w_boss = field(world, 'bosses') or ()
    if not w_tps and not w_boss:
        return teleports
    aligned = []
    for tp in teleports:
        ref = tp.get('departure_ref')
        if not isinstance(ref, dict):
            aligned.append(tp)
            continue
        pool = w_tps if ref.get('kind') == 'teleport' else w_boss
        best, best_d = None, math.inf
        rx, ry = float(ref['x']), float(ref['y'])
        for entry in pool:
            ex = entry.get('x') if isinstance(entry, dict) else getattr(entry, 'x', None)
            ey = entry.get('y') if isinstance(entry, dict) else getattr(entry, 'y', None)
            if not (finite(ex) and finite(ey)):
                continue
            d = math.hypot(float(ex) - rx, float(ey) - ry)
            if d < best_d:
                best, best_d = (float(ex), float(ey)), d
        if best is not None and best_d <= 2.0:
            item = deepcopy(tp)
            item['departure_ref'] = dict(ref, x=best[0], y=best[1])
            aligned.append(item)
    return aligned


def build_leg(world, target, departure, terrain, *, config=None, teleport=None):
    settings = (config or {}).get('egg_thief', config or {})
    speed = _positive_setting(settings, 'flight_speed_mps', DEFAULT_FLIGHT_MPS)
    tp_seconds = _positive_setting(settings, 'teleport_seconds', DEFAULT_TELEPORT_SECONDS)
    a, b = xy(departure.get('position')), xy(target.get('position'))
    start_z, end_z = departure.get('z'), target.get('z')
    if a is None or b is None or not finite(start_z) or not finite(end_z):
        raise EggThiefPlanError('unreliable_endpoint')
    _geometry_check(world, a, b)
    distance = math.dist(a, b) / terrain.units
    steps = max(1, math.ceil(distance / SAMPLE_SPACING_M))
    max_ground, max_obstacle, mesh_samples = -math.inf, None, 0
    profile = []
    for i in range(steps + 1):
        frac = i / steps
        position = [a[j] + (b[j] - a[j]) * frac for j in (0, 1)]
        ground, obstacle, sample_mesh_complete = terrain.sample(position)
        profile.append((distance * frac, ground, obstacle))
        max_ground = max(max_ground, ground)
        mesh_samples += int(sample_mesh_complete)
        if obstacle is not None:
            max_obstacle = obstacle if max_obstacle is None else max(max_obstacle, obstacle)
    mesh_complete = mesh_samples == steps + 1
    mesh_partial = terrain.nav is not None and not mesh_complete
    # 完整 3D Mesh 覆盖段用实测障碍顶高计算适中巡航高度并允许边飞边调；
    # 无 Mesh 或部分缺失段保留 60m 高空保守裕度且强制原地抬升后再直飞，避免低空边飞边调撞未建模障碍物。
    ground_margin = 20.0 if mesh_complete else 60.0
    obstacle_margin = 12.0 if mesh_complete else 15.0
    warnings = list(terrain.warnings)
    if mesh_partial:
        warnings.append('partial_mesh_using_base_terrain_margin')
    after_takeoff_z = float(start_z) + TAKEOFF_BASE_AGL
    cruise = max(
        max_ground + ground_margin,
        after_takeoff_z,
        float(end_z) + 10.0,
        (max_obstacle + obstacle_margin) if max_obstacle is not None else -math.inf,
    )
    if terrain.ceiling_z is not None and cruise > terrain.ceiling_z:
        raise EggThiefPlanError('ceiling_exceeded', f'required={cruise:.3f}, limit={terrain.ceiling_z:.3f}')
    climb_delta = max(0.0, cruise - after_takeoff_z)
    smooth_climb_s = abs(vertical_seconds_for_delta(climb_delta, 'smooth')) if climb_delta >= 0.5 else 0.0
    # 仅在完整 3D Mesh 覆盖（障碍物高度已知）时启用边飞边调；无/缺 Mesh 段一律原地抬升到安全高空再直飞
    can_smooth = mesh_complete and ((climb_delta < 0.5) or (distance >= max(22.0, smooth_climb_s * speed * 0.55)))
    pop_delta = 0.0
    if can_smooth and climb_delta >= 0.5:
        for d_i, g_i, o_i in profile:
            req_i = max(g_i + 10.0, (o_i + 8.0) if o_i is not None else -math.inf)
            t_avail = d_i / speed
            z_ach = after_takeoff_z + vertical_delta_m(min(smooth_climb_s, t_avail), 'smooth')
            if z_ach < req_i:
                pop_delta = max(pop_delta, req_i - z_ach)
    if can_smooth and pop_delta < climb_delta * 0.75:
        climb_mode = 'smooth'
        pop_climb_s = abs(vertical_seconds_for_delta(pop_delta, 'stop')) if pop_delta >= 0.5 else 0.0
        rem_delta = max(0.0, climb_delta - pop_delta)
        smooth_rem_s = abs(vertical_seconds_for_delta(rem_delta, 'smooth')) if rem_delta >= 0.5 else 0.0
        climb = pop_climb_s
        smooth_climb_out = smooth_rem_s
    else:
        climb_mode = 'stop'
        pop_climb_s = abs(vertical_seconds_for_delta(climb_delta, 'stop')) if climb_delta >= 0.5 else 0.0
        climb = pop_climb_s
        smooth_climb_out = 0.0
    descent = abs(vertical_seconds_for_delta(float(end_z) - cruise, 'stop'))
    flight = distance / speed
    teleport_time = tp_seconds if teleport else 0.0
    return dict(target_id=target['target_id'], mode='teleport' if teleport else 'continue',
        departure=deepcopy(departure), teleport=deepcopy(teleport),
        **{'from': [*a, float(start_z)], 'to': [*b, float(end_z)]}, cruise_z=cruise,
        distance_m=round(distance, 3), estimated_seconds=round(teleport_time + climb + flight + descent, 3),
        time=dict(teleport_seconds=teleport_time, climb_seconds=round(smooth_climb_out if climb_mode == 'smooth' else climb, 3),
            pop_climb_seconds=round(pop_climb_s, 3), climb_mode=climb_mode,
            flight_seconds=flight, descent_seconds=descent),
        clearance=dict(ground_margin_m=ground_margin, obstacle_margin_m=obstacle_margin if terrain.nav is not None else None,
            max_ground_z=max_ground, max_obstacle_z=max_obstacle, min_ground_m=cruise - max_ground,
            min_obstacle_m=cruise - max_obstacle if max_obstacle is not None else None,
            ceiling_z=terrain.ceiling_z, ceiling_source=terrain.ceiling_source),
        coverage=dict(complete=True, samples=steps + 1, spacing_m=distance / steps,
            terrain=True, mesh='partial' if mesh_partial else mesh_complete, mesh_samples=mesh_samples,
            corridor_m=CORRIDOR_M,
            boundary_checked=True, holes_checked=True, warnings=warnings))




def _leg_from_baked(target, departure, baked_leg, *, teleport=None, units=1.0):
    a, b = xy(departure.get('position')), xy(target.get('position'))
    start_z, end_z = float(departure.get('z', 0.0)), float(target.get('z', 0.0))
    cruise = float(baked_leg['cruise_z'])
    dist_m = float(baked_leg['distance_m'])
    est_s = float(baked_leg['estimated_seconds'])
    tp_s = DEFAULT_TELEPORT_SECONDS if teleport else 0.0
    return dict(
        target_id=target['target_id'],
        mode='teleport' if teleport else 'continue',
        departure=deepcopy(departure),
        teleport=deepcopy(teleport),
        **{'from': [*a, start_z], 'to': [*b, end_z]},
        cruise_z=cruise,
        distance_m=round(dist_m, 3),
        estimated_seconds=round(est_s, 3),
        entry_mode=baked_leg.get('entry_mode', 'direct_drop'),
        waypoints=deepcopy(baked_leg.get('waypoints') or []),
        time=dict(
            teleport_seconds=tp_s,
            climb_seconds=float(baked_leg.get('climb_seconds', 0.0)),
            pop_climb_seconds=float(baked_leg.get('pop_climb_seconds', 0.0)),
            climb_mode=baked_leg.get('climb_mode', 'smooth'),
            flight_seconds=float(baked_leg.get('flight_seconds', max(0.1, dist_m / DEFAULT_FLIGHT_MPS))),
            descent_seconds=float(baked_leg.get('descent_seconds', 0.0)),
        ),
        clearance=dict(
            ground_margin_m=20.0,
            obstacle_margin_m=12.0,
            max_ground_z=float(baked_leg.get('max_ground_z', max(start_z, end_z))),
            max_obstacle_z=baked_leg.get('max_obstacle_z'),
            min_ground_m=cruise - float(baked_leg.get('max_ground_z', max(start_z, end_z))),
            min_obstacle_m=(
                cruise - float(baked_leg['max_obstacle_z'])
                if baked_leg.get('max_obstacle_z') is not None else None
            ),
            ceiling_z=None,
            ceiling_source='baked',
        ),
        coverage=dict(
            complete=True,
            samples=0,
            spacing_m=SAMPLE_SPACING_M,
            terrain=True,
            mesh='baked',
            baked=True,
            mesh_samples=0,
            corridor_m=CORRIDOR_M,
            boundary_checked=True,
            holes_checked=True,
            warnings=[],
        ),
    )


def build_egg_thief_plan(root, world, targets, *, config=None):
    """Return O(n) selected legs and TP recovery legs; never persist a pairwise matrix.

    For each target choose its shortest safe TP straight line. The next target is
    greedily selected by estimated execution time, comparing continuation with TP.
    A continuation requires the previous gather to have returned to target z.
    """
    mid = map_id_of(world)
    config = config_snapshot(config)
    try:
        terrain = FlightTerrain(root, mid, config)
        teleports = _align_teleports_to_world(load_teleports(root, mid), world)
        if not teleports:
            raise EggThiefPlanError('no_usable_teleports')
    except EggThiefPlanError as exc:
        return dict(targets=[], legs=[], blocked=[dict(target_id=t['target_id'], site_id=t.get('site_id'),
            reason=exc.reason_code, detail=exc.detail) for t in targets],
            summary=dict(selected_count=len(targets), planned_count=0, blocked_count=len(targets),
                         estimated_seconds=0.0, distance_m=0.0))
    from src.map.egg_thief_baked import load_baked_routes
    baked_map = load_baked_routes(root, mid)
    baked_eggs = (baked_map or {}).get('eggs', {})
    baked_edges = (baked_map or {}).get('edges', {})
    pending, fallback, blocked = {}, {}, []
    for target in targets:
        identity = target['target_id']
        site_id = target.get('site_id')
        b_egg = baked_eggs.get(site_id) if site_id else None
        b_entry_mode = (b_egg or {}).get('entry_mode', 'direct_drop')
        b_waypoints = list((b_egg or {}).get('waypoints') or [])
        failures = []
        # Distance is measured from actual landing, never from map icon.
        ordered = sorted(teleports, key=lambda p: (math.dist(p['landing_position'], target['position']), p['id']))
        for tp in ordered:
            departure = dict(kind='teleport', id=tp['id'], name=tp['label'], position=tp['landing_position'],
                             z=tp['landing_z'], departure_ref=tp['departure_ref'])
            b_tp_leg = (b_egg or {}).get('tp_legs', {}).get(tp['id']) if terrain.nav is None else None
            if b_tp_leg is not None:
                fallback[identity] = _leg_from_baked(target, departure, b_tp_leg, teleport=tp, units=terrain.units)
                pending[identity] = deepcopy(target)
                break
            try:
                leg_t = dict(target, position=b_waypoints[0][:2], z=b_waypoints[0][2]) if b_waypoints else target
                built = build_leg(world, leg_t, departure, terrain, config=config, teleport=tp)
                if b_waypoints:
                    built['to'] = [*xy(target['position']), float(target['z'])]
                    built['entry_mode'] = b_entry_mode
                    built['waypoints'] = deepcopy(b_waypoints)
                fallback[identity] = built
                pending[identity] = deepcopy(target)
                break
            except EggThiefPlanError as exc:
                failures.append(dict(teleport_id=tp['id'], reason=exc.reason_code, detail=exc.detail))
        else:
            blocked.append(dict(target_id=identity, site_id=target.get('site_id'),
                reason=failures[0]['reason'] if failures else 'no_usable_teleports', attempts=failures))
    selected, legs, previous = [], [], None
    while pending:
        best = None
        for identity, target in pending.items():
            chosen = fallback[identity]
            if previous is not None:
                prev_sid = previous.get('site_id')
                cur_sid = target.get('site_id')
                b_edge = baked_edges.get(f'{prev_sid}->{cur_sid}') if (terrain.nav is None and prev_sid and cur_sid) else None
                departure = dict(kind='continue', id=previous['target_id'], name=previous.get('label', ''),
                                 position=previous['position'], z=previous['z'], departure_ref=None)
                if b_edge is not None:
                    continuation = _leg_from_baked(target, departure, b_edge, units=terrain.units)
                    if continuation['estimated_seconds'] < chosen['estimated_seconds']:
                        chosen = continuation
                else:
                    try:
                        b_prev = baked_eggs.get(prev_sid) if prev_sid else None
                        b_cur = baked_eggs.get(cur_sid) if cur_sid else None
                        exit_wps = list((b_prev or {}).get('waypoints') or [])
                        entry_wps = list((b_cur or {}).get('waypoints') or [])
                        dep_use = dict(departure, position=exit_wps[0][:2], z=exit_wps[0][2]) if exit_wps else departure
                        dst_use = dict(target, position=entry_wps[0][:2], z=entry_wps[0][2]) if entry_wps else target
                        continuation = build_leg(world, dst_use, dep_use, terrain, config=config)
                        if exit_wps or entry_wps:
                            continuation['from'] = [*xy(previous['position']), float(previous['z'])]
                            continuation['to'] = [*xy(target['position']), float(target['z'])]
                            continuation['entry_mode'] = (b_cur or {}).get('entry_mode', 'direct_drop')
                            continuation['waypoints'] = deepcopy(exit_wps + entry_wps)
                        if continuation['estimated_seconds'] < chosen['estimated_seconds']:
                            chosen = continuation
                    except EggThiefPlanError:
                        pass
            score = chosen['estimated_seconds'], chosen['distance_m'], identity
            if best is None or score < best[0]:
                best = score, identity, chosen
        _, identity, chosen = best
        previous = pending.pop(identity)
        selected.append(previous)
        leg = deepcopy(chosen)
        leg['fallback_leg'] = deepcopy(fallback.pop(identity))
        legs.append(leg)
    return dict(targets=selected, legs=legs, blocked=blocked,
        summary=dict(selected_count=len(targets), planned_count=len(legs), blocked_count=len(blocked),
            distance_m=round(sum(leg['distance_m'] for leg in legs), 3),
            estimated_seconds=round(sum(leg['estimated_seconds'] for leg in legs), 3),
            units_per_meter=terrain.units, warnings=list(terrain.warnings)))
