"""Validated user-authored routes shared by the offline viewer and navigation.

Only explicit saves write the store. Corrupt/unknown schemas are never replaced.
"""
from __future__ import annotations

import json
import math
import os
import re
import sys
import tempfile
import threading
from copy import deepcopy
from dataclasses import dataclass
from pathlib import Path

from src.map.daily_patrol import map_identity, segment_allowed

DEFAULT_PATH = Path(__file__).resolve().parents[2] / 'special_kibo_outputs/patrol_routes.json'
#: 出厂默认航线：弗利斯 201-212、新芽谷地 101-112（用户语义：默认 12+12 条，
#: 不可删除；可原位编辑保存，重置时从基线还原）。
DEFAULT_ROUTE_IDS = frozenset(
    [str(n) for n in range(201, 213)] + [str(n) for n in range(101, 113)])
_BASELINE_PATH = DEFAULT_PATH.with_name('patrol_routes_baseline.json')
MAX_ROUTE_DOCUMENT_BYTES = 512 * 1024
_LOCK = threading.RLock()
# list_routes 校验结果按（文件版本, 地图对象）缓存：实时地图每秒轮询，逐条航线对 384 顶点边界
# 校验约 1.6 秒纯 Python，会抢 GIL 把巡航控制环拖过 1.8 秒看门狗。本进程写入时整体清空。
_LISTED = {}
_ID = re.compile(r'^[A-Za-z0-9_-]{1,80}$')


class RouteError(ValueError):
    """校验失败保持原异常文字，并附加可定位的安全结构化信息。"""
    def __init__(self, message, *, issues=None):
        super().__init__(message)
        self.issues = issues or [{'code': 'route_invalid', 'message': str(message)}]



@dataclass(frozen=True)
class RouteWaypoint:
    """Arrival action metadata, not an absolute height or an immediate input.

    After reaching this waypoint, before flying the NEXT leg: positive seconds
    hold Space (ascent), negative seconds hold Ctrl (descent), zero does nothing.
    ``ground_arrival`` marks the leg ARRIVING at this waypoint as ground travel
    (陆行)：the character walks it without taking off (multiplayer zones such as
    Felis City forbid flight); takeoff happens only when the NEXT leg is a
    flight leg. The defaulted fields are appended to preserve legacy positional
    constructors; schema-1 routes without them remain valid and require no
    on-disk migration.
    """
    waypoint_id: str
    x: float
    y: float
    name: str = ''
    must_reach: bool = False
    altitude_seconds: float = 0.0
    ground_arrival: bool = False
    #: 陆行段（ground_arrival）开始前若仍在飞：按 T 退出飞行后等多少秒落地。默认 0。
    landing_seconds: float = 0.0


#: 落地等待上限（秒）。
LANDING_SECONDS_MAX = 10.0


@dataclass(frozen=True)
class PatrolRoute:
    route_id: str
    name: str
    waypoints: tuple[RouteWaypoint, ...]

    @property
    def positions(self):
        return [(p.x, p.y) for p in self.waypoints]

    def to_dict(self):
        return {'id': self.route_id, 'name': self.name, 'waypoints': [
            {'id': p.waypoint_id, 'x': p.x, 'y': p.y, 'name': p.name,
             'must_reach': p.must_reach, 'altitude_seconds': p.altitude_seconds,
             'ground_arrival': p.ground_arrival, 'landing_seconds': p.landing_seconds}
            for p in self.waypoints]}


def _text(value, identifier=False):
    if not isinstance(value, str) or len(value) > 160 or (identifier and not _ID.fullmatch(value)):
        raise RouteError('航线名称或 ID 无效')
    return value


def validate_route(data, world_map=None):
    def fail(message, code, explanation, **context):
        raise RouteError(message, issues=[{'code': code, 'message': explanation, **context}])
    if not isinstance(data, dict):
        fail('Route must be an object', 'route_type', '航线必须是对象。')
    try:
        identity = _text(data.get('id'), True)
    except RouteError:
        fail('航线名称或 ID 无效', 'route_id', '航线ID无效。', field='id')
    try:
        name = _text(data.get('name', ''))
    except RouteError:
        fail('航线名称或 ID 无效', 'route_name', '航线名称须为160字以内的文本。', field='name')
    points = data.get('waypoints')
    if not isinstance(points, list) or not 2 <= len(points) <= 2048:
        fail('Route requires 2–2048 waypoints', 'waypoint_count', '航线需要2～2048个航点。', field='waypoints')
    result, ids = [], set()
    for index, p in enumerate(points):
        context = {'waypoint_index': index}
        if not isinstance(p, dict):
            fail('Invalid waypoint', 'waypoint_type', f'第{index+1}个航点必须是对象。', **context)
        try:
            pid = _text(p.get('id'), True)
        except RouteError:
            fail('航线名称或 ID 无效', 'waypoint_id', f'第{index+1}个航点的ID无效。', field='id', **context)
        context['waypoint_id'] = pid
        if pid in ids:
            fail('Duplicate waypoint ID', 'duplicate_waypoint_id', f'第{index+1}个航点的ID与前面的航点重复。', field='id', **context)
        ids.add(pid)
        for key in ('x', 'y'):
            if isinstance(p.get(key), bool) or not isinstance(p.get(key), (int, float)) or not -1e12 <= p[key] <= 1e12 or not math.isfinite(p[key]):
                fail('Coordinates must be finite numbers', 'coordinate_range', f'第{index+1}个航点的{key.upper()}须为绝对值不超过10¹²的有限数。', field=key, **context)
        must_reach = p.get('must_reach', False)
        if must_reach is None:
            must_reach = False
        if not isinstance(must_reach, bool):
            fail('must_reach must be a boolean', 'must_reach_type', f'第{index+1}个航点的必达标记须为布尔值。', field='must_reach', **context)
        altitude_seconds = p.get('altitude_seconds', 0.0)
        if (isinstance(altitude_seconds, bool) or not isinstance(altitude_seconds, (int, float))
                or not -15 <= altitude_seconds <= 15 or not math.isfinite(altitude_seconds)):
            fail('altitude_seconds must be a finite number in [-15, 15] seconds (not boolean)', 'altitude_range', f'第{index+1}个航点的升降秒数须在−15～15之间。', field='altitude_seconds', **context)
        ground_arrival = p.get('ground_arrival', False)
        if ground_arrival is None:
            ground_arrival = False
        if not isinstance(ground_arrival, bool):
            fail('ground_arrival must be a boolean', 'ground_arrival_type', f'第{index+1}个航点的到达方式标记须为布尔值。', field='ground_arrival', **context)
        landing_seconds = p.get('landing_seconds', 0.0)
        if landing_seconds is None:
            landing_seconds = 0.0
        if (isinstance(landing_seconds, bool) or not isinstance(landing_seconds, (int, float))
                or not math.isfinite(landing_seconds) or not 0 <= landing_seconds <= LANDING_SECONDS_MAX):
            fail(f'landing_seconds must be a finite number in [0, {LANDING_SECONDS_MAX:g}] seconds',
                 'landing_range', f'第{index+1}个航点的落地等待须在0～{LANDING_SECONDS_MAX:g}秒之间。',
                 field='landing_seconds', **context)
        try:
            point_name = _text(p.get('name', ''))
        except RouteError:
            fail('航线名称或 ID 无效', 'waypoint_name', f'第{index+1}个航点的名称须为160字以内的文本。', field='name', **context)
        result.append(RouteWaypoint(pid, float(p['x']), float(p['y']), point_name, must_reach, float(altitude_seconds),
                                    ground_arrival, float(landing_seconds)))
    route = PatrolRoute(identity, name, tuple(result))
    if world_map is not None:
        for index, (a, b) in enumerate(zip(route.positions, route.positions[1:])):
            if not segment_allowed(a, b, world_map):
                fail('路线越过地图边界或禁区；请增加绕行航点', 'segment_outside', f'第{index+1}段（航点{index+1}到{index+2}）越过边界或禁区。',
                     segment_index=index, waypoint_index=index+1, waypoint_id=result[index+1].waypoint_id,
                     start_waypoint_id=result[index].waypoint_id, end_waypoint_id=result[index+1].waypoint_id)
    return route


def parse_route_document(data, map_id, world_map=None):
    """读取旧 Qt 版导出的 schema-1 文档或裸航线，返回已校验的草稿。"""
    if not isinstance(data, dict):
        raise RouteError('路线 JSON 必须是对象。')
    raw = data
    if 'schema_version' in data or 'route' in data:
        if type(data.get('schema_version')) is not int or data['schema_version'] != 1:
            raise RouteError('仅支持 schema_version 1。')
        if data.get('map_id') != map_id:
            raise RouteError('map_id 必须与当前地图相同。')
        raw = data.get('route')
    if not isinstance(raw, dict):
        raise RouteError('route 必须是航线对象。')
    # 旧版导入允许这些可选字段为 null；只规范化副本，不改调用方数据。
    normalized = dict(raw)
    if normalized.get('name') is None:
        normalized['name'] = ''
    if isinstance(raw.get('waypoints'), list):
        normalized['waypoints'] = []
        for point in raw['waypoints']:
            if isinstance(point, dict):
                point = dict(point)
                for key, default in (('name', ''), ('must_reach', False),
                                     ('altitude_seconds', 0.0), ('ground_arrival', False),
                                     ('landing_seconds', 0.0)):
                    if point.get(key) is None:
                        point[key] = default
            normalized['waypoints'].append(point)
    return validate_route(normalized, world_map).to_dict()


def _route_source(path):
    """用户库优先；全新目录只读回退基线，不创建或覆盖用户文件。"""
    if path.exists():
        return path
    local = path.with_name('patrol_routes_baseline.json')
    if local.is_file():
        return local
    if getattr(sys, 'frozen', False):
        bundled = Path(sys._MEIPASS) / 'special_kibo_outputs/patrol_routes_baseline.json'
        if bundled.is_file():
            return bundled
    return path


def _read(path):
    path = _route_source(path)
    if not path.exists():
        return {'schema_version': 1, 'maps': {}}
    try:
        if path.stat().st_size > 16 * 1024 * 1024:
            raise RouteError('航线库文件过大')
        data = json.loads(path.read_text(encoding='utf-8'))
        if not isinstance(data, dict) or type(data.get('schema_version')) is not int or data.get('schema_version') != 1 or not isinstance(data.get('maps'), dict):
            raise RouteError('不支持的航线数据结构')
        for key, state in data['maps'].items():
            if not isinstance(key, str) or not isinstance(state, dict) or not isinstance(state.get('routes'), dict):
                raise RouteError('地图航线状态无效')
            for rid, raw in state['routes'].items():
                if validate_route(raw).route_id != rid:
                    raise RouteError('航线 ID 与记录不一致')
            active = state.get('active_route_id')
            if active is not None and active not in state['routes']:
                raise RouteError('当前激活的航线不存在')
        return data
    except (OSError, ValueError, TypeError) as exc:
        raise RouteError(f'无法读取航线库：{exc}') from exc


def _write(path, data):
    _LISTED.clear()
    payload = json.dumps(data, ensure_ascii=False, indent=2, allow_nan=False)
    if len(payload.encode('utf-8')) > 16 * 1024 * 1024:
        raise RouteError('航线库文件过大')
    path.parent.mkdir(parents=True, exist_ok=True)
    name = None
    try:
        with tempfile.NamedTemporaryFile(mode='w', encoding='utf-8', dir=path.parent, delete=False) as handle:
            name = handle.name
            handle.write(payload)
            handle.flush()
            os.fsync(handle.fileno())
        os.replace(name, path)
    finally:
        if name and os.path.exists(name):
            os.unlink(name)


def list_routes(world_map, path=None):
    target = Path(path or DEFAULT_PATH)
    with _LOCK:
        source = _route_source(target)
        try:
            stat = source.stat()
            version = (str(source.absolute()), stat.st_mtime_ns, stat.st_size, stat.st_ctime_ns, stat.st_ino)
        except FileNotFoundError:
            version = None
        key = (str(target.absolute()), id(world_map))
        cached = _LISTED.get(key)
        if cached is not None and cached[0] == version and cached[1] is world_map:
            return deepcopy(cached[2])
        state = _read(target)['maps'].get(map_identity(world_map), {})
        result = {'active_route_id': state.get('active_route_id'), 'routes': [
            {**validate_route(raw, world_map).to_dict(),
             'is_default': raw.get('id') in DEFAULT_ROUTE_IDS}
            for raw in state.get('routes', {}).values()]}
        if len(_LISTED) >= 16:
            _LISTED.clear()
        _LISTED[key] = (version, world_map, result)  # 持有地图对象，防止 id 复用
        return deepcopy(result)


def load_active_route(world_map, path=None):
    state = list_routes(world_map, path)
    return next((validate_route(r, world_map) for r in state['routes'] if r['id'] == state['active_route_id']), None)


def save_route(world_map, route, *, activate=True, path=None):
    parsed = validate_route(route, world_map)
    target = Path(path or DEFAULT_PATH)
    with _LOCK:
        data = _read(target)
        state = data['maps'].setdefault(map_identity(world_map), {'active_route_id': None, 'routes': {}})
        if parsed.route_id not in state['routes'] and len(state['routes']) >= 100:
            raise RouteError('每张地图最多 100 条航线')
        state['routes'][parsed.route_id] = parsed.to_dict()
        if activate:
            state['active_route_id'] = parsed.route_id
        _write(target, data)
    return parsed


def set_active_route(world_map, route_id, path=None):
    target = Path(path or DEFAULT_PATH)
    with _LOCK:
        data = _read(target)
        state = data['maps'].setdefault(map_identity(world_map), {'active_route_id': None, 'routes': {}})
        if route_id is not None:
            if route_id not in state['routes']:
                raise RouteError('未知的航线 ID')
            validate_route(state['routes'][route_id], world_map)
        state['active_route_id'] = route_id
        _write(target, data)


def baseline_path(path=None):
    """Baseline lives beside the store; the viewer builds it, this module reads it."""
    return Path(path or DEFAULT_PATH).with_name('patrol_routes_baseline.json')


def _baseline_routes(path=None):
    baseline = baseline_path(path)
    if not baseline.exists():
        raise RouteError('默认航线基线不存在；无法重置')
    data = json.loads(baseline.read_text(encoding='utf-8'))
    if not isinstance(data, dict) or data.get('schema_version') != 1 or not isinstance(data.get('maps'), dict):
        raise RouteError('不支持的航线基线数据结构')
    return {mid: (state.get('routes') or {}) for mid, state in data['maps'].items()
            if isinstance(state, dict)}


def reset_route(world_map, route_id, path=None):
    """Restore one default route from the baseline; user routes have no baseline."""
    if route_id not in DEFAULT_ROUTE_IDS:
        raise RouteError('只有默认航线（201-212 / 101-112）可以重置')
    target = Path(path or DEFAULT_PATH)
    raw = _baseline_routes(path).get(map_identity(world_map), {}).get(route_id)
    if not isinstance(raw, dict):
        raise RouteError(f'基线中没有 {map_identity(world_map)} 的 {route_id} 航线')
    parsed = validate_route({**raw, 'id': route_id}, world_map)
    with _LOCK:
        data = _read(target)
        state = data['maps'].setdefault(map_identity(world_map), {'active_route_id': None, 'routes': {}})
        state['routes'][route_id] = parsed.to_dict()
        _write(target, data)
    return parsed


def reset_default_routes(world_map, path=None):
    """Restore every default route of this map from the baseline; customs untouched.

    每张图只要求基线覆盖**本图**的默认 ID（felis=201-212，sprout=101-112），
    不拿另一张图的默认集合来校验。
    """
    mid = map_identity(world_map)
    baseline = _baseline_routes(path).get(mid, {})
    baseline = {rid: raw for rid, raw in baseline.items() if rid in DEFAULT_ROUTE_IDS}
    if not baseline:
        raise RouteError(f'基线中没有 {mid} 的默认航线；无法重置')
    restored = {}
    with _LOCK:
        target = Path(path or DEFAULT_PATH)
        data = _read(target)
        state = data['maps'].setdefault(mid, {'active_route_id': None, 'routes': {}})
        for route_id in sorted(baseline):
            parsed = validate_route({**baseline[route_id], 'id': route_id}, world_map)
            state['routes'][route_id] = parsed.to_dict()
            restored[route_id] = parsed
        _write(target, data)
    return restored


def delete_route(world_map, route_id, path=None):
    """Delete a user route; the factory defaults are protected and never deleted."""
    if route_id in DEFAULT_ROUTE_IDS:
        raise RouteError('默认航线（201-212 / 101-112）不可删除；如需还原请用“重置为默认”')
    target = Path(path or DEFAULT_PATH)
    with _LOCK:
        data = _read(target)
        state = data['maps'].setdefault(map_identity(world_map), {'active_route_id': None, 'routes': {}})
        if route_id not in state['routes']:
            raise RouteError('未知的航线 ID')
        del state['routes'][route_id]
        if state.get('active_route_id') == route_id:
            state['active_route_id'] = None
        _write(target, data)
