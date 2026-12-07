"""APAP 统一诊断、异常防吞与健康体检总线（线程安全、自带节流去重、零主循环阻塞）。"""
from __future__ import annotations

import logging
import threading
import time
import traceback
from collections import deque

_LOG = logging.getLogger('apap.diag')


class HealthBus:
    def __init__(self, *, max_alerts: int = 120):
        self._lock = threading.Lock()
        self._alerts: dict[str, dict] = {}
        self._order: deque[str] = deque()
        self._max_alerts = int(max_alerts)
        self._counters: dict[str, int] = {}
        self._last_log_ts: dict[str, float] = {}

    def inc(self, metric: str, delta: int = 1) -> None:
        key = str(metric)
        with self._lock:
            self._counters[key] = int(self._counters.get(key, 0)) + int(delta)

    def _record(self, level: str, code: str, module: str, message: str, *,
                detail: str | None = None, exc: BaseException | None = None,
                throttle_s: float = 10.0) -> None:
        now = time.time()
        key = f'{level}:{module}:{code}'
        tb_tail = None
        if exc is not None:
            tb_lines = traceback.format_exception_only(type(exc), exc)
            tb_tail = ''.join(tb_lines).strip()[:280]
        should_log = False
        with self._lock:
            entry = self._alerts.get(key)
            if entry is None:
                entry = {
                    'key': key,
                    'level': level,
                    'code': str(code),
                    'module': str(module),
                    'message': str(message)[:240],
                    'detail': str(detail)[:240] if detail else None,
                    'exc': tb_tail,
                    'count': 1,
                    'first_ts': now,
                    'last_ts': now,
                }
                self._alerts[key] = entry
                self._order.append(key)
                while len(self._order) > self._max_alerts:
                    old = self._order.popleft()
                    self._alerts.pop(old, None)
            else:
                entry['count'] = int(entry['count']) + 1
                entry['last_ts'] = now
                entry['message'] = str(message)[:240]
                if detail:
                    entry['detail'] = str(detail)[:240]
                if tb_tail:
                    entry['exc'] = tb_tail
            last_l = self._last_log_ts.get(key, 0.0)
            if now - last_l >= max(0.5, float(throttle_s)):
                self._last_log_ts[key] = now
                should_log = True
        if should_log:
            extra = f' | {tb_tail}' if tb_tail else (f' | {detail}' if detail else '')
            line = f'[DIAG][{level.upper()}][{module}:{code}] {message}{extra}'
            (_LOG.error if level == 'error' else _LOG.warning)(line)

    def warn(self, code: str, module: str, message: str, *,
             detail: str | None = None, throttle_s: float = 10.0) -> None:
        self._record('warn', code, module, message, detail=detail, throttle_s=throttle_s)

    def error(self, code: str, module: str, message: str, *,
              exc: BaseException | None = None, detail: str | None = None,
              throttle_s: float = 10.0) -> None:
        self._record('error', code, module, message, detail=detail, exc=exc, throttle_s=throttle_s)

    def clear(self) -> None:
        with self._lock:
            self._alerts.clear()
            self._order.clear()
            self._counters.clear()
            self._last_log_ts.clear()

    def snapshot(self) -> dict:
        with self._lock:
            alerts = sorted(self._alerts.values(), key=lambda x: x['last_ts'], reverse=True)
            counters = dict(self._counters)
        err_cnt = sum(1 for a in alerts if a['level'] == 'error')
        warn_cnt = sum(1 for a in alerts if a['level'] == 'warn')
        lines = [f'=== APAP 健康诊断摘要 (异常 {err_cnt} / 警告 {warn_cnt}) ===']
        if counters:
            lines.append('计数: ' + ', '.join(f'{k}={v}' for k, v in sorted(counters.items())))
        for a in alerts[:15]:
            ts_s = time.strftime('%H:%M:%S', time.localtime(a['last_ts']))
            tail = f" ({a['exc']})" if a.get('exc') else (f" ({a['detail']})" if a.get('detail') else '')
            lines.append(f"[{ts_s}][{a['level'].upper()}][{a['module']}:{a['code']} x{a['count']}] {a['message']}{tail}")
        return {
            'error_count': err_cnt,
            'warn_count': warn_cnt,
            'alerts': alerts[:40],
            'counters': counters,
            'summary_text': '\n'.join(lines),
        }


_BUS: HealthBus | None = None
_BUS_LOCK = threading.Lock()


def get_health_bus() -> HealthBus:
    global _BUS
    if _BUS is None:
        with _BUS_LOCK:
            if _BUS is None:
                _BUS = HealthBus()
    return _BUS
