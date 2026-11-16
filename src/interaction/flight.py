"""Foreground-only flight primitives; release owned keys even while paused."""
from __future__ import annotations

from dataclasses import dataclass

import logging
import math
import threading
import time

import win32gui

DEFAULT_FORWARD_KEY = "w"
DEFAULT_BACK_KEY = "s"
DEFAULT_LEFT_KEY = "a"
DEFAULT_RIGHT_KEY = "d"
DEFAULT_ASCEND_KEY = "space"
DEFAULT_DESCEND_KEY = "ctrl"
DEFAULT_TAKEOFF_KEY = "space"
DEFAULT_SPRINT_KEY = "shift"
#: T：解除骑乘（含飞行骑乘）。不在地面按：地面按 T 会召出坐骑（可能是陆行坐骑）。
DEFAULT_DISMOUNT_KEY = "t"
DISMOUNT_PRESS_TIME = 0.08
TAKEOFF_DOUBLE_PRESS = "double_press"
TAKEOFF_HOLD = "hold"
TAKEOFF_DOUBLE_PRESS_GAP = 0.12
TAKEOFF_PRESS_TIME = 0.05
#: 单次转向鼠标位移拆成几步发送。原先 1 步（整段一次性发），游戏每帧只
#: 处理一次增量，几百像素会在多帧里缓慢消化，配合"每次转向后等 0.12s"，
#: 肉眼就是一顿一顿地挪（用户 2026-10-27 实测）。拆成多步、每步间隔极短，
#: 游戏能在一两帧内平滑吃掉整段位移，转向更快更顺。
#: 取 4：400px 时每步 100px，仍在游戏单帧可吸收范围内。
TURN_STEPS = 4


def game_input_allowed(task) -> bool:
    """Missing window/executor information is denial, never permission to activate."""
    try:
        if not (task.enabled and not task.executor.paused
                and not task.executor.exit_event.is_set()):
            return False
        from src.interaction.background import BackgroundInteraction
        background = getattr(task, '_background_interaction', None)
        if isinstance(background, BackgroundInteraction):
            return bool(getattr(task, '_interaction', None) is background and background.can_input())
        if getattr(task, 'config', {}).get('后台运行（实验）', False) is True:
            return False
        hwnd = task.get_game_hwnd()
        return bool(hwnd and win32gui.GetForegroundWindow() == hwnd)
    except Exception:
        return False


@dataclass(frozen=True)
class CardinalPulse:
    held_seconds: float
    released_at: float | None
    requested_seconds: float = 0.0
    pressed_at: float | None = None
    interruption_reason: str | None = None
    timing_quality: str = "within_tolerance"
    release_confirmed: bool = True


@dataclass(frozen=True)
class HoldReceipt:
    """单键持有的实际派发/释放证据；时间均为绝对 monotonic。

    未确认松键时 held_seconds 只是截至读取时刻的下限；不包含按键前
    guard 或松键后的验证时间，也不承诺键盘 I/O 和线程调度是硬实时的。
    """
    key: str
    requested: float
    pressed_at: float | None
    released_at: float | None
    release_confirmed: bool
    reason: str | None
    held_seconds: float


@dataclass(frozen=True)
class DirectionMotion:
    """One unconsumed wall-clock interval, not a released owned pulse.

    ``elapsed_*`` share an origin within an epoch. A direction change ends that
    epoch even when a common physical key remains down. ``released_at`` is only
    populated when every member really has a confirmed key-up.
    """
    key: str
    epoch: int
    previous_key: str | None
    pressed_at: float
    sampled_at: float
    elapsed_before: float
    elapsed_after: float
    held_seconds: float
    ended_at: float | None = None
    released_at: float | None = None
    release_confirmed: bool = False
    interruption_reason: str | None = None


@dataclass(frozen=True)
class ForwardAuthorizationReceipt:
    """连续 W 的只读证据；时间均为绝对 monotonic，非硬实时保证。

    ended_at 是许可终止时刻，released_at 仅在实际 key-up 确认后填写。
    新 ID 接替可以不断 W，旧 receipt 仍追踪同一次物理持键的实际释放；
    late_seconds 如实包含这段尾部，不代表接替许可本身无效。
    """
    authorization_id: int
    deadline: float
    registered_at: float
    status: str
    pressed_at: float | None
    ended_at: float | None
    released_at: float | None
    release_confirmed: bool
    reason: str | None
    sampled_at: float
    forward_owned: bool
    late_seconds: float

    @property
    def late(self):
        return self.late_seconds > 0


@dataclass(frozen=True)
class SprintSnapshot:
    """仅证明辅助键的派发/释放所有权，不证明游戏实际加速或倍率。"""
    key: str
    requested_deadline: float
    cooldown: float
    pressed_at: float | None
    released_at: float | None
    release_confirmed: bool
    expired_reason: str | None
    sampled_at: float
    sprint_owned: bool
    late_seconds: float

    @property
    def late(self):
        return self.late_seconds > 0


class FlightController:
    HEARTBEAT_SECONDS = 1.8
    DIRECTIONS = ("W", "A", "S", "D", "WA", "WD", "SA", "SD")

    def __init__(self, task, *, forward_key=DEFAULT_FORWARD_KEY,
                 ascend_key=DEFAULT_ASCEND_KEY, descend_key=DEFAULT_DESCEND_KEY,
                 takeoff_key=DEFAULT_TAKEOFF_KEY, takeoff_mode=TAKEOFF_DOUBLE_PRESS,
                 takeoff_hold_seconds=1.0, sprint_key=DEFAULT_SPRINT_KEY,
                 sprint_cooldown=8.0, dismount_key=DEFAULT_DISMOUNT_KEY):
        self.task = task
        self.dismount_key = dismount_key
        self.forward_key, self.ascend_key, self.descend_key = forward_key, ascend_key, descend_key
        self.takeoff_key, self.takeoff_mode = takeoff_key, takeoff_mode
        self.takeoff_hold_seconds = float(takeoff_hold_seconds)
        self.sprint_key, self.sprint_cooldown = sprint_key, float(sprint_cooldown)
        self._sprint_last_at = float("-inf")
        self._sprint_deadline = None
        self._sprint_record = None
        self._sprint_owned_key = None
        self._held_keys = set()
        self._pressed_at = {}
        self._released_at = {}
        self._lock = threading.RLock()
        self._done = threading.Event()
        self._cancel = threading.Event()
        self._watcher = None
        self._pulse_deadline = None
        self._release_deadline = None
        # hold 单独拥有一个键及截止；预检查期间也保留预约，禁止别的入口抢占。
        self._hold_running = False
        self._hold_record = None
        self._hold_owned_key = None
        self._hold_deadline = None
        self._interrupt_reason = None
        self.last_pulse = None
        self._verified_at = time.monotonic()
        self.motion_epoch = 0
        self._direction_mode = False
        self._direction = None
        self._direction_previous = None
        self._direction_started = None
        self._direction_sampled = None
        self._direction_epoch = 0
        self._direction_pending = []
        # 仅显式授权启用；高水位不随 receipt 淘汰清除，旧 ID 永不复活。
        self._forward_opt_in = False
        self._forward_sequence = 0
        self._forward_current = None
        self._forward_records = {}
        self._forward_deadline = None
        self._pulse_running = False
        self._yaw_io_lock = threading.Lock()

    def _sprint_key_valid(self):
        # 与输入适配层一致地忽略大小写，并保守合并左右修饰键别名。
        def identity(key):
            key = str(key).lower()
            return {'lshift': 'shift', 'rshift': 'shift', 'shift_l': 'shift', 'shift_r': 'shift',
                    'lctrl': 'ctrl', 'rctrl': 'ctrl', 'ctrl_l': 'ctrl', 'ctrl_r': 'ctrl',
                    'lalt': 'alt', 'ralt': 'alt', 'alt_l': 'alt', 'alt_r': 'alt',
                    'escape': 'esc', ' ': 'space'}.get(key, key)
        return (isinstance(self.sprint_key, str) and bool(self.sprint_key.strip())
                and identity(self.sprint_key) not in {identity(key) for key in (
                    *'wasd', self.forward_key, self.ascend_key, self.descend_key,
                    self.takeoff_key, self.dismount_key)})

    def start_sprint_until(self, deadline, *, cooldown=None, screen_guard) -> bool:
        """仅在纯 W 连续方向上借用辅助键，绝对 monotonic 许可剩余 (0, 1.5] 秒。

        活动/检查中的重复调用返回 False，绝不滚动续期或续心跳。首次启动须通过
        新 guard；冷却从实际派发开始，不能低于控制器配置。无效参数 failclosed
        并抛 ValueError；普通拒绝返回 False。只承诺 I/O 所有权，不承诺游戏加速。
        键盘 I/O/OS 调度并非硬实时，snapshot 如实包含实际释放尾延迟。
        """
        cd = self.sprint_cooldown if cooldown is None else cooldown
        try:
            valid = (type(deadline) in (int, float) and math.isfinite(deadline)
                     and type(cd) in (int, float) and math.isfinite(cd) and cd >= 0
                     and math.isfinite(self.sprint_cooldown) and self.sprint_cooldown >= 0
                     and callable(screen_guard) and self._sprint_key_valid())
        except (OverflowError, TypeError, ValueError):
            valid = False
        if not valid:
            with self._lock:
                self._interrupt_reason = '冲刺授权参数或键位无效'
                self._cancel.set()
                self.release_all()
            raise ValueError('冲刺需要有限绝对截止、非负冷却、独立键位和屏幕门控')
        with self._lock:
            if self._hold_running or not self._verify_locked() or self._sprint_deadline is not None:
                return False
            now = time.monotonic()
            cd = max(float(cd), self.sprint_cooldown)
            previous_cd = self._sprint_record['cooldown'] if self._sprint_record else 0.
            if (not 0 < deadline - now <= 1.5 or not self._direction_mode
                    or self._physical_direction_locked() != 'W' or self._pulse_running
                    or self._pulse_deadline is not None
                    or now - self._sprint_last_at < max(cd, previous_cd)):
                return False
            epoch = self._direction_epoch
            record = dict(key=self.sprint_key, requested_deadline=float(deadline), cooldown=cd,
                          pressed_at=None, released_at=None, release_confirmed=True, expired_reason=None)
            self._sprint_record = record
            self._sprint_deadline = float(deadline)
        try:
            if not self._check_screen_guard(screen_guard):
                return False
            with self._lock:
                if (not self._verify_locked() or self._sprint_record is not record
                        or self._sprint_deadline is None):
                    return False
                if (self._direction_epoch != epoch or not self._direction_mode
                        or self._physical_direction_locked() != 'W' or self._pulse_running
                        or self._pulse_deadline is not None):
                    self.stop_sprint('direction_changed')
                    return False
                if not self._verify_locked(refresh=True):
                    return False
                self._sprint_owned_key = record['key']
                if not self._down(record['key']):
                    self.stop_sprint('dispatch_denied')
                    if self._interrupt_reason:
                        self._cancel.set()
                        self.release_all()
                    return False
                return (self._verify_locked() and self._sprint_deadline is not None
                        and self._sprint_owned_key in self._held_keys)
        except Exception:
            with self._lock:
                self._interrupt_reason = self._interrupt_reason or '冲刺派发异常'
                self._cancel.set()
                self.release_all()
            raise

    def stop_sprint(self, reason='stopped'):
        """仅释放本接口拥有的辅助键；不续心跳、不结束 W 的方向账。"""
        with self._lock:
            if self._sprint_record is not None and self._sprint_deadline is not None:
                self._sprint_record['expired_reason'] = reason
            self._sprint_deadline = None
            key = self._sprint_owned_key
            if key is None:
                return True
            try:
                self._up(key)
            except Exception:
                self._interrupt_reason = self._interrupt_reason or '冲刺松键未确认'
                self._cancel.set()
                self.release_all()
                return False
            self._sprint_owned_key = None
            return True

    def _expire_sprint_locked(self):
        if self._sprint_deadline is not None and time.monotonic() >= self._sprint_deadline:
            self.stop_sprint('deadline_expired')

    def sprint_snapshot(self):
        """返回不可变最新凭据（未请求为 None）；读取不续心跳，不证明游戏加速。"""
        with self._lock:
            self._verify_locked()
            record = self._sprint_record
            if record is None:
                return None
            now = time.monotonic()
            tail = record['released_at'] if record['release_confirmed'] else now
            late = (max(0., tail - record['requested_deadline'])
                    if record['pressed_at'] is not None else 0.)
            return SprintSnapshot(**record, sampled_at=now,
                                  sprint_owned=self._sprint_owned_key in self._held_keys, late_seconds=late)

    def _finish_forward_locked(self, reason):
        if self._forward_current is not None:
            record = self._forward_records[self._forward_current]
            record['status'] = reason
            record['reason'] = reason
            record['ended_at'] = time.monotonic()
            self._forward_current = None
            self._forward_deadline = None

    def _expire_forward_locked(self):
        if (self._forward_deadline is not None
                and time.monotonic() >= self._forward_deadline):
            self._finish_forward_locked('deadline_expired')
            # 截止只松 W，不派发 S，也不把授权墙借给 owned pulse。
            try:
                self._up(self.forward_key)
            except Exception:
                self._interrupt_reason = self._interrupt_reason or '授权截止松键未确认'
                self._cancel.set()

    def _forward_valid_locked(self, authorization_id):
        self._expire_forward_locked()
        return (self._forward_current == authorization_id
                and self._forward_deadline is not None
                and time.monotonic() < self._forward_deadline)

    def authorize_forward_until(self, deadline, authorization_id, screen_guard):
        """显式 opt-in 的连续 W 许可，成功返回 True，否则 False。

        deadline 必须由调用者传入原 decision 的绝对 monotonic 截止值，绝不
        把 guard/yaw 耗时重基为新时长。ID 必须为严格递增正整数，同一活动 ID
        只能缩短；耗尽、停止、接替、淘汰的 ID 都不能重放。最多保留 64 条
        receipt，高水位终身保留。此控制器此后禁止旧 W API 绕过许可。
        无效参数释放现有输入并永久取消后抛 ValueError；guard 拒绝/异常同样
        failclosed。过期/重放请求返回 False 并释放现有 W。pulse 冲突只拒绝，
        不接管 pulse 所有权。轮询/OS 调度非硬实时；键盘 I/O 仍在所有权锁内，
        如其自身阻塞无法保证准时松键。receipt 如实记录实际确认及尾延迟。
        """
        try:
            valid = (type(deadline) in (int, float) and math.isfinite(deadline)
                     and type(authorization_id) is int and authorization_id > 0
                     and callable(screen_guard))
        except (OverflowError, ValueError):
            valid = False
        if not valid:
            with self._lock:
                self._interrupt_reason = '连续 W 授权参数无效'
                self._cancel.set()
                self.release_all()
            raise ValueError('需要有限绝对 monotonic 截止、正整数序列 ID 和屏幕门控')
        try:
            with self._lock:
                if self._hold_running or self._pulse_running or self._pulse_deadline is not None:
                    return False
                self._expire_forward_locked()
                if not self._forward_opt_in:
                    self.release_all()
                    self._forward_opt_in = True
                if authorization_id != self._forward_current:
                    if authorization_id <= self._forward_sequence:
                        self._finish_forward_locked('replay_denied')
                        self._up(self.forward_key)
                        return False
                    self._finish_forward_locked('superseded')
                    self._forward_sequence = authorization_id
                    # 淘汰只移除公开历史，不降低防重放高水位。
                    if len(self._forward_records) >= 64:
                        del self._forward_records[next(iter(self._forward_records))]
                    self._forward_records[authorization_id] = dict(
                        deadline=float(deadline), registered_at=time.monotonic(), status='checking',
                        pressed_at=self._pressed_at.get(self.forward_key)
                            if self.forward_key in self._held_keys else None,
                        ended_at=None, released_at=None, release_confirmed=False, reason=None)
                    self._forward_current = authorization_id
                    self._forward_deadline = float(deadline)
                else:
                    self._forward_deadline = min(self._forward_deadline, float(deadline))
                    self._forward_records[authorization_id]['deadline'] = self._forward_deadline
                # 已持 W 的更短许可先安装，再允许耗时 guard 运行。
                if not self._forward_valid_locked(authorization_id) or not self._verify_locked():
                    return False
            if not self._check_screen_guard(screen_guard):
                return False
            with self._lock:
                if (not self._forward_valid_locked(authorization_id)
                        or not self._verify_locked(refresh=True)):
                    return False
                for held in sorted(self._held_keys.difference((self.forward_key, self._sprint_owned_key))):
                    self._up(held)
                self._direction_mode = True
                if not self._down(self.forward_key):
                    self._finish_forward_locked('dispatch_denied')
                    if self._interrupt_reason:
                        self._cancel.set()
                        self.release_all()
                    return False
                record = self._forward_records[authorization_id]
                record['pressed_at'] = self._pressed_at[self.forward_key]
                record['status'] = 'active'
                return (self._forward_valid_locked(authorization_id)
                        and self._verify_locked() and self.forward_key in self._held_keys)
        except Exception:
            with self._lock:
                self._interrupt_reason = self._interrupt_reason or '连续 W 授权派发异常'
                self._cancel.set()
                self.release_all()
            raise

    def forward_authorization_snapshot(self, authorization_id=None):
        """返回不可变 receipt；默认最新 ID，淘汰/未知返回 None，不续心跳。"""
        with self._lock:
            self._expire_forward_locked()
            self._verify_locked()
            key = self._forward_sequence if authorization_id is None else authorization_id
            record = self._forward_records.get(key)
            if record is None:
                return None
            now = time.monotonic()
            start = record['pressed_at']
            confirmed = record['release_confirmed']
            tail = record['released_at'] if confirmed else now
            late = max(0., tail - record['deadline']) if start is not None else 0.
            return ForwardAuthorizationReceipt(
                key, **record, sampled_at=now,
                forward_owned=self.forward_key in self._held_keys,
                late_seconds=late)

    def _allowed(self):
        return not self._cancel.is_set() and game_input_allowed(self.task)

    def _verify_locked(self, *, refresh=False):
        self._expire_forward_locked()
        self._expire_sprint_locked()
        now = time.monotonic()
        reason = None
        if not self._allowed():
            reason = "输入门控拒绝（失去前台/暂停/禁用/退出/取消）"
        elif self._held_keys and now - self._verified_at > self.HEARTBEAT_SECONDS:
            reason = "看门狗心跳超时"
        if reason:
            self._interrupt_reason = self._interrupt_reason or reason
            self._cancel.set()
            self.release_all()
            return False
        # 心跳/取消先判定，不能用到期松键掩盖已经发生的安全门控失败。
        self._expire_hold_locked()
        if self._cancel.is_set():
            return False
        if refresh:
            self._verified_at = now
        return True

    def verify(self):
        """Legacy pulse heartbeat; continuous movement requires a fresh guard."""
        with self._lock:
            return self._verify_locked(refresh=not self._direction_mode)

    @property
    def interruption_reason(self):
        with self._lock:
            return self._interrupt_reason

    def _watch_input(self):
        # 计划释放裕度（planned release margin）+ 派发偏差：看门狗的独立提前
        # 松键必须早于硬墙，否则与 finally 的正常释放竞争并抢先锁定误判。
        # 硬墙判定带 50ms 宽容差：释放包络恰好在墙上（调度抖动）不属于超时，
        # 只有明确越墙才取消控制器——取消是永久的，误取消会杀掉后续所有脉冲。
        while not self._done.wait(0.01):
            with self._lock:
                if not self._verify_locked():
                    return
                now = time.monotonic()
                if (self._pulse_deadline is not None and self._held_keys
                        and now >= self._pulse_deadline + 0.05):
                    self._interrupt_reason = self._interrupt_reason or "超过按键硬性时限"
                    self._cancel.set()
                    self.release_all()
                    return
                if (self._release_deadline is not None and now >= self._release_deadline
                        and self._pulse_deadline is not None):
                    # Planned release is not a heartbeat renewal or hard fault.
                    if self._pulse_deadline - now <= 0.02:
                        continue
                    self.release_all()

    def _check_pulse_dispatch_locked(self, record, *, after_send=False):
        """准入和持键分别限时；检查只读截止，不给慢发送或后续键续期。"""
        now = time.monotonic()
        reason = None
        # send/门控自身可能阻塞；先保留硬取消和心跳，再判断计划松键。
        if (self._cancel.is_set() or not self.task.enabled or self.task.executor.paused
                or self.task.executor.exit_event.is_set()):
            reason = "输入门控拒绝（暂停/禁用/退出/取消）"
            self._cancel.set()
        elif self._held_keys and now - self._verified_at > self.HEARTBEAT_SECONDS:
            reason = "看门狗心跳超时"
            self._cancel.set()
        elif record['pressed_at'] is None:
            if now >= record['admission_deadline']:
                reason = "按键脉冲准入超过时限"
        elif record['first_key'] not in self._held_keys:
            reason = "按键脉冲已被释放"
        elif now > self._pulse_deadline:
            reason = "超过按键硬性时限"
            self._cancel.set()
        elif now >= self._release_deadline:
            reason = ("按键派发返回超过计划松键时限" if after_send
                      else "按键派发超过计划松键时限")
        if reason is not None:
            self._interrupt_reason = self._interrupt_reason or reason
            self.release_all()
            return None
        return now

    def _down(self, key, *, hold_record=None, pulse_record=None):
        with self._lock:
            if self._hold_running and (hold_record is not self._hold_record
                                       or key != self._hold_owned_key):
                return False
            sprint_dispatch = key == self._sprint_owned_key
            if not self.verify():
                return False
            if hold_record is not None and (hold_record is not self._hold_record
                                            or hold_record['reason'] is not None
                                            or key != self._hold_owned_key):
                return False
            if sprint_dispatch and (self._sprint_deadline is None
                                    or time.monotonic() >= self._sprint_deadline):
                self.stop_sprint('deadline_expired')
                return False
            if (key == self.forward_key and self._forward_opt_in and not self._pulse_running
                    and not self._forward_valid_locked(self._forward_current)):
                return False
            if self._sprint_deadline is not None and key not in (self.forward_key, self._sprint_owned_key):
                if not self.stop_sprint('direction_changed'):
                    return False
            dispatch_at = None
            if pulse_record is not None:
                dispatch_at = self._check_pulse_dispatch_locked(pulse_record)
                if dispatch_at is None:
                    return False
            elif (self._release_deadline is not None and time.monotonic() >= self._release_deadline):
                self._interrupt_reason = self._interrupt_reason or "按键派发超过计划松键时限"
                self.release_all()
                return False
            if key not in self._held_keys:
                # Record ownership before sending so exceptions still get cleanup.
                self._held_keys.add(key)
                try:
                    self._pressed_at[key] = dispatch_at if pulse_record is not None else time.monotonic()
                    if pulse_record is not None and pulse_record['pressed_at'] is None:
                        # 首次发送前固定两个物理截止；发送耗时、第二键都消耗同一窗口。
                        pulse_record['pressed_at'] = self._pressed_at[key]
                        self._release_deadline = self._pressed_at[key] + pulse_record['duration']
                        self._pulse_deadline = self._pressed_at[key] + pulse_record['max_wall_seconds']
                    if hold_record is not None:
                        hold_record['pressed_at'] = self._pressed_at[key]
                        hold_record['release_confirmed'] = False
                        self._hold_deadline = self._pressed_at[key] + hold_record['requested']
                    if key == self._sprint_owned_key:
                        self._sprint_record['pressed_at'] = self._pressed_at[key]
                        self._sprint_record['release_confirmed'] = False
                        self._sprint_last_at = self._pressed_at[key]
                    if key == self.forward_key and self._forward_current is not None:
                        self._forward_records[self._forward_current]['pressed_at'] = self._pressed_at[key]
                    self._released_at.pop(key, None)
                    self._sync_direction_locked(self._pressed_at[key])
                    if self.task.executor.interaction.send_key_down(key, activate=False) is False:
                        self._interrupt_reason = "按下键派发被拒绝"
                        if hold_record is not None:
                            self._cancel.set()
                        self.release_all()
                        return False
                except Exception:
                    if hold_record is not None:
                        self._interrupt_reason = self._interrupt_reason or "持键派发异常"
                        self._cancel.set()
                    self.release_all()
                    raise
            if pulse_record is not None:
                # 先处理慢返回，不能等下一次可能阻塞的门控才松键；不刷新心跳。
                if self._check_pulse_dispatch_locked(pulse_record, after_send=True) is None:
                    return False
            if self._watcher is None:
                self._watcher = threading.Thread(target=self._watch_input, daemon=True)
                self._watcher.start()
            # 键盘调用自身也可能阻塞；返回后不能给晚到的 down 重开一个 duration。
            if hold_record is not None:
                if not self._verify_locked():
                    return False
                if hold_record['reason'] == 'deadline_expired':
                    self._interrupt_reason = '持键派发超过截止'
                    self._cancel.set()
                    self.release_all()
                    return False
            return True

    def _up(self, key):
        with self._lock:
            if key == self.forward_key:
                self._finish_forward_locked('stopped')
                if self._sprint_deadline is not None:
                    self.stop_sprint(self._interrupt_reason or 'forward_stopped')
            if key in self._held_keys:
                # BaseTask.send_key_up blocks cleanup when paused/disabled.
                if self.task.executor.interaction.send_key_up(key) is False:
                    self._interrupt_reason = "松开键派发被拒绝；未确认松键"
                    self._cancel.set()
                    raise RuntimeError(self._interrupt_reason)
                self._released_at[key] = time.monotonic()
                self._held_keys.remove(key)
                if key == self._hold_owned_key:
                    self._hold_record['released_at'] = self._released_at[key]
                    self._hold_record['release_confirmed'] = True
                    self._hold_record['reason'] = (self._interrupt_reason
                                                   or self._hold_record['reason'] or 'stopped')
                    self._hold_deadline = None
                    self._hold_owned_key = None
                if key == self._sprint_owned_key:
                    self._sprint_record['released_at'] = self._released_at[key]
                    self._sprint_record['release_confirmed'] = True
                    if self._sprint_record['expired_reason'] is None:
                        self._sprint_record['expired_reason'] = self._interrupt_reason or 'stopped'
                    self._sprint_deadline = None
                    self._sprint_owned_key = None
                else:
                    self.motion_epoch += 1
                if key == self.forward_key:
                    for record in self._forward_records.values():
                        if record['pressed_at'] is not None and not record['release_confirmed']:
                            record['released_at'] = self._released_at[key]
                            record['release_confirmed'] = True
                self._sync_direction_locked(self._released_at[key])

    def _direction_keys(self, direction):
        return tuple(self.forward_key if key == "W" else key.lower() for key in direction)

    def _physical_direction_locked(self):
        keys = frozenset(self._held_keys)
        # 只忽略本接口实际派发并仍拥有的辅助键，失败释放的尾账也不能丢。
        if self._sprint_owned_key in keys and self._sprint_record['pressed_at'] is not None:
            keys = keys.difference((self._sprint_owned_key,))
        for direction in self.DIRECTIONS:
            if frozenset(self._direction_keys(direction)) == keys:
                return direction
        return None

    def _queue_direction_locked(self, now, *, ended=False):
        if self._direction is None:
            return
        end = max(self._direction_sampled, now)
        if end > self._direction_sampled or ended:
            self._direction_pending.append(DirectionMotion(
                self._direction, self._direction_epoch, self._direction_previous,
                self._direction_started, end,
                self._direction_sampled - self._direction_started,
                end - self._direction_started, end - self._direction_sampled,
                ended_at=end if ended else None,
                interruption_reason=self._interrupt_reason))
        self._direction_sampled = end

    def _sync_direction_locked(self, now):
        if not self._direction_mode:
            return
        direction = self._physical_direction_locked()
        if direction == self._direction:
            return
        previous = self._direction or self._direction_previous
        self._queue_direction_locked(now, ended=True)
        self._direction = direction
        self._direction_previous = previous
        self._direction_started = self._direction_sampled = now if direction else None
        self._direction_epoch += 1

    def refresh_direction(self, *, screen_guard):
        """Renew only after a caller-owned fresh world/flight check.

        Capture runs outside the lock so blocked capture cannot prevent the
        watchdog from releasing. A late successful check never revives expiry.
        """
        if not callable(screen_guard):
            raise ValueError("连续移动需要屏幕门控")
        with self._lock:
            if self._hold_running or not self._verify_locked():
                return False
        if not self._check_screen_guard(screen_guard):
            return False
        with self._lock:
            return not self._hold_running and self._verify_locked(refresh=True)

    def start_direction(self, key, *, screen_guard):
        """Hold one of eight fixed-camera axes; preserve common physical keys."""
        if key not in self.DIRECTIONS:
            raise ValueError("连续移动方向无效")
        with self._lock:
            if self._hold_running:
                return False
            if key != 'W' and (self._sprint_deadline is not None or self._sprint_owned_key is not None):
                if not self.stop_sprint('direction_changed'):
                    return False
            if self._forward_opt_in:
                if 'W' in key:
                    return False
                # 换方向必须先松 W，再运行可能阻塞的屏幕守卫。
                self._up(self.forward_key)
        if not self.refresh_direction(screen_guard=screen_guard):
            return False
        with self._lock:
            if self._hold_running or not self._verify_locked() or self._pulse_deadline is not None:
                return False
            requested = self._direction_keys(key)
            if not self._direction_mode:
                self.release_all()
                if self._held_keys:
                    return False
                self._direction_previous = None
                self._direction_mode = True
            try:
                # All obsolete/conflicting keys are up before any new key-down.
                for held in sorted(self._held_keys.difference((*requested, self._sprint_owned_key))):
                    self._up(held)
                for wanted in requested:
                    if wanted not in self._held_keys and not self._down(wanted):
                        self._cancel.set()
                        self.release_all()
                        return False
                return self._verify_locked() and self._direction == key
            except Exception:
                self.release_all()
                raise

    @property
    def direction_held(self):
        with self._lock:
            return self._direction if self._verify_locked() else None

    def stop_direction(self):
        self.release_all()

    def drain_direction_motion(self):
        """Consume disjoint actual intervals, including processing/release tails.

        Reading never renews the heartbeat. The caller owns re-localization and
        must consume all items (axis switches can include short cardinal gaps).
        """
        with self._lock:
            self._verify_locked()
            self._queue_direction_locked(time.monotonic())
            result = []
            for item in self._direction_pending:
                keys = self._direction_keys(item.key)
                released = [self._released_at.get(key) for key in keys]
                confirmed = (item.ended_at is not None and all(
                    key not in self._held_keys and stamp is not None and stamp >= item.pressed_at
                    for key, stamp in zip(keys, released)))
                result.append(DirectionMotion(
                    item.key, item.epoch, item.previous_key, item.pressed_at,
                    item.sampled_at, item.elapsed_before, item.elapsed_after,
                    item.held_seconds, item.ended_at,
                    max(released) if confirmed else None, confirmed,
                    item.interruption_reason or self._interrupt_reason))
            self._direction_pending.clear()
            return tuple(result)

    def start_forward(self):
        with self._lock:
            if self._forward_opt_in:
                return False
            return self._down(self.forward_key)

    def stop_forward(self):
        self._up(self.forward_key)

    @property
    def forward_held(self):
        with self._lock:
            return self._verify_locked() and self.forward_key in self._held_keys

    def turn(self, yaw_error_deg, turn_gain=1.8, deadzone_deg=2.0, max_delta=8.0):
        self.stop_forward()
        if not self.verify():
            return 0.0
        values = (yaw_error_deg, turn_gain, deadzone_deg, max_delta)
        if not all(math.isfinite(float(v)) for v in values):
            return 0.0
        if abs(yaw_error_deg) <= max(0, deadzone_deg):
            return 0.0
        bound = max(0, min(8, int(max_delta)))
        delta = max(-bound, min(bound, -round(yaw_error_deg * max(0, turn_gain))))
        if delta:
            self.task.active_and_send_mouse_delta(delta, 0, activate=False, steps=TURN_STEPS)
        return float(delta)

    # Windows"增强指针精度"（MouseSpeed=1, Threshold 6/10）会把 mouse_event 相对位移
    # 按加速曲线放大（>10px 部分约 2 倍）：298px 请求实际生效 ~585px，镜头转过头 2 倍。
    # 发送转向期间临时关闭加速，发完立即恢复原值（2026-10-05 run 0743962b 实测失控根因）。
    _SPI_GETMOUSE = 0x0003
    _SPI_SETMOUSE = 0x0004
    _SPIF_UPDATEINIFILE = 0x01
    _SPIF_SENDCHANGE = 0x02

    @staticmethod
    def _read_pointer_acceleration():
        """Return the raw 3-tuple int array for SPI_GETMOUSE, or None on failure."""
        import ctypes
        arr = (ctypes.c_int * 3)()
        if not ctypes.windll.user32.SystemParametersInfoW(FlightController._SPI_GETMOUSE, 0, arr, 0):
            return None
        return list(arr)

    @staticmethod
    def _write_pointer_acceleration(values):
        import ctypes
        arr = (ctypes.c_int * 3)(*values)
        # 仅本次派发临时生效，不写用户持久设置、不向全部窗口广播变更。
        return bool(ctypes.windll.user32.SystemParametersInfoW(
            FlightController._SPI_SETMOUSE, 0, arr, 0))

    def _reject_yaw(self, status):
        self.last_yaw_dispatch['status']=status
        self.last_yaw_dispatch['reason']=self._interrupt_reason or status
        self.last_yaw_dispatch['elapsed_seconds']=time.perf_counter()-self.last_yaw_dispatch['at']
        return False

    def camera_yaw(self, pixels, *, screen_guard):
        """所有移动键释放且世界/输入门通过后派发，失败阶段单独留证据。"""
        if (isinstance(pixels,bool) or not isinstance(pixels,int)
                or not 0<abs(pixels)<=2000 or not callable(screen_guard)):
            raise ValueError('镜头转向需要 2000 像素以内的非零整数和屏幕门控')
        if self._forward_opt_in:
            return self._camera_yaw_opt_in(pixels, screen_guard, moving=False)
        self.last_yaw_dispatch={'at':time.perf_counter(),'mouse_dx':pixels,'mode':'stopped','status':'checking'}
        with self._lock:
            if self._held_keys or not self._verify_locked():
                return self._reject_yaw('movement_or_input_gate_denied')
        if not self._check_screen_guard(screen_guard):
            return self._reject_yaw('screen_guard_denied')
        with self._lock:
            if (self._forward_opt_in or self._held_keys or not self._verify_locked()
                    or not game_input_allowed(self.task)):
                return self._reject_yaw('input_gate_denied')
            return self._dispatch_yaw(pixels)

    def camera_yaw_moving(self, pixels, *, screen_guard):
        """持续W期间的有界派发，守卫/看门狗拒绝不伪装成鼠标符号问题。"""
        if (isinstance(pixels,bool) or not isinstance(pixels,int)
                or not 0<abs(pixels)<=2000 or not callable(screen_guard)):
            raise ValueError('镜头转向需要 2000 像素以内的非零整数和屏幕门控')
        if self._forward_opt_in:
            return self._camera_yaw_opt_in(pixels, screen_guard, moving=True)
        self.last_yaw_dispatch={'at':time.perf_counter(),'mouse_dx':pixels,'mode':'moving','status':'checking'}
        with self._lock:
            if self.forward_key not in self._held_keys or not self._verify_locked():
                return self._reject_yaw('forward_or_input_gate_denied')
        if not self._check_screen_guard(screen_guard):
            return self._reject_yaw('screen_guard_denied')
        with self._lock:
            if (self._forward_opt_in or self.forward_key not in self._held_keys
                    or not self._verify_locked() or not game_input_allowed(self.task)):
                return self._reject_yaw('input_gate_denied')
            return self._dispatch_yaw(pixels)

    def _camera_yaw_opt_in(self, pixels, screen_guard, *, moving):
        # 锁序固定为 yaw IO -> 状态；watchdog 从不等待 yaw IO 锁。
        with self._yaw_io_lock:
            self.last_yaw_dispatch = dict(at=time.perf_counter(), mouse_dx=pixels,
                                          mode='moving' if moving else 'stopped', status='checking')
            with self._lock:
                authorization_id = self._forward_current

            def permission():
                with self._lock:
                    if not self._verify_locked() or not game_input_allowed(self.task):
                        return False
                    if moving:
                        return (self._forward_valid_locked(authorization_id)
                                and self.forward_key in self._held_keys)
                    return not self._held_keys

            if not permission():
                return self._reject_yaw('forward_or_input_gate_denied')
            if not self._check_screen_guard(screen_guard):
                return self._reject_yaw('screen_guard_denied')
            if not permission():
                return self._reject_yaw('input_gate_denied')
            # 指针读写/鼠标调用可能阻塞，此处绝不持状态锁。
            return self._dispatch_yaw(pixels, permission=permission)

    def _fail_yaw(self, reason):
        with self._lock:
            self._interrupt_reason = reason
            self._cancel.set()
            self.release_all()

    def _dispatch_yaw(self, pixels, *, permission=None):
        """已有权限/持键门控之后派发；临时鼠标设置及时恢复，留下逐阶段时延。"""
        started=time.perf_counter()
        previous=getattr(self,'last_yaw_dispatch',{})
        mode=previous.get('mode') if isinstance(previous,dict) else None
        self.last_yaw_dispatch={'at':started, 'mouse_dx':pixels, 'status':'dispatching', 'mode':mode,
            'pointer_read_seconds':0., 'pointer_adjust_seconds':0., 'mouse_send_seconds':0.,
            'pointer_restore_seconds':0., 'persistent_pointer_change':False}
        info=self.last_yaw_dispatch
        saved=None
        adjusted=False
        restore_needed=False
        accepted=False
        restored=True
        try:
            tick=time.perf_counter()
            saved=self._read_pointer_acceleration()
            info['pointer_read_seconds']=time.perf_counter()-tick
            if (not isinstance(saved,(list,tuple)) or len(saved)!=3
                    or any(type(v) is not int for v in saved)):
                info['status']='pointer_read_failed'
                self._fail_yaw('镜头鼠标设置不可用')
                return False
            if saved[2]!=0:
                tick=time.perf_counter()
                restore_needed=True
                adjusted=self._write_pointer_acceleration([0,0,0]) is True
                info['pointer_adjust_seconds']=time.perf_counter()-tick
                if not adjusted:
                    info['status']='pointer_adjust_failed'
                    self._fail_yaw('镜头鼠标调整未确认')
                    return False
            if permission is not None and not permission():
                info['status']='authorization_or_input_gate_denied'
                return False
            tick=time.perf_counter()
            try:
                accepted=self.task.active_and_send_mouse_delta(
                    pixels,0,activate=False,steps=TURN_STEPS)
            finally:
                info['mouse_send_seconds']=time.perf_counter()-tick
        except Exception:
            info['status']='dispatch_raised'
            self._fail_yaw('镜头转向派发出错')
            raise
        finally:
            if restore_needed:
                tick=time.perf_counter()
                try:
                    restored=self._write_pointer_acceleration(saved) is True
                except Exception:
                    restored=False
                info['pointer_restore_seconds']=time.perf_counter()-tick
                if not restored:
                    info['status']='pointer_restore_failed'
                    self._fail_yaw('镜头鼠标恢复未确认')
            info['elapsed_seconds']=time.perf_counter()-started
            info['pointer_adjusted']=adjusted
        with self._lock:
            # 鼠标已确认的实际转向不能因正常 W 截止伪报为未派发。
            verified = self._verify_locked()
            if permission is not None and not permission():
                info['authorization_ended'] = True
                if self.forward_key not in self._held_keys:
                    info['mode'] = 'stopped'
        if accepted is not True or not restored or not verified:
            info['status']=info['status'] if info['status']!='dispatching' else 'unconfirmed'
            self._fail_yaw(self._interrupt_reason or '镜头转向派发未确认')
            return False
        info['status']='dispatched'
        return True

    def _check_screen_guard(self, screen_guard):
        """Run capture checks on the task thread, never on the input watchdog.

        A rejected/failed probe permanently cancels this controller. The watchdog
        still releases if capture blocks longer than its heartbeat allowance.
        """
        if screen_guard is None:
            return True
        failure = None
        try:
            accepted = bool(screen_guard())
        except Exception as exc:
            failure = f'屏幕门控异常：{type(exc).__name__}: {exc}'[:400]
            accepted = False
        if not accepted:
            with self._lock:
                self._interrupt_reason = self._interrupt_reason or failure or "屏幕门控拒绝（画面未知/加载中/探测过旧）"
                self._cancel.set()
                self.release_all()
        return accepted

    def _finish_hold_locked(self, reason):
        record = self._hold_record
        if record is None:
            return True
        record['reason'] = record['reason'] or reason
        self._hold_deadline = None
        key = self._hold_owned_key
        if key is None:
            return record['release_confirmed']
        try:
            self._up(key)
        except Exception:
            self._interrupt_reason = self._interrupt_reason or '持键松开未确认'
            record['reason'] = self._interrupt_reason
            self._cancel.set()
            self.release_all()
            return False
        self._hold_owned_key = None
        return record['release_confirmed']

    def _expire_hold_locked(self):
        if self._hold_deadline is not None and time.monotonic() >= self._hold_deadline:
            # 正常截止只释放本次拥有的单键，不取消控制器、不续心跳。
            self._finish_hold_locked('deadline_expired')

    def hold_snapshot(self):
        """最新 hold 的不可变回执；未请求为 None，读取不续心跳。

        正常截止 reason 为 deadline_expired，旧任务循环提前正常结束为
        completed。其它 reason 表示拒绝、中断或释放失败；保留实际尾延迟。
        """
        with self._lock:
            self._verify_locked()
            record = self._hold_record
            if record is None:
                return None
            start = record['pressed_at']
            end = record['released_at'] if record['release_confirmed'] else time.monotonic()
            held = max(0., end - start) if start is not None else 0.
            return HoldReceipt(**record, held_seconds=held)

    @property
    def last_hold(self):
        return self.hold_snapshot()

    def hold(self, key, duration, *, screen_guard=None):
        """同步单键 API；独立 watchdog 截止从实际 down 派发时刻起算。"""
        try:
            valid = (isinstance(key, str) and bool(key.strip())
                     and type(duration) in (int, float) and math.isfinite(duration) and duration > 0)
        except (OverflowError, TypeError, ValueError):
            valid = False
        if not valid:
            return False
        with self._lock:
            if (self._hold_running or self._hold_owned_key is not None
                    or self._direction_mode or self._forward_current is not None
                    or self._sprint_deadline is not None or self._sprint_owned_key is not None
                    or self._pulse_running or self._pulse_deadline is not None
                    or self._release_deadline is not None
                    or (key == self.forward_key and self._forward_opt_in)):
                return False
            # 旧 start_forward()+sprint() 允许单独借用 Shift；其余已有键不能抢占。
            legacy_sprint = (key == self.sprint_key and self._sprint_key_valid()
                             and not self._forward_opt_in and self._held_keys == {self.forward_key})
            if self._held_keys and not legacy_sprint:
                return False
            record = dict(key=key, requested=float(duration), pressed_at=None,
                          released_at=None, release_confirmed=True, reason=None)
            self._hold_record = record
            self._hold_running = True
        try:
            if not self._check_screen_guard(screen_guard):
                return False
            with self._lock:
                if not self._verify_locked() or record['reason'] is not None:
                    return False
                self._hold_owned_key = key
                if not self._down(key, hold_record=record):
                    self._interrupt_reason = self._interrupt_reason or '持键派发被拒绝'
                    self._cancel.set()
                    self.release_all()
                    return False
                # down 的耗时已计入截止；晚返回的派发已由 _verify_locked 松开。
                remaining = max(0., record['pressed_at'] + duration - time.monotonic())
            if remaining > 0 and record['reason'] is None:
                for _ in self.task.loop(time_out=remaining, yield_frame=False, raise_if_time_out=False):
                    with self._lock:
                        if not self._verify_locked():
                            return False
                        if record['reason'] is not None:
                            break
                    # 截屏和任务循环均在锁外；阻塞期间 watchdog 仍可到期松键。
                    if not self._check_screen_guard(screen_guard):
                        return False
                    with self._lock:
                        if not self._verify_locked(refresh=True):
                            return False
                        if record['reason'] is not None:
                            break
                        remaining = self._hold_deadline - time.monotonic()
                    if remaining > 0:
                        time.sleep(min(.02, remaining))
            with self._lock:
                if not self._verify_locked():
                    return False
                if record['reason'] is None and not self._finish_hold_locked('completed'):
                    return False
                return (self._verify_locked() and record['release_confirmed']
                        and record['reason'] in ('completed', 'deadline_expired'))
        except Exception:
            with self._lock:
                self._interrupt_reason = self._interrupt_reason or '持键等待或派发异常'
                record['reason'] = self._interrupt_reason
                self._cancel.set()
                self.release_all()
            raise
        finally:
            with self._lock:
                self._finish_hold_locked(self._interrupt_reason or 'stopped')
                self._hold_running = False

    def cardinal_pulse(self, key, duration, *, max_wall_seconds=0.5, first_test=False, cruise_test=False,
                       screen_guard=None):
        """Single key: normal .5s, W/D observation 1s, opt-in cruise test 2s.

        Actual dispatch-to-release time is returned, never the requested time.
        Watchdog also releases during a paused/blocking task loop. Scheduler or
        dispatch overruns are rejected rather than used as calibration evidence.
        首次派发准入预算独立为 max_wall_seconds；物理截止从首 send 前起算。
        """
        if first_test and cruise_test:
            raise ValueError("按键脉冲模式冲突")
        cap = 2.0 if cruise_test else (1.0 if first_test else .5)
        keys = ("W", "D") if first_test else ("W", "A", "S", "D")
        if key not in keys or not math.isfinite(duration) or not 0 < duration <= cap:
            raise ValueError("单方向脉冲时长或按键无效")
        return self._owned_pulse(tuple(key.lower()), duration, max_wall_seconds=max_wall_seconds,
                                 cruise_test=cruise_test, screen_guard=screen_guard, cap=cap)

    def diagonal_pulse(self, keys, duration, *, max_wall_seconds=2.0, screen_guard=None):
        """Simultaneous owned pair; normalized speed is an unverified caller prior."""
        if keys not in ("WA", "WD", "SA", "SD"):
            raise ValueError("斜向按键组合无效")
        if not math.isfinite(duration) or not 0 < duration <= 2:
            raise ValueError("斜向脉冲时长无效")
        return self._owned_pulse(tuple(keys.lower()), duration, max_wall_seconds=max_wall_seconds,
                                 cruise_test=True, screen_guard=screen_guard, cap=2.0)

    def _owned_pulse(self, keys, duration, *, max_wall_seconds, cruise_test, screen_guard, cap):
        requested_at = time.monotonic()
        with self._lock:
            self._expire_forward_locked()
            if self._hold_running or self._forward_current is not None or self._pulse_running:
                return None
            self._pulse_running = True
        try:
            return self._run_owned_pulse(keys, duration, max_wall_seconds=max_wall_seconds,
                                         cruise_test=cruise_test, screen_guard=screen_guard, cap=cap,
                                         requested_at=requested_at)
        finally:
            with self._lock:
                self._pulse_running = False

    def _run_owned_pulse(self, keys, duration, *, max_wall_seconds, cruise_test, screen_guard, cap,
                         requested_at):
        self.release_all()
        with self._lock:
            if self._held_keys:
                raise RuntimeError("上一次松键未确认")
        if not math.isfinite(max_wall_seconds) or not 0 < duration <= max_wall_seconds <= cap:
            raise ValueError("脉冲时间上限无效")
        requested = duration
        # Planned release is separate from the hard bound. Reserve 30ms for
        # cruise scheduling; this is best effort, never a real-time guarantee.
        margin = .03 if cruise_test else .02
        duration = min(duration, max_wall_seconds - margin)
        if cruise_test:
            duration = min(max(.001, requested - margin), max_wall_seconds - margin)
        if duration <= 0:
            raise ValueError("脉冲时间上限必须大于松键余量")
        with self._lock:
            self.last_pulse = None
            self._interrupt_reason = None
            self._pulse_early_release = 0.
            for key in keys:
                self._pressed_at.pop(key, None)
                self._released_at.pop(key, None)
        # 准入包含锁等待/松旧键/画面与前台检查，固定预算与物理硬墙等长但独立。
        # 只有首次 send 前才能建立物理时窗；过期准入不重试、不补发。
        pulse_record = dict(admission_deadline=requested_at + max_wall_seconds,
                            first_key=keys[0], pressed_at=None, duration=duration,
                            max_wall_seconds=max_wall_seconds)
        try:
            guard_ok = self._check_screen_guard(screen_guard)
            if not guard_ok or not all(self._down(key, pulse_record=pulse_record) for key in keys):
                self._interrupt_reason = self._interrupt_reason or (
                    "输入门控拒绝（暂停/禁用/退出/取消）" if self._cancel.is_set()
                    else "输入门控拒绝或派发被拒绝")
            else:
                # 计划/硬截止已在首键 send 前设置；此处绝不从 send 返回时重基。
                # Guard 周期预算：一次截屏 guard 可耗 ~60ms。剩余不足预算时
                # 跳过"截屏"，但保留轻量门禁检查——暂停/失焦必须立即松键，
                # 不能被预算吞掉。guard 的意义在按键期间持续确认屏幕状态。
                GUARD_BUDGET = .08
                remaining = max(0., self._release_deadline - time.monotonic())
                for _ in self.task.loop(time_out=remaining, yield_frame=False, raise_if_time_out=False):
                    with self._lock:
                        if not all(key in self._held_keys for key in keys):
                            break
                        remaining = self._release_deadline - time.monotonic()
                    if remaining <= GUARD_BUDGET:
                        # 轻量门禁仍须检查：暂停/退出/失焦立即中断。
                        if not self._allowed():
                            self._interrupt_reason = self._interrupt_reason or "脉冲期间输入门控拒绝"
                            break
                        # 不睡到计划时刻：Windows 调度抖动会把"贴线释放"推迟
                        # 60ms+ 越过硬墙（实测 D 脉冲 2.063s）。提前量按脉冲长度
                        # 比例计算（25%，上限 60ms）——长巡航脉冲提前 60ms 释放，
                        # 短脉冲不受影响；少按的裕度换取永不过墙。
                        # 极短脉冲（<= GUARD_BUDGET）抖动绝对量本来就小，
                        # 不做提前，保持原时长。
                        early = min(.06, duration * .25) if duration > GUARD_BUDGET else 0.
                        self._pulse_early_release = early
                        time.sleep(max(0., remaining - early))
                        break
                    if not self._check_screen_guard(screen_guard) or not self.verify():
                        self._interrupt_reason = self._interrupt_reason or "脉冲期间输入门控拒绝"
                        break
                    time.sleep(min(.01, max(0., self._release_deadline - GUARD_BUDGET - time.monotonic())))
        except Exception as exc:
            self._interrupt_reason = f"按键脉冲异常：{type(exc).__name__}: {exc}"
            raise
        finally:
            try:
                self.release_all()
            finally:
                with self._lock:
                    starts = [self._pressed_at[k] for k in keys if k in self._pressed_at]
                    releases = [self._released_at[k] for k in keys if k in self._pressed_at and k in self._released_at]
                # Envelope covers the first dispatch through the last release,
                # including pair dispatch skew. Never hide a still-held member.
                start = min(starts) if starts else None
                released = max(releases) if releases and len(releases) == len(starts) else None
                held = (released if released is not None else time.monotonic()) - start if start is not None else 0.0
                reason = self._interrupt_reason
                if start is not None and released is None:
                    reason = "未确认松键；持键时长只是下限"
                elif held > max_wall_seconds:
                    reason = "超过按键硬性时限"
                elif (held <= max_wall_seconds
                      and reason == "超过按键硬性时限"):
                    # Watchdog raced the finally release: the envelope is
                    # inside the wall, so the latched reason was a false
                    # failure. The held evidence stands, no interruption.
                    reason = None
                elif not self._allowed():
                    reason = reason or "input gate denied at release"
                quality = "within_tolerance"
                # 提前释放（防越墙裕度）是有意为之：容差计入本脉冲的 early 量；
                # 双键 envelope 天然比单键宽（dispatch+release 各 ~20ms）。
                # 短校正段（<=0.5s）被 guard 挤占后 held 波动大，容差放宽到 0.15s
                # ——扫描语义下少按 0.1s 无影响，误判中断才是真伤害。
                _early_used = getattr(self, "_pulse_early_release", 0.)
                _pair_slack = .04 if len(keys) == 2 else 0.
                _short_seg = .10 if requested <= .5 else 0.
                if cruise_test and abs(held-requested) > .05 + _early_used + _pair_slack + _short_seg:
                    quality = "schedule_deviation"
                    reason = reason or "planned duration deviation exceeds tolerance"
                self.last_pulse = CardinalPulse(held, released, requested, start, reason, quality,
                                               start is None or released is not None)
                with self._lock:
                    self._pulse_deadline = None
                    self._release_deadline = None
        if self.last_pulse.interruption_reason or not 0 < self.last_pulse.held_seconds <= max_wall_seconds:
            return None
        return self.last_pulse

    def ascend(self, duration, *, screen_guard=None):
        guard = {"screen_guard": screen_guard} if screen_guard is not None else {}
        return self.hold(self.ascend_key, duration, **guard)

    def descend(self, duration):
        return self.hold(self.descend_key, duration)

    def sprint(self, duration, cooldown=None, *, screen_guard=None):
        """旧同步入口：连续纯 W 必须显式门控，辅助键复用专用冲刺所有权。"""
        with self._lock:
            if (self._hold_running or not self._verify_locked() or self._forward_opt_in or self._pulse_running
                    or self._pulse_deadline is not None):
                return False
            direction_mode = self._direction_mode
            if direction_mode and (self._direction != 'W' or not callable(screen_guard)
                                   or type(duration) not in (int, float)
                                   or not 0 < duration <= 1.5):
                return False
        if direction_mode:
            # 守卫耗时消耗原截止，不重基；冷却由专用接口按实际按下时刻记账。
            deadline = time.monotonic() + duration
            if not self.start_sprint_until(deadline, cooldown=cooldown, screen_guard=screen_guard):
                return False
            with self._lock:
                record = self._sprint_record
            try:
                last_guard = time.monotonic()
                for _ in self.task.loop(time_out=max(0., deadline - last_guard),
                                        yield_frame=False, raise_if_time_out=False):
                    with self._lock:
                        if self._sprint_record is not record or not self._verify_locked():
                            return False
                        if self._sprint_deadline is None:
                            break
                    if time.monotonic() - last_guard >= .2:
                        if not self.refresh_direction(screen_guard=screen_guard):
                            return False
                        last_guard = time.monotonic()
                    remaining = deadline - time.monotonic()
                    if remaining <= 0:
                        break
                    time.sleep(min(.02, remaining))
                with self._lock:
                    snapshot = self.sprint_snapshot()
                    success = (self._sprint_record is record and self._verify_locked()
                               and (snapshot.sprint_owned or snapshot.expired_reason == 'deadline_expired'))
                    # 与旧 hold 一致：任务循环正常结束即可收尾，但必须确认辅助键已松。
                    if not success or not self.stop_sprint():
                        return False
                    snapshot = self.sprint_snapshot()
                    return (self._verify_locked() and snapshot.release_confirmed
                            and not snapshot.sprint_owned)
            except Exception:
                with self._lock:
                    self._interrupt_reason = self._interrupt_reason or '旧冲刺等待异常'
                    self._cancel.set()
                    self.release_all()
                raise
            finally:
                with self._lock:
                    # 只清本次借用；重复调用拒绝后也不能松掉别人的辅助键。
                    if self._sprint_record is record:
                        self.stop_sprint()
        cd = self.sprint_cooldown if cooldown is None else cooldown
        if time.monotonic() - self._sprint_last_at < cd:
            return False
        guard = {"screen_guard": screen_guard} if screen_guard is not None else {}
        success = self.hold(self.sprint_key, duration, **guard)
        if success:
            self._sprint_last_at = time.monotonic()
        return success

    def takeoff(self, *, screen_guard=None):
        guard = {"screen_guard": screen_guard} if screen_guard is not None else {}
        if self.takeoff_mode == TAKEOFF_HOLD:
            return self.hold(self.takeoff_key, self.takeoff_hold_seconds, **guard)
        for _ in range(2):
            if not self.hold(self.takeoff_key, TAKEOFF_PRESS_TIME, **guard):
                return False
            time.sleep(TAKEOFF_DOUBLE_PRESS_GAP)
        return True

    def dismount(self, *, screen_guard=None):
        """点一下 T 解除骑乘。只在确认正在飞行时调用（起飞仍用空格）。"""
        guard = {"screen_guard": screen_guard} if screen_guard is not None else {}
        return self.hold(self.dismount_key, DISMOUNT_PRESS_TIME, **guard)

    def release_all(self):
        with self._lock:
            if self._hold_running or self._hold_owned_key is not None:
                self._hold_record['reason'] = (self._interrupt_reason
                    or ('cancelled' if self._cancel.is_set() else self._hold_record['reason'] or 'released_all'))
                self._hold_deadline = None
                if self._hold_owned_key not in self._held_keys:
                    self._hold_owned_key = None
            self._finish_forward_locked('stopped')
            if self._sprint_deadline is not None:
                self._sprint_record['expired_reason'] = self._interrupt_reason or 'released_all'
                self._sprint_deadline = None
            for key in tuple(sorted(self._held_keys)):
                try:
                    self._up(key)
                except Exception:
                    self._interrupt_reason = self._interrupt_reason or "未确认松键"
                    self._cancel.set()
                    logging.getLogger(__name__).exception("Failed to release flight key %s", key)
            if not self._held_keys:
                self._direction_mode = False
            return not self._held_keys

    def close(self):
        with self._lock:
            self._cancel.set()
            self._done.set()
        # Keep ownership on failure; make bounded final retries even if the
        # watchdog already stopped after an input-gate denial.
        released = False
        for attempt in range(3):
            released = self.release_all()
            if released:
                break
            if attempt < 2:
                time.sleep(0.01)
        if self._watcher is not None and self._watcher is not threading.current_thread():
            self._watcher.join(timeout=0.1)
        if not released:
            logging.getLogger(__name__).error("Flight close left owned keys unconfirmed: %s", self._held_keys)
        return released
