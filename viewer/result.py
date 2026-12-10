"""巡航终态的只读轻量投影；不以运行快照、归档列表或文件修改时间推断成功。"""
from __future__ import annotations

from datetime import datetime
import math
import re


_SUCCESS = {'complete', 'full map configured routes complete', 'recovered route complete', "today's spawn sites already visited"}
_STOPPED = {'stopped', 'stopped by user', 'cancelled', 'canceled'}


def _items(value):
    return [item for item in value if isinstance(item, dict)] if isinstance(value, list) else []


# 仅供历史和 HUD 显示；不是恢复或动作授权名单。
_DISPLAY_ARRIVALS = frozenset({
    'tp_departure', 'recorded_departure_action', 'ground_walk', 'minimap_navigation_arrival', 'input_track_fix',
    'minimap_endpoint_confirmed', 'bigmap_confirmed', 'minimap_trusted', 'verified', 'estimated',
    'arc_minimap_pass', 'arc_estimated_pass', 'path_fillet_measured_pass', 'settled_arrival',
})


def _point_id(row):
    return (row.get('point_id') or row.get('waypoint_id') or row.get('id')) if isinstance(row, dict) else None


def published_waypoints(points, rows, route_id, *, allow_legacy=True):
    """按已公开清单映射规划点；只有整列均无 ID 的连续旧格式才能按原序号解释。"""
    if not isinstance(rows, list) or not rows:
        return {}
    legacy = allow_legacy and all(isinstance(row, dict) and _point_id(row) is None and
                 ('cursor' not in row or row['cursor'] == i) for i, row in enumerate(rows))
    indices = {}
    for i, point in enumerate(points):
        pid = _point_id(point)
        if type(pid) in (str, int):
            key = str(pid)
            indices[key] = None if key in indices else i  # 重名的不猜。
    matches = {}
    for i, row in enumerate(rows):
        if (not isinstance(row, dict) or row.get('event') not in (None, 'passed', 'waypoint_passed')
                or (row.get('route_id') is not None and str(row['route_id']) != str(route_id))):
            continue
        pid = _point_id(row)
        if not legacy and type(pid) not in (str, int):
            continue
        index = i if legacy else indices.get(str(pid))
        if index is None or index >= len(points):
            continue
        kind = row.get('kind')
        skipped = row.get('status') == 'skipped' or (isinstance(kind, str) and
                                                     ('skipped' in kind or 'unreachable' in kind))
        if skipped or (isinstance(kind, str) and kind in _DISPLAY_ARRIVALS) or (
                kind is None and (row.get('status') == 'reached' or
                                  (legacy and 'x' in row and 'y' in row and not row.get('status')))):
            matches[index] = ('skipped' if skipped else 'reached', row)
    return matches


def recorded_follow_attempt(report):
    """只按本次报告的执行模式与航线身份识别跟飞，不从航线类型猜测。"""
    source = report.get('route_source')
    source = source if isinstance(source, dict) else {}
    source_ids = [rid for rid in (source.get('route_ids') if isinstance(source.get('route_ids'), list) else [])
                  if isinstance(rid, str) and rid]
    if isinstance(source.get('route_id'), str) and source['route_id']:
        source_ids.append(source['route_id'])
    source_id = source_ids[0] if len(set(source_ids)) == 1 else None
    if source.get('kind') == 'recorded_follow' and source_id:
        rows = [row for row in _items(report.get('input_track_runs'))
                if row.get('mode') == 'recorded_follow' and row.get('route_id') == source_id]
        return source_id, rows[-1] if rows else None
    rows = [row for row in _items(report.get('input_track_runs'))
            if row.get('mode') == 'recorded_follow' and isinstance(row.get('route_id'), str) and row['route_id']]
    if len({row['route_id'] for row in rows}) == 1:
        return rows[-1]['route_id'], rows[-1]
    return None, None


def recorded_follow_stop_reason(row):
    reason = row.get('reason') if row else None
    return reason.strip()[:300] if isinstance(reason, str) and reason.strip() else None


# 扫刷走廊半宽（米）：与 src/autopilot/scan_pulse.py 的 QUICK_SCAN_RADIUS_M 保持一致。
# 被跳过但实际已进入该半径的航点，探索覆盖已达成，不再是真正的漏扫。
_SCAN_RADIUS_M = 78.0


def _skip_is_covered(point, covered_ids):
    """被跳过的航点是否已被扫刷走廊实际覆盖。

    只有拿到明确覆盖证据（航点 ID 命中轨迹最近距离）才降级；证据不全时宁可保守报失败，
    也不把真的漏扫算成完成。
    """
    if not isinstance(point, dict):
        return False
    radius = point.get('scan_radius_m')
    radius = radius if isinstance(radius, (int, float)) and not isinstance(radius, bool) else _SCAN_RADIUS_M
    for key in ('closest_approach_m', 'nearest_m', 'distance_m'):
        value = point.get(key)
        if isinstance(value, (int, float)) and not isinstance(value, bool) and math.isfinite(value):
            return value <= radius
    pid = point.get('point_id') or point.get('waypoint_id')
    return bool(pid) and str(pid) in covered_ids


def _covered_waypoints(report):
    """用已记录的轨迹与规划点算出“已进入扫刷走廊”的航点集合。

    只读报告里的数据，不重新识别；任一环节缺字段就返回空集，不影响原判定。
    """
    planned = {}
    for route in _items(report.get('planned_routes')):
        for point in _items(route.get('waypoints')):
            pid = point.get('point_id') or point.get('waypoint_id') or point.get('id')
            x, y = point.get('x'), point.get('y')
            if pid and isinstance(x, (int, float)) and isinstance(y, (int, float)):
                planned[str(pid)] = (float(x), float(y))
    if not planned:
        return set()
    unit = report.get('units_per_meter')
    unit = unit if isinstance(unit, (int, float)) and unit > 0 else 3.2768
    radius = _SCAN_RADIUS_M * unit
    best = {}
    for row in _items(report.get('trajectory')):
        x, y = row.get('x'), row.get('y')
        if not isinstance(x, (int, float)) or not isinstance(y, (int, float)):
            continue
        for pid, (px, py) in planned.items():
            dist = math.hypot(x - px, y - py)
            if dist < best.get(pid, math.inf):
                best[pid] = dist
    return {pid for pid, dist in best.items() if dist <= radius}


def _time(value):
    if not isinstance(value, str):
        return None
    try:
        parsed = datetime.fromisoformat(value.replace('Z', '+00:00'))
        return parsed.timestamp() if parsed.tzinfo is not None else None
    except (ValueError, OverflowError, OSError):
        return None


def _kind(status):
    text = str(status or '').strip()
    lower = text.lower()
    if lower in _STOPPED or '巡航已暂停/停止' in text:
        return 'stopped'
    if lower.startswith('bounded ') or '预算用尽' in text or 'budget reached' in lower or 'budget exhausted' in lower:
        return 'bounded'
    if text in _SUCCESS:
        return 'success'
    if (lower in {'failed', 'failure', 'error', 'unreachable', 'timeout',
                  'configured route batch finished with deferred failures'}
            or re.match(r'^[\w.]+(?:Error|Exception):', text)
            or lower.startswith(('must-reach waypoint unreachable:', 'stuck;', 'no safe '))):
        return 'failure'
    return 'unknown'


def project_result(report, *, run_id, map_id, map_name, modified, route_ids):
    """None 表示尚无结束证据；显式终态但语义不明则返回未确认。"""
    status = str(report.get('status') or '')
    kind = _kind(status)
    finished = _time(report.get('finished_at'))
    # 新协议的 false 是权威：运行/暂停期间即使出现 complete 子状态也不能抢占上一轮。
    if report.get('finalized') is False:
        return None
    explicit = report.get('finalized') is True and finished is not None
    if not explicit and not (report.get('finalized') is None and kind != 'unknown'):
        return None
    # 旧版 generic complete 只有结束语义，没有全计划完成证据时不能承诺成功。
    if not explicit and status == 'complete':
        completed = _items(report.get('routes_completed'))
        completed_ids = {str(r.get('route_id')) for r in completed if r.get('status') == 'complete'}
        if not completed or not route_ids or not set(route_ids).issubset(completed_ids):
            kind = 'unknown'
    _, follow = recorded_follow_attempt(report)
    follow_reason = recorded_follow_stop_reason(follow)
    reasons = [follow_reason] if follow_reason else []
    if follow and follow.get('status') == 'rejected' and kind not in ('stopped', 'bounded'):
        reason_kind = _kind(follow_reason)
        kind = reason_kind if reason_kind in ('stopped', 'bounded') else 'failure'
    if follow:
        for key, label in (('release_error', '松键未确认'), ('cleanup_error', '跟飞收尾异常')):
            error = follow.get(key)
            if isinstance(error, str) and error.strip():
                reasons.append(f'{label}: {error.strip()[:300]}')
    route_kinds = []
    # 被跳过但已被扫刷走廊覆盖的航点：不影响本次探索的覆盖结论，只降为 bounded。
    covered_ids = _covered_waypoints(report)
    covered_skips = 0
    for route in _items(report.get('routes_completed')) + _items(report.get('routes_failed')):
        route_status = str(route.get('status') or '')
        route_kind = _kind(route_status)
        if route_kind != 'success':
            route_kinds.append(route_kind)
            reasons.append(f"航线 {route.get('route_id', '?')}: {route_status or '结果未确认'}")
        for point in _items(route.get('passed')):
            if point.get('status') == 'skipped' or 'skipped' in str(point.get('kind', '')) or 'unreachable' in str(point.get('kind', '')):
                if _skip_is_covered(point, covered_ids):
                    covered_skips += 1
                    continue
                reasons.append(str(point.get('reason') or point.get('skip_reason') or '存在跳过航点'))
    for point in _items(report.get('run_passed')):
        if point.get('status') == 'skipped' or 'skipped' in str(point.get('kind', '')) or 'unreachable' in str(point.get('kind', '')):
            if _skip_is_covered(point, covered_ids):
                covered_skips += 1
                continue
            reasons.append(str(point.get('reason') or point.get('skip_reason') or '存在跳过航点'))
    for key, label in (('skipped_routes', '跳过航线'), ('skipped', '跳过航点')):
        values = report.get(key)
        if isinstance(values, list) and values:
            reasons.append(label + ': ' + '; '.join(str(v.get('reason') or v.get('status') or v.get('route_id') or label)
                                                   if isinstance(v, dict) else str(v) for v in values))
    if kind == 'success' and reasons:
        kind = 'bounded' if ('bounded' in route_kinds or covered_skips) else 'failure'
    elif kind == 'success' and covered_skips:
        kind = 'bounded'
    elapsed = report.get('elapsed_seconds')
    if isinstance(elapsed, bool) or not isinstance(elapsed, (int, float)) or not math.isfinite(elapsed) or elapsed < 0:
        elapsed = None
    return {'run_id': run_id, 'map_id': map_id, 'map_name': map_name,
            'route_ids': list(route_ids), 'status': status, 'outcome': kind,
            'reason': '; '.join(dict.fromkeys([status, *reasons])) or '报告结束状态未确认',
            'elapsed_seconds': elapsed, 'finished_at': report.get('finished_at') if finished is not None else None,
            'finalized': explicit, 'legacy': not explicit,
            # 仅供服务端排序，绝不以 mtime 填充不存在的结束时间。
            '_order': finished if finished is not None else modified}
