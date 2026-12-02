"""独立动作录制：只监听本机按键与鼠标按键，生成可导入导出的动作文档。

边界：

* 只监听，不发送任何输入；不截图、不读取游戏窗口、坐标或任务状态。
* 监听器由用户显式开始才安装；Mock/只读会话在 API 层直接拒绝，不安装钩子。
* 文档只含按键与时间，不含地名、路径、截图或任何识别证据。

文档格式（schema 1，全部为相对开始时刻的秒）：

    {"schema": 1, "id": "ar-20261125T123456-ab12cd", "name": "动作录制 …",
     "created_at": "2026-11-25T12:34:56+08:00", "duration": 3.21,
     "events": [{"t": 0.0, "kind": "down", "key": "w"}, …],
     "actions": [{"id": "k1", "key": "w", "start": 0.0, "end": 0.42, "duration": 0.42}],
     "issues": []}

``events`` 是原始按下/松开序列；``actions`` 由 ``events`` 重新派生，导入时也会重算，
所以外部文件不能伪造动作时长。损坏或不合规的文档整份拒绝，不截断、不改写原文件。
"""
from __future__ import annotations

import json
import math
import re
import secrets
import threading
import time
from datetime import datetime
from pathlib import Path

from src.core.file_util import atomic_write_json

SCHEMA = 1
MAX_EVENTS = 20000
MAX_ACTIONS = MAX_EVENTS
MAX_DURATION = 1800.0          # 单次录制最长 30 分钟
MAX_DOCUMENT_BYTES = 4 * 1024 * 1024
MAX_NAME_LENGTH = 80
MAX_KEY_LENGTH = 32
_ID = re.compile(r'[A-Za-z0-9_-]{1,64}\Z')
_MOUSE_BUTTONS = {'left': '鼠标左键', 'right': '鼠标右键', 'middle': '鼠标中键'}


class ActionRecordingError(ValueError):
    """可向界面显示的错误；不含本机路径或原文件内容。"""


class ActionRecordingMissing(ActionRecordingError):
    """记录不存在（已被删除或标识无效），由路由映射成 404。"""


def _finite(value) -> bool:
    return isinstance(value, (int, float)) and not isinstance(value, bool) and math.isfinite(value)


def _iso(epoch: float) -> str:
    return datetime.fromtimestamp(epoch).astimezone().isoformat(timespec='seconds')


def _name(epoch: float) -> str:
    return '动作录制 ' + datetime.fromtimestamp(epoch).strftime('%Y-%m-%d %H:%M:%S')


def _new_id(epoch: float) -> str:
    return 'ar-' + datetime.fromtimestamp(epoch).strftime('%Y%m%dT%H%M%S') + '-' + secrets.token_hex(3)


def key_name(key) -> str:
    """把 pynput 的按键对象转成稳定、可读的键名；未知键用 unknown 占位。"""
    name = getattr(key, 'name', None)
    if isinstance(name, str) and name:
        return name
    char = getattr(key, 'char', None)
    if isinstance(char, str) and char:
        return 'space' if char == ' ' else char
    return 'unknown'


def button_name(button) -> str:
    """鼠标按键在文档里用 mouse_ 前缀，和键盘键名不冲突。"""
    name = getattr(button, 'name', None)
    return 'mouse_' + (name if isinstance(name, str) and name in _MOUSE_BUTTONS else 'unknown')


def _derive_actions(events, duration: float):
    """由原始按下/松开序列派生动作；同一物理键可多次出现，未闭合的按结束时刻截止。"""
    started, actions, issues = {}, [], []
    for event in events:
        key, stamp = event['key'], event['t']
        if event['kind'] == 'down':
            if key in started:
                # 重复按下（例如系统自动重复）不新建动作，也不移动首个起点。
                issues.append(f'{_label(key)} 在按住期间重复按下，按首次按下计时。')
                continue
            started[key] = stamp
            continue
        begin = started.pop(key, None)
        if begin is None:
            issues.append(f'{_label(key)} 只有松开、没有按下记录，已忽略。')
            continue
        actions.append((begin, stamp, key))
    for key, begin in started.items():
        issues.append(f'录制结束时 {_label(key)} 仍按住，按结束时刻截止。')
        actions.append((begin, duration, key))
    actions.sort(key=lambda item: (item[0], item[2]))
    return [dict(id=f'k{index}', key=key, start=round(begin, 3), end=round(min(end, duration), 3),
                 duration=round(max(0.0, min(end, duration) - begin), 3))
            for index, (begin, end, key) in enumerate(actions, 1)], issues


def _label(key: str) -> str:
    if not key.startswith('mouse_'):
        return key
    return _MOUSE_BUTTONS.get(key[6:], '鼠标按键')


def _parse_key(value) -> str:
    if not isinstance(value, str) or not value or len(value) > MAX_KEY_LENGTH:
        raise ActionRecordingError('动作记录里的按键名无效，文档未被导入。')
    if any(ord(char) < 32 or ord(char) == 127 for char in value):
        raise ActionRecordingError('动作记录里的按键名含控制字符，文档未被导入。')
    return value


def parse_document(document, *, require_schema: bool = True) -> dict:
    """校验并归一化一份动作文档；任何不合规都整份拒绝，不尝试修补。"""
    if not isinstance(document, dict):
        raise ActionRecordingError('动作文档必须是 JSON 对象。')
    schema = document.get('schema')
    if require_schema and (type(schema) is not int or schema != SCHEMA):
        raise ActionRecordingError(f'不支持的动作文档版本；当前只接受 schema {SCHEMA}。')
    duration = document.get('duration')
    if not _finite(duration) or duration < 0 or duration > MAX_DURATION:
        raise ActionRecordingError(f'动作文档总时长无效或超过 {int(MAX_DURATION)} 秒。')
    events = document.get('events')
    if not isinstance(events, list) or len(events) > MAX_EVENTS:
        raise ActionRecordingError(f'动作文档的按键序列缺失或超过 {MAX_EVENTS} 条，未被导入。')
    normalized = []
    for event in events:
        if not isinstance(event, dict):
            raise ActionRecordingError('动作文档的按键序列格式无效，未被导入。')
        stamp, kind = event.get('t'), event.get('kind')
        if not _finite(stamp) or stamp < 0 or stamp > duration:
            raise ActionRecordingError('动作文档里的时间无效或超过总时长，未被导入。')
        if kind not in ('down', 'up'):
            raise ActionRecordingError('动作文档里的动作类型无效，未被导入。')
        normalized.append(dict(t=round(float(stamp), 3), kind=kind, key=_parse_key(event.get('key'))))
    normalized.sort(key=lambda item: item['t'])
    actions, issues = _derive_actions(normalized, float(duration))
    name = document.get('name')
    if name is not None:
        if not isinstance(name, str) or not name.strip() or len(name) > MAX_NAME_LENGTH:
            raise ActionRecordingError(f'动作文档的名称无效或超过 {MAX_NAME_LENGTH} 字，未被导入。')
        name = name.strip()
    created = document.get('created_at')
    if created is not None and not isinstance(created, str):
        raise ActionRecordingError('动作文档的创建时间无效，未被导入。')
    identifier = document.get('id')
    if identifier is not None and (not isinstance(identifier, str) or _ID.fullmatch(identifier) is None):
        raise ActionRecordingError('动作文档的标识无效，未被导入。')
    return dict(schema=SCHEMA, id=identifier, name=name, created_at=created, duration=round(float(duration), 3),
                events=normalized, actions=actions, issues=issues)


def summary(document: dict) -> dict:
    """列表只回传概览，完整时间线由详情接口按需读取。"""
    keys = []
    for action in document['actions']:
        if action['key'] not in keys:
            keys.append(action['key'])
    return dict(id=document['id'], name=document['name'] or document['id'],
                created_at=document['created_at'] or '', duration=document['duration'],
                events=len(document['events']), actions=len(document['actions']),
                keys=keys[:12], issues=len(document['issues']))


class _PynputSource:
    """真实监听源；导入 pynput 或安装钩子失败时抛出可显示的错误。"""

    def __init__(self):
        try:
            from pynput import keyboard, mouse
        except Exception as exc:  # pragma: no cover - 只在缺少 pynput 的环境触发
            raise ActionRecordingError('当前环境无法监听键盘（缺少 pynput）。') from exc
        self._keyboard, self._mouse = keyboard, mouse
        self._listeners = []

    def start(self, on_event):
        keyboard = self._keyboard.Listener(
            on_press=lambda key: on_event('down', key_name(key)),
            on_release=lambda key: on_event('up', key_name(key)))
        mouse = self._mouse.Listener(
            on_click=lambda _x, _y, button, pressed: on_event('down' if pressed else 'up', button_name(button)))
        for listener in (keyboard, mouse):
            listener.daemon = True
            listener.start()
            self._listeners.append(listener)

    def stop(self):
        for listener in self._listeners:
            try:
                listener.stop()
            except Exception:
                pass
        for listener in self._listeners:
            try:
                listener.join(0.5)
            except Exception:
                pass
        self._listeners = []


class ActionRecorder:
    """单会话录制服务；同一时刻只允许一个会话，事件只在内存里累积到停止。"""

    def __init__(self, root, *, readonly: bool = False, clock=None, wall=None, source_factory=None):
        self.root = Path(root).resolve()
        self.directory = self.root / 'action-recordings'
        self.readonly = readonly
        self._clock = clock or time.perf_counter
        self._wall = wall or time.time
        self._source_factory = source_factory
        self._lock = threading.RLock()
        self._session = None
        self._source = None

    # ── 会话 ────────────────────────────────────────────────

    def start(self) -> dict:
        with self._lock:
            if self._session is not None:
                raise ActionRecordingError('动作录制已在进行，请先停止或丢弃本次会话。')
            session = dict(started=self._clock(), started_at=_iso(self._wall()), events=[], issues=[])
            self._session = session
        source = None
        try:
            source = self._source_factory() if self._source_factory is not None else _PynputSource()
            source.start(lambda kind, key: self._append(session, kind, key))
        except ActionRecordingError:
            with self._lock:
                self._session = None
            raise
        except Exception as exc:
            with self._lock:
                self._session = None
            raise ActionRecordingError('无法开始监听键盘与鼠标，请检查系统权限后重试。') from exc
        with self._lock:
            self._source = source
            return self.session()

    def _append(self, session, kind, key):
        stamp = self._clock()
        with self._lock:
            if self._session is not session:
                return  # 已停止或丢弃的会话不再收事件。
            if len(session['events']) >= MAX_EVENTS:
                issue = f'已达到 {MAX_EVENTS} 条按键上限，后续输入不再记录。'
                if issue not in session['issues']:
                    session['issues'].append(issue)
                return
            elapsed = stamp - session['started']
            if elapsed > MAX_DURATION:
                issue = f'已达到 {int(MAX_DURATION)} 秒上限，后续输入不再记录。'
                if issue not in session['issues']:
                    session['issues'].append(issue)
                return
            session['events'].append(dict(t=round(max(0.0, elapsed), 3), kind=kind, key=key))

    def stop(self) -> dict:
        """停止监听并保存；只读会话只回传内存结果，不写盘。"""
        with self._lock:
            session = self._session
            if session is None:
                raise ActionRecordingError('没有正在进行的动作录制。')
            source, self._source, self._session = self._source, None, None
        if source is not None:
            source.stop()
        # 超过上限后不再收事件，时长同样按上限截止，保证落盘文档一定能被自己读回。
        duration = min(max(0.0, self._clock() - session['started']), MAX_DURATION)
        document = self._document(session, duration)
        if self.readonly:
            return dict(ok=True, readonly=True, item=document, saved=False)
        saved = self._save(document)
        return dict(ok=True, readonly=False, item=saved, saved=True)

    def discard(self) -> dict:
        with self._lock:
            session = self._session
            source, self._source, self._session = self._source, None, None
        if session is None:
            raise ActionRecordingError('没有正在进行的动作录制。')
        if source is not None:
            source.stop()
        return dict(ok=True, discarded=True)

    def close(self):
        """宿主退出时静默停止监听；不写盘、不抛错。"""
        with self._lock:
            source, self._source, self._session = self._source, None, None
        if source is not None:
            try:
                source.stop()
            except Exception:
                pass

    @property
    def active(self) -> bool:
        with self._lock:
            return self._session is not None

    def session(self) -> dict:
        with self._lock:
            session = self._session
            if session is None:
                return dict(ok=True, readonly=self.readonly, recording=None)
            now = self._clock()
            events = list(session['events'])
            duration = max(0.0, now - session['started'])
            actions, issues = _derive_actions(events, duration)
            return dict(ok=True, readonly=self.readonly, recording=dict(
                started_at=session['started_at'], elapsed=round(duration, 3), events=len(events),
                actions=actions[-40:], total_actions=len(actions),
                issues=(session['issues'] + issues)[-20:]))

    # ── 文档与存储 ──────────────────────────────────────────

    def _document(self, session, duration: float) -> dict:
        events = list(session['events'])
        actions, issues = _derive_actions(events, duration)
        now = self._wall()
        document = dict(schema=SCHEMA, id=_new_id(now), name=_name(now), created_at=_iso(now),
                        duration=round(duration, 3), events=events, actions=actions,
                        issues=session['issues'] + issues)
        return document

    def _save(self, document: dict) -> dict:
        self.directory.mkdir(parents=True, exist_ok=True)
        for _attempt in range(5):
            path = self.directory / f'{document["id"]}.json'
            if not path.exists():
                break
            document = {**document, 'id': _new_id(self._wall())}
        else:
            raise ActionRecordingError('无法为动作记录分配唯一标识，请稍后重试。')
        try:
            atomic_write_json(path, document)
        except OSError as exc:
            raise ActionRecordingError('动作记录保存失败，请检查数据目录权限与磁盘空间。') from exc
        return document

    def _load(self, path: Path) -> dict:
        try:
            with path.open('rb') as stream:
                raw = stream.read(MAX_DOCUMENT_BYTES + 1)
        except FileNotFoundError as exc:
            raise ActionRecordingMissing('动作记录不存在或已被删除。') from exc
        except OSError as exc:
            raise ActionRecordingError('动作记录无法读取。') from exc
        if len(raw) > MAX_DOCUMENT_BYTES:
            raise ActionRecordingError('动作记录超过大小上限。')
        try:
            value = json.loads(raw)
        except (ValueError, UnicodeError, RecursionError) as exc:
            raise ActionRecordingError('动作记录不是有效的 JSON。') from exc
        document = parse_document(value)
        document['id'] = document['id'] or path.stem
        return document

    def items(self):
        """按创建时间倒序列出已保存的动作；无法解析的文件只跳过，不改写、不删除。"""
        result, skipped = [], 0
        if not self.directory.is_dir():
            return result, skipped
        for path in sorted(self.directory.glob('*.json')):
            try:
                result.append(summary(self._load(path)))
            except ActionRecordingError:
                skipped += 1
        result.sort(key=lambda item: (item['created_at'], item['id']), reverse=True)
        return result, skipped

    def item(self, identifier: str) -> dict:
        return self._load(self._path(identifier))

    def _path(self, identifier: str) -> Path:
        if not isinstance(identifier, str) or _ID.fullmatch(identifier) is None:
            raise ActionRecordingError('动作记录标识无效。')
        return self.directory / f'{identifier}.json'

    def delete(self, identifier: str) -> dict:
        if self.readonly:
            raise ActionRecordingError('只读会话不能删除动作记录。')
        path = self._path(identifier)
        try:
            path.unlink()
        except FileNotFoundError as exc:
            raise ActionRecordingMissing('动作记录不存在或已被删除。') from exc
        except OSError as exc:
            raise ActionRecordingError('动作记录删除失败，请检查文件权限。') from exc
        return dict(ok=True, deleted=identifier)

    def import_document(self, document) -> dict:
        """导入外部动作文档；按键序列会重新派生动作，不采信文件里的时长。"""
        if self.readonly:
            raise ActionRecordingError('只读会话不能导入动作记录。')
        parsed = parse_document(document)
        now = self._wall()
        parsed['id'] = parsed['id'] or _new_id(now)
        parsed['created_at'] = parsed['created_at'] or _iso(now)
        parsed['name'] = parsed['name'] or _name(now)
        saved = self._save(parsed)
        return dict(ok=True, imported=True, item=saved)
