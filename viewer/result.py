"""巡航终态的只读轻量投影；不以运行快照、归档列表或文件修改时间推断成功。"""
from __future__ import annotations

from datetime import datetime
import math
import re


_SUCCESS = {'complete', 'full map configured routes complete', "today's spawn sites already visited"}
_STOPPED = {'stopped', 'stopped by user', 'cancelled', 'canceled'}


def _items(value):
    return [item for item in value if isinstance(item, dict)] if isinstance(value, list) else []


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
    if (lower in {'failed', 'failure', 'error', 'unreachable', 'timeout'}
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
    reasons = []
    route_kinds = []
    for route in _items(report.get('routes_completed')):
        route_status = str(route.get('status') or '')
        route_kind = _kind(route_status)
        if route_kind != 'success':
            route_kinds.append(route_kind)
            reasons.append(f"航线 {route.get('route_id', '?')}: {route_status or '结果未确认'}")
        for point in _items(route.get('passed')):
            if point.get('status') == 'skipped' or 'skipped' in str(point.get('kind', '')) or 'unreachable' in str(point.get('kind', '')):
                reasons.append(str(point.get('reason') or point.get('skip_reason') or '存在跳过航点'))
    for point in _items(report.get('run_passed')):
        if point.get('status') == 'skipped' or 'skipped' in str(point.get('kind', '')) or 'unreachable' in str(point.get('kind', '')):
            reasons.append(str(point.get('reason') or point.get('skip_reason') or '存在跳过航点'))
    for key, label in (('skipped_routes', '跳过航线'), ('skipped', '跳过航点')):
        values = report.get(key)
        if isinstance(values, list) and values:
            reasons.append(label + ': ' + '; '.join(str(v.get('reason') or v.get('status') or v.get('route_id') or label)
                                                   if isinstance(v, dict) else str(v) for v in values))
    if kind == 'success' and reasons:
        kind = 'bounded' if 'bounded' in route_kinds else 'failure'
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
