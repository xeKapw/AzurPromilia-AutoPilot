"""自研原生引擎运行时：进程内启动 SpecialKiboScanTask 并桥接到 UI。

架构设计：
- 纯自研独立自动化运行时，进程内运行，状态直接由 ``task.info`` 获取。
- 桌面服务通过信号接收引擎快照，绝不直接跨线程修改内部状态。

线程模型：
- boot / start 等阻塞操作（设备发现、OCR 加载）放进专用工作线程执行；
  工作线程入口先 CoInitialize，避免 WGC 截图初始化踩 COM 未初始化。
- 控制操作异步派发，保证主线程界面 60FPS 流畅不卡顿。
"""
from __future__ import annotations

from collections import deque
from contextlib import nullcontext
from copy import deepcopy
import logging
import os
import sys
import threading
import time
import traceback
from pathlib import Path

from skibo.signals import Signal

logger = logging.getLogger(__name__)


def _co_init_thread():
    """工作线程 COM 初始化（STA）。失败不致命——BitBlt/WGC 各有兜底。"""
    try:
        import ctypes
        ctypes.windll.ole32.CoInitializeEx(None, 0x2)  # COINIT_APARTMENTTHREADED
    except Exception:
        pass



class EngineRuntime:
    """引擎生命周期 + 状态快照。

    后台初始化任务、配置与本地OCR，再创建任务运行器；界面明确开始前不执行任务。
    """

    def __init__(self, root: Path):
        self.bootStateChanged = Signal('bootStateChanged')
        self.stateChanged = Signal('stateChanged')
        self.root = Path(root).resolve()
        self.task = None              # SpecialKiboScanTask instance
        self.runner = None            # TaskRunner instance
        self.simulate = False         # --simulate: 不加载引擎，UI 全部可看
        self._boot_thread: threading.Thread | None = None
        self._action_thread: threading.Thread | None = None
        self._lock = threading.RLock()
        self._actions = deque()
        self._start_generation = 0
        self._pending_starts = set()
        self._shutting_down = False
        self._boot_error: str | None = None
        self._waiting_for_map: str | None = None
        self._boot_stage = '未启动'
        self._boot_started_at = None
        self._boot_timed_out = False
        # 便捷计时（暂停累积）
        self._running_since: float | None = None
        self._accumulated = 0.0
        self._panic = None            # PanicHotkey，用户在设置里绑键后才创建

    # ── boot ────────────────────────────────────────────────

    def boot_async(self):
        with self._lock:
            if self._boot_thread is not None or self._shutting_down:
                return
            self._boot_started_at = time.monotonic()
            self._set_boot_stage('正在启动初始化线程…')
            self._boot_thread = threading.Thread(target=self._boot, name='engine-boot', daemon=True)
            self._boot_thread.start()

    def _set_boot_stage(self, stage):
        self._boot_stage = stage
        logger.disabled = False
        logger.info('扫描初始化：%s', stage)
        self.bootStateChanged.emit(stage, '')

    def _boot(self):
        try:
            self._set_boot_stage('初始化COM线程…')
            _co_init_thread()
            os.chdir(self.root)
            saved_argv = list(sys.argv)
            sys.argv = [sys.argv[0]]
            try:
                self._boot_inner()
            finally:
                sys.argv = saved_argv
        except BaseException as exc:
            # 第三方模块的SystemExit也不能让工作线程悄悄退出，主界面永久停在“未就绪”。
            failed_stage = self._boot_stage
            self._boot_stage = '启动失败'
            self._boot_error = f'{failed_stage}：{type(exc).__name__}: {exc}'
            logger.disabled = False
            logger.error('engine boot failed: %s\n%s', self._boot_error, traceback.format_exc())
            self.bootStateChanged.emit(self._boot_stage, self._boot_error)
            self.stateChanged.emit(self.snapshot())

    def _boot_inner(self):
        from skibo.live_setup import MapDownloadRequired, navigation_map
        self._set_boot_stage('检查已安装地图底图…')
        try:
            world, _shape = navigation_map(self.root)
        except MapDownloadRequired as exc:
            # 正常的首次安装状态，不导入任务、不初始化OCR或游戏通道；下载后明确重启。
            self._waiting_for_map = str(exc)
            self._set_boot_stage('待下载地图：' + self._waiting_for_map)
            self.stateChanged.emit(self.snapshot())
            return
        self._set_boot_stage('导入扫描任务模块…')
        from src.tasks.onetime.special_kibo_scan_task import SpecialKiboScanTask
        from src.core.task_engine import TaskRunner

        self._set_boot_stage('构造扫描任务与配置…')
        task = SpecialKiboScanTask(data_root=self.root, ui_icons=False)
        # 随包可有两图metadata但仅下载一图；首次默认值必须是有效底图，不能按名称误选。
        task.default_config['地图'] = world.name
        task.after_init()
        self._set_boot_stage('加载本地OCR模型（尚未连接输入）…')
        ocr = task.ocr_engine
        if not ocr.initialize():
            raise RuntimeError('OCR初始化失败：' + str(ocr.status.get('initialization_error') or '本地模型不可用'))

        if self._boot_timed_out:
            raise TimeoutError('初始化超过预算，请保留日志后重启；不自动开始任务')
        self.task = task
        self.runner = TaskRunner(task)
        self._boot_stage = '就绪'
        try:
            self.apply_panic_hotkey(task.config.get('急停热键', ''))
        except (ValueError, RuntimeError) as exc:
            logger.error('急停热键未启用：%s', exc)  # 不影响启动；界面改键时会再提示
        self.bootStateChanged.emit('引擎就绪', '')
        self.stateChanged.emit(self.snapshot())

    # ── 控制操作 ─────────────────────────────────────────────

    def _run_action(self, name, fn):
        """One FIFO worker: validate state at execution, not at submission."""
        with self._lock:
            if self._shutting_down:
                return False
            self._actions.append((name, fn))
            if self._action_thread is not None:
                return True

            def worker():
                _co_init_thread()
                while True:
                    with self._lock:
                        if not self._actions:
                            self._action_thread = None
                            return
                        action_name, action = self._actions.popleft()
                    try:
                        action()
                    except Exception as exc:
                        logger.error('engine action %s failed: %s', action_name, traceback.format_exc())
                        self.bootStateChanged.emit(f'{action_name}失败: {exc}', str(exc))
                    finally:
                        self.stateChanged.emit(self.snapshot())

            self._action_thread = threading.Thread(target=worker, name='engine-actions', daemon=True)
            self._action_thread.start()
            return True

    def start_guard(self, allowed=None):
        """API 等锁/准备前记录取消代次，急停后旧请求不能被当成新启动。"""
        with self._lock:
            generation = self._start_generation

        def current():
            if allowed is not None and not allowed():
                return False
            with self._lock:
                return not self._shutting_down and generation == self._start_generation

        return current

    def start(self, *, guard=None, perception_snapshot=None):
        """先登记准备状态，再锁外验证感知选择；模型初始化留给 task.run。"""
        with self._lock:
            if self._shutting_down:
                raise RuntimeError('引擎已关闭，不能启动任务')
            if self.runner is None or self.task is None or self.simulate or getattr(self.task, 'metadata_only', False):
                raise RuntimeError(self._boot_error or self._waiting_for_map or '真实任务尚未初始化完成，不能启动')
            if self._pending_starts or getattr(self.task, '_perception_preparing', False):
                raise RuntimeError('任务正在准备启动，请等待完成或先停止')
            generation = self._start_generation
            token = object()
            self._pending_starts.add(token)
            task, runner = self.task, self.runner
            resuming = bool(task.enabled and task.paused)

        def allowed():
            if guard is not None and not guard():
                return False
            with self._lock:
                return (not self._shutting_down and generation == self._start_generation
                        and self.task is task and self.runner is runner)

        def finished():
            with self._lock:
                self._pending_starts.discard(token)

        def fingerprint(snapshot):
            if not isinstance(snapshot, dict) or not isinstance(snapshot.get('fingerprint'), str) or not snapshot['fingerprint']:
                raise ValueError('发现识别启动快照无效，请重新检查后开始')
            return snapshot['fingerprint']

        validate_perception = getattr(task, 'validate_perception_selection', None)
        frozen = None

        def checked_perception(expected=None):
            # expected 只传指纹；清单/资源复验由 task 执行，不能在 runner 锁内读模型。
            snapshot = validate_perception(expected=expected)
            current = fingerprint(snapshot)
            if expected is not None and current != expected:
                raise ValueError('发现识别模型已变化，请重新检查后开始')
            return deepcopy(snapshot)

        def do_start():
            try:
                if not allowed():
                    return
                # 排队期间可能改过游戏设置；耗时检查不占用急停所需的锁。
                validate_resolution = getattr(task, 'validate_patrol_resolution', None)
                if callable(validate_resolution):
                    validate_resolution()
                confirmed = None
                if frozen is not None and not (task.enabled and task.paused):
                    if not allowed():
                        return
                    confirmed = checked_perception(fingerprint(frozen))
                # 复用 TaskRunner 的生命周期锁，最终复核与 start/resume 不被 stop 穿过。
                with getattr(runner, '_lock', nullcontext()):
                    if not allowed():
                        return
                    if task.enabled and task.paused:
                        if runner.resume():
                            self._running_since = time.monotonic()
                        return
                    if task.enabled or resuming:
                        return  # 恢复请求不能在原任务结束后变成一次新启动。
                    if confirmed is not None:
                        task._perception_expected = deepcopy(confirmed)
                    if not runner.start():
                        raise RuntimeError('启动任务失败，详见日志')
                    self._running_since = time.monotonic()
                    self._accumulated = 0.0
            finally:
                finished()

        queued = False
        try:
            if not allowed():
                return False
            if not resuming and not task.enabled and callable(validate_perception):
                expected = fingerprint(perception_snapshot) if perception_snapshot is not None else None
                frozen = checked_perception(expected)
                if not allowed():
                    return False
            validate = getattr(task, 'validate_detection_assets', None)
            if callable(validate):
                validate()  # 同步拒绝缺素材，不构造输入通道或聚焦游戏。
            validate_resolution = getattr(task, 'validate_patrol_resolution', None)
            if callable(validate_resolution):
                validate_resolution()
            if not allowed():
                return False
            queued = self._run_action('启动', do_start)
            return queued
        finally:
            if not queued:
                finished()

    def pause(self):
        if self.task is None:
            return

        def do_pause():
            if self.runner is None or not self.runner.pause():
                return
            if self._running_since is not None:
                self._accumulated += time.monotonic() - self._running_since
                self._running_since = None
        self._run_action('暂停', do_pause)

    def resume(self):
        if self.task is None:
            return

        def do_resume():
            if self.runner and self.task.paused and self.runner.resume():
                self._running_since = time.monotonic()
        self._run_action('继续', do_resume)

    def stop(self):
        with self._lock:
            self._start_generation += 1
        if self.task is None:
            return

        def do_stop():
            completed = self.runner.stop() if self.runner else True
            self._accumulated += max(0.0, (time.monotonic() - self._running_since)) if self._running_since is not None else 0.0
            self._running_since = None
            if not completed:
                raise RuntimeError('任务仍在停止或输入释放未确认；禁止重新启动')
        self._run_action('停止', do_stop)

    def apply_panic_hotkey(self, spec) -> str | None:
        """按设置换绑急停热键；空 = 关闭。非法写法抛 ValueError，注册失败抛 RuntimeError。"""
        from skibo.panic_hotkey import PanicHotkey, parse_hotkey
        with self._lock:
            if self._panic is None:
                if parse_hotkey(spec) is None:
                    return None
                self._panic = PanicHotkey(lambda name: self.panic_stop(f'急停热键 {name}'))
            return self._panic.bind(spec)

    def panic_stop(self, source: str = '急停热键'):
        """急停：不排队，在调用线程里立即置退出、松开全部按键；再排一个常规停止收尾计时。

        控制队列里可能正有耗时操作（启动/开图），常规 ``stop`` 要等它做完，急停不能等。
        """
        with self._lock:
            self._start_generation += 1
            pending = bool(self._pending_starts)
            runner, task = self.runner, self.task
        if task is None or runner is None:
            return pending
        if not getattr(task, 'enabled', False) and not pending:
            return False
        logger.warning('%s：取消待启动请求，立即停止任务并释放输入', source)
        try:
            runner.stop()
        except Exception:
            logger.error('急停释放失败: %s', traceback.format_exc())
        self.stop()
        return True

    def shutdown(self):
        """应用退出时优雅收尾。"""
        with self._lock:
            self._shutting_down = True
            self._actions.clear()
            self._pending_starts.clear()
            worker = self._action_thread
            panic, self._panic = self._panic, None
        if panic is not None:
            panic.stop()
        if self.task is not None:
            self.task.exit_event.set()
        if self.runner is not None:
            self.runner.exit_event.set()
        if worker is not None and worker is not threading.current_thread():
            worker.join(timeout=2.0)
            if worker.is_alive():
                logger.error('engine shutdown waiting for active command; task exit requested')
                return
        try:
            if self.runner is not None and not self.runner.stop():
                logger.error('engine shutdown: task/input cleanup not confirmed')
        except Exception:
            logger.error('engine shutdown error: %s', traceback.format_exc())

    # ── 状态快照 ─────────────────────────────────────────────

    def _is_busy(self) -> bool:
        t = self._action_thread
        return t is not None and t.is_alive()

    def elapsed(self) -> float:
        total = self._accumulated
        if self._running_since is not None:
            total += time.monotonic() - self._running_since
        return total

    def snapshot(self) -> dict:
        """UI 轮询用的只读快照（深拷贝 info，避免跨线程改写）。"""
        task = self.task
        preparing = bool(self._pending_starts or getattr(task, '_perception_preparing', False))
        phase = self._boot_stage
        if self.simulate:
            return {'phase': '模拟模式', 'running': False, 'paused': False, 'info': {},
                    'enabled': False, 'preparing': preparing, 'elapsed': 0.0, 'boot_error': self._boot_error or ''}
        if task is None:
            elapsed = max(0.0, time.monotonic() - self._boot_started_at) if self._boot_started_at is not None else 0.0
            thread = self._boot_thread
            if thread is not None and not self._boot_error and not self._waiting_for_map:
                if not thread.is_alive():
                    self._boot_error = '初始化线程已退出但未提供任务，请保留会话日志'
                elif elapsed > 60:
                    self._boot_timed_out = True
                    self._boot_error = f'初始化超过60秒，停在：{self._boot_stage}；请保留日志后重启'
                    frame = sys._current_frames().get(thread.ident)
                    logger.error('%s\n%s', self._boot_error, ''.join(traceback.format_stack(frame)) if frame else '线程堆栈不可用')
                if self._boot_error:
                    self._boot_stage = phase = '启动失败'
            info = {'初始化阶段': self._boot_stage, '初始化耗时(秒)': round(elapsed, 1)} if thread is not None else {}
            return {'phase': phase, 'running': False, 'paused': False, 'info': info,
                    'enabled': False, 'preparing': preparing, 'elapsed': 0.0, 'boot_error': self._boot_error or ''}
        info = {}
        try:
            info = dict(task.info)
        except Exception:
            pass
        enabled = bool(task.enabled)
        paused = bool(getattr(task, 'paused', False))
        current = getattr(self.runner, 'current_task', None) if hasattr(self, 'runner') else None
        running = enabled and not paused and current is task
        if self._boot_error:
            phase = self._boot_stage
        elif running:
            phase = '运行中'
        elif getattr(self.runner, 'stopping', False):
            phase = '正在停止…'
        elif paused:
            phase = '已暂停'
        elif enabled:
            phase = '已启用'
        elif self._action_thread is not None and self._action_thread.is_alive():
            phase = '正在执行操作…'
        else:
            phase = '待机'
        return {'phase': phase, 'running': running, 'paused': paused, 'enabled': enabled,
                'preparing': preparing, 'info': info, 'elapsed': self.elapsed(), 'boot_error': self._boot_error or ''}
