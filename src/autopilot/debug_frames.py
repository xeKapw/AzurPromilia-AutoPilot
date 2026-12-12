"""调试存帧：默认关闭，节流保存原始整帧 PNG，不参与任何识别决策。

设计约束：
- ``enabled=False`` 时 ``submit()`` 立即返回：不建目录、不起线程、不导入 cv2。
- 启用时第一张立即存，之后至少间隔 ``interval_s`` 才接受下一张。
- 写盘在单个后台 daemon 线程完成，队列满直接丢弃并计数，绝不阻塞调用线程。
- 保存的是调用方传入的 BGR 整帧原样副本：不画框、不缩放、不改编码参数。
- 任何异常都吞掉并记入 ``stats()['last_error']``，不允许影响巡航。
"""

from __future__ import annotations

import queue
import threading
import time
from datetime import datetime
from pathlib import Path

DEFAULT_ROOT = Path(r"D:\AzurPromilia-AutoPilot\debug_frames")


class DebugFrameSaver:
    """节流 + 异步落盘的整帧保存器；默认关闭时完全零副作用。"""

    def __init__(self, enabled: bool, out_dir: str | Path | None = None,
                 interval_s: float = 2.0, max_queue: int = 3):
        self.enabled = bool(enabled)
        self.interval_s = float(interval_s)
        self.max_queue = max(1, int(max_queue))
        self.out_dir = None
        self._queue = None
        self._thread = None
        self._lock = threading.Lock()
        self._dir_ready = False
        self._last_accept_at = None
        self._next_index = 0
        self._saved = 0
        self._dropped = 0
        self._last_error = None
        self._closed = False
        if not self.enabled:
            return
        self.out_dir = (Path(out_dir) if out_dir is not None
                        else DEFAULT_ROOT / datetime.now().strftime("%Y%m%d_%H%M%S"))
        self._queue = queue.Queue(maxsize=self.max_queue)
        self._thread = threading.Thread(target=self._worker, name="debug-frame-saver",
                                        daemon=True)
        self._thread.start()

    # ── 对外接口 ──

    def submit(self, frame) -> bool:
        """提交一帧；未启用/未到间隔/队满/异常都静默返回 False，绝不阻塞。"""
        if not self.enabled:
            return False
        try:
            if frame is None or getattr(frame, "size", 0) == 0:
                return False
            now = time.monotonic()
            with self._lock:
                if self._closed:
                    return False
                if self._last_accept_at is not None and now - self._last_accept_at < self.interval_s:
                    return False
                self._last_accept_at = now
                self._next_index += 1
                index = self._next_index
            if not self._ensure_dir():
                return False
            try:
                data = frame.copy()
            except Exception as exc:  # noqa: BLE001
                self._set_error(exc)
                return False
            try:
                self._queue.put_nowait((index, data))
                return True
            except queue.Full:
                with self._lock:
                    self._dropped += 1
                return False
        except Exception as exc:  # noqa: BLE001
            self._set_error(exc)
            return False

    def stats(self) -> dict:
        with self._lock:
            return {"saved": self._saved, "dropped": self._dropped,
                    "last_error": self._last_error}

    def close(self, timeout: float = 5.0):
        """冲刷队列并 join 后台线程；有超时，超时也不阻塞进程。"""
        if not self.enabled or self._thread is None:
            return
        with self._lock:
            if self._closed:
                return
            self._closed = True
        deadline = time.monotonic() + max(0.0, float(timeout))
        # 有界队列可能已满，分片重试投递哨兵，避免 close 本身卡死。
        while True:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                break
            try:
                self._queue.put(None, timeout=min(0.1, remaining))
                break
            except queue.Full:
                continue
            except Exception as exc:  # noqa: BLE001
                self._set_error(exc)
                break
        self._thread.join(max(0.0, deadline - time.monotonic()))

    # ── 内部实现 ──

    def _ensure_dir(self) -> bool:
        if self._dir_ready:
            return True
        try:
            self.out_dir.mkdir(parents=True, exist_ok=True)
            self._dir_ready = True
            return True
        except Exception as exc:  # noqa: BLE001
            self._set_error(exc)
            return False

    def _worker(self):
        while True:
            item = self._queue.get()
            if item is None:
                self._queue.task_done()
                return
            index, frame = item
            try:
                self._write(self.out_dir / f"frame_{index:04d}.png", frame)
                with self._lock:
                    self._saved += 1
            except Exception as exc:  # noqa: BLE001
                self._set_error(exc)
            finally:
                self._queue.task_done()

    def _write(self, path: Path, frame):
        """原样 BGR 写 PNG；测试可替换此方法制造慢写。"""
        import cv2
        if not cv2.imwrite(str(path), frame):
            raise RuntimeError(f"cv2.imwrite 失败：{path}")

    def _set_error(self, exc: BaseException):
        with self._lock:
            self._last_error = f"{type(exc).__name__}: {exc}"[:300]


__all__ = ["DebugFrameSaver", "DEFAULT_ROOT"]
