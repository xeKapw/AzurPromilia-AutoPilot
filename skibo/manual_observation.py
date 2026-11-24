"""常驻坐标的被动图像观察；不读取按键、不注册相对鼠标、不创建录制。"""
from __future__ import annotations

from copy import deepcopy
import math
import threading
import time
from uuid import uuid4

from skibo.recording_observer import POSITION_TTL


class _Cancelled(Exception):
    pass


class ManualObservationService:
    def __init__(self, runtime):
        self.runtime = runtime
        self.lock = threading.RLock()
        self.worker = None
        self.closed = False
        self.done = threading.Event()
        self.map_id = self.observation_id = None
        self.binding = self.current = self.key = None
        self.stage = '未观察'
        self.seq = 0

    def status(self):
        with self.lock:
            active = self.worker is not None and not self.done.is_set()
            current = self.current
            now = time.perf_counter()
            if (not active or current is None
                    or not current['captured_at'] <= now < current['expires']):
                current = None
            return dict(status='observing' if active else 'idle', map_id=self.map_id if active else None,
                        observation_id=self.observation_id if active else None,
                        stage=self.stage, current=deepcopy(current))

    def window(self):
        with self.lock:
            return self.binding if self.worker is not None and not self.done.is_set() else None

    def start(self, map_id, source_factory, observer_factory, *, key=None):
        with self.lock:
            if self.closed or self.worker is not None:
                return False
            self.done = threading.Event()
            lease = self.runtime.acquire_manual_observation(self.stop)
            self.map_id, self.observation_id = map_id, uuid4().hex
            self.key, self.current, self.binding, self.seq = key, None, None, 0
            self.stage = '按 M 打开所选地图，确认玩家位置'
            self._wall_offset = time.time() - time.perf_counter()
            self.worker = threading.Thread(target=self._run, args=(lease, source_factory, observer_factory),
                                           name='manual-observation', daemon=True)
            try:
                self.worker.start()
            except BaseException:
                self.worker = None
                self.done.set()
                self.runtime.release_manual_observation(lease)
                raise
            return True

    def stop(self, timeout=.75):
        with self.lock:
            self.done.set()
            self.current = self.binding = None
            worker = self.worker
        if worker is not None and worker is not threading.current_thread():
            worker.join(max(0., min(float(timeout), 1.)))
        return worker is None or not worker.is_alive()

    def close(self, timeout=1.):
        with self.lock:
            self.closed = True
        return self.stop(timeout)

    def _checkpoint(self):
        if self.done.is_set():
            raise _Cancelled

    def _withdraw(self, stage):
        with self.lock:
            self.current = None
            self.stage = stage

    def _publish(self, stamp, result):
        """仅发布原帧的有效期；识别耗时、轮询或无纹理帧不延长坐标。"""
        with self.lock:
            self._checkpoint()
            now = time.perf_counter()
            if (stamp is None or type(stamp) not in (int, float) or not math.isfinite(stamp)
                    or not stamp <= now < stamp + POSITION_TTL or result is None):
                self.current = None
                self.stage = '等待新的游戏画面'
                return
            self.stage = result.stage or ('已确认地图位置，请按 Esc 返回' if result.anchor else '只读坐标观察')
            if result.position is None:
                # 同一原始有效期内可保最后已接受点；不得从先验或历史轨迹补点。
                if not (result.world_verified or result.waiting):
                    self.current = None
                return
            xy = result.position
            if (not isinstance(xy, (tuple, list)) or len(xy) != 2
                    or any(type(v) not in (int, float) or not math.isfinite(v) or abs(v) > 1e5 for v in xy)):
                self.current = None
                return
            if self.current is not None and stamp <= self.current['captured_at']:
                return
            self.seq += 1
            heading = result.heading
            self.current = dict(source='manual_bigmap' if result.anchor else 'manual_sift',
                map_id=self.map_id, observation_id=self.observation_id, frame_seq=self.seq,
                captured_at=stamp, expires=stamp + POSITION_TTL,
                expires_at_ms=int((self._wall_offset + stamp + POSITION_TTL) * 1000),
                x=float(xy[0]), y=float(xy[1]),
                heading=heading if type(heading) in (float, int) and math.isfinite(heading) else None)

    def _run(self, lease, source_factory, observer_factory):
        source = observer = None
        try:
            self._checkpoint()
            source = source_factory()
            observer = observer_factory(self._checkpoint)
            previous = None
            while not self.done.is_set():
                binding = source.foreground()
                with self.lock:
                    self._checkpoint()
                    self.binding = binding
                if binding != previous:
                    observer.reset()
                    self._withdraw('按 M 打开所选地图，确认玩家位置' if binding else '请切换到 1920×1080 游戏前台')
                    previous = binding
                if binding:
                    frame, stamp = source.frame(binding)
                    self._checkpoint()
                    result = None
                    if (frame is not None and type(stamp) in (float, int) and math.isfinite(stamp)
                            and 0 <= time.perf_counter() - stamp < POSITION_TTL):
                        result = observer.observe(frame, stamp)
                    del frame
                    self._checkpoint()
                    if source.foreground() != binding:
                        observer.reset()
                        previous = None
                        with self.lock:
                            self.binding = None
                        self._withdraw('游戏已失去前台，坐标观察暂停')
                    else:
                        self._publish(stamp, result)
                self.done.wait(.10)
        except _Cancelled:
            pass
        except Exception:
            self._withdraw('只读坐标观察暂不可用，请检查地图和识别资源')
        finally:
            self.done.set()
            self._withdraw(self.stage)
            cleaned = source is None
            try:
                if source is not None:
                    source.close()
                    cleaned = True
            except Exception:
                self._withdraw('坐标观察未完成清理，请重启软件')
            finally:
                with self.lock:
                    self.binding = None
                    if cleaned:
                        self.runtime.release_manual_observation(lease)
                    self.worker = None
