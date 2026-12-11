"""基准点位表加载与「可追踪资源点」锚点选择。

跑线前需要从基准点位表里挑一个资源点当 3D 距离锚点：玩家屏幕上会显示到它的
直线距离（米），用来反解 Z（高度）。锚点选择原则——整条线路采样点里落在
距离显示范围（默认 250m）内的比例越高越好；覆盖率相同则取平均距离更小者。

坐标约定
--------
* ``map_x`` / ``map_y``：地图单位，与玩家 XY / 航点同一套（8192 底图像素）。
* ``world_y_alt``：米制海拔（不参与平面距离计算）。
* 距离换算：``d_m = hypot(route_x - map_x, route_y - map_y) / units_per_meter``。

数据来源
--------
``assets/map/official_tables/`` 下三类表合并：

* ``collectibles_<mid>.json``：``items[]``（采集物，category 归一为 ``collectible``）
* ``exploration_points.json``：``maps[mid].{chest,dailyChest,collection,kiboPuzzle,exploreChallenge}[]``
* ``kibo_eggs.json``：``maps[mid].fixed_kibo_eggs[]``（category ``egg``）

任何一张表缺失都不算错误，只跳过该表。
"""
from __future__ import annotations

import json
import math
from dataclasses import dataclass
from pathlib import Path

_PROJECT_ROOT = Path(__file__).resolve().parents[2]
_TABLE_SUBDIR = Path('assets') / 'map' / 'official_tables'

#: exploration_points.json 中参与选点的类别（顺序即合并顺序）。
EXPLORATION_CATEGORIES = ('chest', 'dailyChest', 'collection', 'kiboPuzzle', 'exploreChallenge')
#: collectibles_<mid>.json 的类别归一值（原始「矿石/岩石」等分类不用于选点）。
CATEGORY_COLLECTIBLE = 'collectible'
CATEGORY_EGG = 'egg'

#: 缓存：(根目录, 地图 id) -> (文件签名, 点位元组)。签名含 mtime，文件一变即重载。
_CACHE: dict[tuple[str, str], tuple[tuple, tuple['OfficialPoint', ...]]] = {}


@dataclass(frozen=True)
class OfficialPoint:
    id: int
    name: str
    category: str      # collectible / chest / dailyChest / collection / kiboPuzzle / exploreChallenge / egg
    map_x: float       # 地图单位，与玩家 XY 同一套
    map_y: float
    world_y_alt: float  # 米


@dataclass(frozen=True)
class AnchorChoice:
    point: OfficialPoint
    coverage_ratio: float   # 线路采样点中距离 ≤ max_range_m 的占比
    max_distance_m: float   # 全程最大距离
    mean_distance_m: float


def _finite_float(value) -> float | None:
    try:
        v = float(value)
    except (TypeError, ValueError):
        return None
    return v if math.isfinite(v) else None


def _official_point(item, category: str) -> OfficialPoint | None:
    if not isinstance(item, dict):
        return None
    map_x = _finite_float(item.get('map_x'))
    map_y = _finite_float(item.get('map_y'))
    if map_x is None or map_y is None:
        return None
    try:
        point_id = int(item.get('id') or 0)
    except (TypeError, ValueError):
        point_id = 0
    name = str(item.get('name') or item.get('label') or category)
    alt = _finite_float(item.get('world_y_alt'))
    return OfficialPoint(
        id=point_id,
        name=name,
        category=category,
        map_x=map_x,
        map_y=map_y,
        world_y_alt=alt if alt is not None else math.nan,
    )


def _read_json(path: Path) -> dict | None:
    try:
        doc = json.loads(path.read_text(encoding='utf-8'))
    except (OSError, ValueError):
        return None
    return doc if isinstance(doc, dict) else None


def _rows(doc: dict | None, *keys: str) -> list:
    node = doc
    for key in keys:
        if not isinstance(node, dict):
            return []
        node = node.get(key)
    return node if isinstance(node, list) else []


def _load_collectibles(path: Path) -> list[OfficialPoint]:
    doc = _read_json(path)
    if doc is None:
        return []
    points = []
    for item in _rows(doc, 'items'):
        point = _official_point(item, CATEGORY_COLLECTIBLE)
        if point is not None:
            points.append(point)
    return points


def _load_exploration(path: Path, map_id: str) -> list[OfficialPoint]:
    doc = _read_json(path)
    if doc is None:
        return []
    points = []
    for category in EXPLORATION_CATEGORIES:
        for item in _rows(doc, 'maps', map_id, category):
            point = _official_point(item, category)
            if point is not None:
                points.append(point)
    return points


def _load_eggs(path: Path, map_id: str) -> list[OfficialPoint]:
    doc = _read_json(path)
    if doc is None:
        return []
    points = []
    for item in _rows(doc, 'maps', map_id, 'fixed_kibo_eggs'):
        point = _official_point(item, CATEGORY_EGG)
        if point is not None:
            points.append(point)
    return points


def _signature(path: Path) -> tuple[str, int] | None:
    try:
        st = path.stat()
    except OSError:
        return None
    return (str(path), st.st_mtime_ns)


def load_map_points(mid: str, root: Path | None = None) -> list[OfficialPoint]:
    """读取该地图全部基准点位（采集物 + 探索点 + 奇波蛋三表合并）。

    文件缺失（或内容损坏）时跳过该表而不是抛错；结果按 (根目录, mid, 各表 mtime)
    缓存，文件一改即失效。返回的列表是副本，调用方随意修改不影响缓存。
    """
    map_id = str(mid or '').strip()
    if not map_id:
        return []
    base = Path(root) if root is not None else _PROJECT_ROOT
    table_dir = base / _TABLE_SUBDIR
    collectibles_path = table_dir / f'collectibles_{map_id}.json'
    exploration_path = table_dir / 'exploration_points.json'
    eggs_path = table_dir / 'kibo_eggs.json'

    signature = (_signature(collectibles_path), _signature(exploration_path), _signature(eggs_path))
    cache_key = (str(base), map_id)
    cached = _CACHE.get(cache_key)
    if cached is not None and cached[0] == signature:
        return list(cached[1])

    points = (_load_collectibles(collectibles_path)
              + _load_exploration(exploration_path, map_id)
              + _load_eggs(eggs_path, map_id))
    _CACHE[cache_key] = (signature, tuple(points))
    return list(points)


def _prepare_route(route_xy) -> list[tuple[float, float]]:
    route = []
    for item in () if route_xy is None else route_xy:
        try:
            x, y = float(item[0]), float(item[1])
        except (TypeError, ValueError, IndexError):
            continue
        if math.isfinite(x) and math.isfinite(y):
            route.append((x, y))
    return route


def _select_with_numpy(points: list[OfficialPoint], xs, ys, upm: float, limit: float) -> AnchorChoice:
    import numpy as np  # 仓库既有依赖；延迟导入避免影响仅用加载器的场景

    route_x = np.asarray(xs, dtype=np.float64)
    route_y = np.asarray(ys, dtype=np.float64)
    count = route_x.size
    best: AnchorChoice | None = None
    best_coverage = -1.0
    best_mean = math.inf
    chunk = 512  # 4500 候选 x 数百线路点分块计算，峰值内存可控
    for start in range(0, len(points), chunk):
        segment = points[start:start + chunk]
        point_x = np.asarray([p.map_x for p in segment], dtype=np.float64)
        point_y = np.asarray([p.map_y for p in segment], dtype=np.float64)
        dist = np.hypot(route_x[None, :] - point_x[:, None],
                        route_y[None, :] - point_y[:, None]) / upm
        coverage = (dist <= limit).sum(axis=1) / count
        means = dist.mean(axis=1)
        maxes = dist.max(axis=1)
        for offset, point in enumerate(segment):
            cov = float(coverage[offset])
            mean = float(means[offset])
            if cov > best_coverage or (cov == best_coverage and mean < best_mean):
                best_coverage, best_mean = cov, mean
                best = AnchorChoice(point, cov, float(maxes[offset]), mean)
    return best  # points 非空，循环至少走一次


def _select_pure_python(points: list[OfficialPoint], xs, ys, upm: float, limit: float) -> AnchorChoice:
    count = len(xs)
    best: AnchorChoice | None = None
    best_coverage = -1.0
    best_mean = math.inf
    for point in points:
        distances = [math.hypot(x - point.map_x, y - point.map_y) / upm for x, y in zip(xs, ys)]
        inside = sum(1 for d in distances if d <= limit)
        coverage = inside / count
        mean = sum(distances) / count
        if coverage > best_coverage or (coverage == best_coverage and mean < best_mean):
            best_coverage, best_mean = coverage, mean
            best = AnchorChoice(point, coverage, max(distances), mean)
    return best


def select_track_anchor(points: list[OfficialPoint], route_xy: list[tuple[float, float]],
                        *, units_per_meter: float, max_range_m: float = 250.0) -> AnchorChoice | None:
    """为线路挑覆盖最优的锚点。

    覆盖率 = 线路采样点中水平距离 ≤ ``max_range_m`` 的占比；覆盖率相同时
    取 ``mean_distance_m`` 更小者（再相同则保留点表中靠前的点）。
    空线路 / 空点表返回 ``None``；``units_per_meter`` 非正或非有限时抛 ValueError。
    """
    pts = [] if points is None else list(points)
    route = _prepare_route(route_xy)
    if not pts or not route:
        return None
    upm = _finite_float(units_per_meter)
    if upm is None or upm <= 0:
        raise ValueError(f'units_per_meter 必须是正的有限数：{units_per_meter!r}')
    limit = _finite_float(max_range_m)
    if limit is None or limit < 0:
        raise ValueError(f'max_range_m 必须是非负有限数：{max_range_m!r}')

    xs = [x for x, _ in route]
    ys = [y for _, y in route]
    try:
        import numpy  # noqa: F401
    except Exception:
        return _select_pure_python(pts, xs, ys, upm, limit)
    return _select_with_numpy(pts, xs, ys, upm, limit)


__all__ = [
    'AnchorChoice',
    'CATEGORY_COLLECTIBLE',
    'CATEGORY_EGG',
    'EXPLORATION_CATEGORIES',
    'OfficialPoint',
    'load_map_points',
    'select_track_anchor',
]