"""录制的只读前台观测；常驻坐标显式使用独立的被动窗口源和搜索先验。"""
from __future__ import annotations

import math
import threading
import time
from collections import OrderedDict
from dataclasses import dataclass

# 显示资格独立于录制容许的观测缺口；始终按原始捕获时刻到期。
POSITION_TTL = .45


class RecordingError(ValueError):
    """可向界面显示的录制错误（不带文件路径或窗口标题）。"""


@dataclass(frozen=True)
class Observation:
    stage: str = ''
    position: tuple | None = None
    heading: float | None = None
    flight: str | None = None
    anchor: bool = False
    # 已确认锚点，用户仍在同一张大图；不把等待帧当作路线点。
    waiting: bool = False
    world_verified: bool = False  # HUD 已确认但纹理暂时不足，不把先验冒充坐标。
    substep: str = ''  # 仅显示准备步骤，不改变定位或原点准入。


_KEYS = (('W', 0x57), ('A', 0x41), ('S', 0x53), ('D', 0x44), ('Space', 0x20), ('Ctrl', 0x11),
         ('Shift', 0x10), ('T', 0x54))


class ForegroundSource:
    def __init__(self):
        import psutil
        import win32api
        import win32gui
        import win32process
        from src.core.game_window import DEFAULT_WINDOW_CONFIG
        self.gui, self.process, self.psutil = win32gui, win32process, psutil
        self.key_state = win32api.GetAsyncKeyState
        self.classes = DEFAULT_WINDOW_CONFIG['hwnd_class']
        self.names = {s.casefold() for s in DEFAULT_WINDOW_CONFIG['exe']}
        self.bound = None
        self.capture = self.mouse = None
        self.mouse_unavailable = False

    def pause_relative(self):
        if self.mouse is not None:
            self.mouse.close()
            self.mouse = None

    def relative(self, window, start, now):
        from skibo.recording_relative import RelativeMouse, RelativeUnavailable
        if not window or self.foreground() != window:
            return False, None
        if self.mouse_unavailable:
            return True, None
        try:
            if self.mouse is None:
                self.mouse = RelativeMouse()
            packets = self.mouse.poll(start, now, lambda: self.gui.GetForegroundWindow() == window[0])
            return packets is not None and self.foreground() == window, packets
        except (RelativeUnavailable, OSError, AttributeError):
            self.pause_relative()
            self.mouse_unavailable = True
            return True, None

    def foreground(self):
        # 只查当前前台，不枚举、不激活窗口。首次绑定后拒绝其他实例。
        try:
            hwnd = self.gui.GetForegroundWindow()
            if (not hwnd or self.gui.GetClassName(hwnd) != self.classes or self.gui.IsIconic(hwnd)
                    or not self.gui.IsWindowVisible(hwnd)
                    or self.gui.GetClientRect(hwnd) != (0, 0, 1920, 1080)):
                return None
            pid = self.process.GetWindowThreadProcessId(hwnd)[1]
            if self.bound is not None and self.bound != (hwnd, pid):
                return None
            if self.psutil.Process(pid).name().casefold() not in self.names or self.gui.GetForegroundWindow() != hwnd:
                return None
            # 绑定发生在单路采样线程；视觉线程只核对这个句柄。
            self.bound = hwnd, pid
            return self.bound
        except (OSError, self.psutil.Error, self.gui.error):
            return None

    def keys(self, window):
        if self.foreground() != window or not window:
            return None
        keys = set()
        for name, vk in _KEYS:
            # 不因首键时仍在前台就继续查询后续键。只核 HWND，不逐键枚举进程。
            if self.gui.GetForegroundWindow() != window[0]:
                return None
            if self.key_state(vk) & 0x8000:
                keys.add(name)
        return keys if self.foreground() == window else None

    def frame(self, window):
        if self.foreground() != window or not window:
            return None, None
        if self.capture is None:
            from src.core.capture import ScreenCapture
            source = self

            class BoundCapture(ScreenCapture):
                def ensure_hwnd(self):
                    # 普通截图器失去句柄会另找窗口；录制绝不重绑。
                    return window[0] if source.foreground() == window else 0

            self.capture = BoundCapture(window[0], backend='bitblt')
        frame, stamp = self.capture.capture_frame()
        if self.foreground() != window or getattr(frame, 'shape', None) != (1080, 1920, 3):
            return None, None
        return frame, stamp

    def close(self):
        self.pause_relative()
        if self.capture is not None:
            self.capture.close()
            self.capture = None


class ManualWindowSource:
    """仅常驻坐标使用的被动 WGC；首次前台确认后固定 HWND/PID/进程身份。"""
    def __init__(self, *, gui=None, process=None, processes=None, geometry_reader=None, capture_factory=None):
        if gui is None:
            import win32gui as gui
        if process is None:
            import win32process as process
        if processes is None:
            import psutil as processes
        from src.core.game_window import DEFAULT_WINDOW_CONFIG
        from src.core.wgc_capture import WgcCapture, client_geometry
        self.gui, self.process, self.processes = gui, process, processes
        self.geometry_reader = geometry_reader or client_geometry
        self.capture_factory = capture_factory or WgcCapture
        self.classes = DEFAULT_WINDOW_CONFIG['hwnd_class']
        self.names = {s.casefold() for s in DEFAULT_WINDOW_CONFIG['exe']}
        self.bound = self.identity = self.context = self.capture = None
        self.invalid = False
        self.stage = '请切换到游戏一次以绑定窗口；绑定后可返回编辑地图'

    def foreground(self):
        # 不枚举后台窗口，不夺焦点；已绑定窗口允许 APAP 编辑器在前台。
        if self.invalid:
            return None
        try:
            hwnd = self.bound[0] if self.bound else self.gui.GetForegroundWindow()
            if not hwnd or not self.gui.IsWindow(hwnd) or self.gui.GetClassName(hwnd) != self.classes:
                self.context = None
                if self.bound:
                    self.invalid = True
                    self.stage = '游戏窗口已关闭或身份变化，请重新开启常驻坐标'
                return None
            if self.gui.IsIconic(hwnd) or not self.gui.IsWindowVisible(hwnd):
                self.context = None
                self.stage = '游戏窗口不可见或已最小化，坐标观察暂停'
                return None
            pid = self.process.GetWindowThreadProcessId(hwnd)[1]
            proc = self.processes.Process(pid)
            identity = pid, proc.create_time(), proc.name().casefold()
            if self.bound and (self.bound != (hwnd, pid) or identity != self.identity):
                self.invalid = True
                self.context = None
                self.stage = '游戏窗口身份已变化，请重新开启常驻坐标并切换到游戏一次'
                return None
            if identity[2] not in self.names:
                return None
            geometry = self.geometry_reader(hwnd)
            if ((geometry.hwnd, geometry.process_id) != (hwnd, pid)
                    or (geometry.width, geometry.height) != (1920, 1080) or not geometry.valid()):
                self.context = None
                self.stage = '请将游戏客户区设为 1920×1080'
                return None
            if self.bound is None:
                if self.gui.GetForegroundWindow() != hwnd:
                    return None
                self.bound, self.identity = (hwnd, pid), identity
            self.context = geometry
            return self.bound
        except (OSError, self.processes.Error, self.gui.error, RuntimeError):
            self.context = None
            self.stage = '无法确认游戏窗口，请切换到游戏一次'
            return None

    def frame(self, window):
        from src.core.wgc_capture import GeometryChanged, WgcUnavailable
        if not window or self.foreground() != window:
            return None, None
        before = self.context
        try:
            if self.capture is not None and self.capture.geometry != before:
                self.close()
                return None, None
            if self.capture is None:
                self.capture = self.capture_factory(before, geometry_reader=self.geometry_reader)
            frame, stamp = self.capture.read(timeout=.1)
            if (self.foreground() != window or self.context != before
                    or getattr(frame, 'shape', None) != (1080, 1920, 3)):
                return None, None
            return frame, stamp
        except GeometryChanged:
            self.close()
            return None, None
        except WgcUnavailable as exc:
            raise RecordingError('窗口图像捕获不可用，请检查 WGC 支持后重新开启常驻坐标') from exc

    def close(self):
        if self.capture is not None:
            if self.capture.close() is False:
                raise RecordingError('窗口捕获尚未完成清理，请重启软件')
            self.capture = None


class _HintMatcher:
    """有界分块保留全参考的最近两票，完整完成后才交给原有比例与歧义门。"""
    def __init__(self, owner, matcher):
        self.owner, self.matcher = owner, matcher

    def knnMatch(self, query, reference, k=2):
        import cv2
        if len(query) > 128 or len(reference) > 250_000 or k != 2:
            raise _SearchCancelled
        nearest = [[] for _ in query]
        for offset in range(0, len(reference), 4096):
            self.owner.check_cancelled()
            rows = self.matcher.knnMatch(query, reference[offset:offset+4096], k=2)
            for index, row in enumerate(rows):
                candidates = nearest[index] + [cv2.DMatch(m.queryIdx, m.trainIdx+offset, m.distance) for m in row]
                nearest[index] = sorted(candidates, key=lambda m:m.distance)[:2]
        self.owner.check_cancelled()
        return nearest


class _SearchCancelled(Exception):
    pass


class ManualSearch:
    """全图匹配仅给搜索先验；一条工作线程、一个帧，跨上下文结果直接作废。"""
    SEARCH_SECONDS = 4.
    HINT_SECONDS = 2.

    def __init__(self, factory):
        self.factory = factory
        self.lock = threading.RLock()
        self.worker = self.localizer = self.result = None
        self.generation = 0
        self.closed = False
        self.started = None
        self.completed = False

    def reset(self):
        with self.lock:
            self.generation += 1
            self.result, self.started, self.completed = None, None, False

    def poll(self, frame, stamp):
        with self.lock:
            now = time.perf_counter()
            if self.closed:
                return None, 'failed'
            if self.completed:
                hint = self.result
                if hint and now < hint[2] + self.HINT_SECONDS:
                    return hint, 'ready'
                return None, 'failed'
            if self.started is not None and now - self.started > self.SEARCH_SECONDS:
                self.result, self.completed = None, True
                return None, 'failed'
            if self.worker is None:
                self.started = now
                generation = self.generation
                image = frame.copy()
                def check():
                    if self.closed or generation != self.generation or time.perf_counter()-now > self.SEARCH_SECONDS:
                        raise _SearchCancelled
                def run():
                    hint = None
                    try:
                        check()
                        if self.localizer is None:
                            self.localizer = self.factory(check)
                        # 回调每次重新绑定代次与截止；SIFT 对象只由此单路线程使用。
                        self.localizer.check_cancelled = check
                        fix = self.localizer.locate(image, stamp, prior=None, search_radius=None)
                        check()
                        if (fix.accepted and fix.captured_at == stamp and fix.position is not None
                                and len(fix.position) == 2 and all(math.isfinite(v) and abs(v) <= 4096 for v in fix.position)):
                            hint = tuple(map(float, fix.position)), stamp, time.perf_counter()
                    except Exception:
                        pass
                    finally:
                        with self.lock:
                            if not self.closed and generation == self.generation:
                                self.result, self.completed = hint, True
                            self.worker = None
                self.worker = threading.Thread(target=run, name='manual-sift-search', daemon=True)
                self.worker.start()
            return None, 'searching'

    def close(self, timeout=.25):
        with self.lock:
            self.closed = True
            self.reset()
            worker = self.worker
        if worker is not None:
            worker.join(max(0., timeout))
        return worker is None or not worker.is_alive()


class _TileCache(OrderedDict):
    """SIFT 单次搜索只需相邻瓦片，长路线不永久持有走过的全部描述子。"""
    def get(self, key, default=None):
        if key in self:
            self.move_to_end(key)
        return super().get(key, default)

    def __setitem__(self, key, value):
        super().__setitem__(key, value)
        if len(self) > 12:
            self.popitem(last=False)


class VisualObserver:
    """每个会话一个绝对坐标系。先验只约束搜索窗口，从不作为测量返回。"""
    def __init__(self, classify, title, registrar, marker, localizer, arrow, flight, world_hud,
                 *, manual_search=None):
        self.classify, self.title, self.registrar, self.marker = classify, title, registrar, marker
        self.localizer, self.arrow, self.flight, self.world_hud = localizer, arrow, flight, world_hud
        self.manual_search = manual_search
        self.reset()

    def reset(self):
        self.prior = None
        self.on_map = False
        self._measured_at = self._hint_at = self._shape = self._bigmap_closed_at = None
        self._manual_fail_at = None
        if self.manual_search is not None:
            self.manual_search.reset()
        reset_geometry = getattr(type(self.localizer), 'reset_geometry', None)
        if callable(reset_geometry):
            reset_geometry(self.localizer)

    def close(self):
        self.reset()
        return self.manual_search.close() if self.manual_search is not None else True

    def observe(self, frame, stamp):
        if self.manual_search is not None:
            if not math.isfinite(stamp) or not 0 <= time.perf_counter()-stamp < 2.0:
                return Observation('等待新的游戏画面')
            shape = getattr(frame, 'shape', None)
            if self._shape is not None and shape != self._shape:
                self.reset()
            self._shape = shape
        state = self.classify(frame)
        if state.kind == 'bigmap':
            if state.map_level != 'adventure_map' or state.map_name != self.title:
                self.reset()
                return Observation('地图标题未确认，请手动打开所选冒险地图', substep='open_map')
            if self.on_map:
                self._measured_at = stamp
                self._bigmap_closed_at = None
                return Observation('锚点已确认，请手动关闭大地图', waiting=True, substep='close_map')
            self.reset()
            # 同帧仿射 + 独立通过形态与空间歧义门的标记，不用视口中心替代。
            matrix = self.registrar.solve_affine(frame)
            if matrix is not None:
                marker = self.marker(frame)
                if marker.verified and marker.pixel is not None:
                    pos = self.registrar.px_to_world(*marker.pixel, matrix)
                    if all(math.isfinite(v) and abs(v) <= 4096 for v in pos):
                        self.prior, self.on_map = pos, True
                        self._measured_at = stamp
                        self._bigmap_closed_at = None
                        return Observation(position=pos, anchor=True, substep='close_map')
            return Observation('未确认玩家标记，请保持大地图开启并移开鼠标', substep='expose_arrow')
        if self.on_map:
            self.on_map = False
            self._bigmap_closed_at = stamp
        if self.manual_search is not None:
            return self._observe_manual(state, frame, stamp)
        if state.kind != 'world' or self.prior is None:
            # 刚关闭大地图时的淡出过渡帧保留刚锁定的大地图锚点，不立刻清空 prior。
            if (self.prior is not None and self._bigmap_closed_at is not None
                    and 0 <= stamp - self._bigmap_closed_at <= 3.0):
                return Observation('等待大地图关闭完成', waiting=True, substep='close_map')
            self.reset()
            return Observation('请手动打开所选冒险地图，确认玩家位置', substep='open_map')
        if not self.world_hud(state, frame):
            if (self._bigmap_closed_at is not None and 0 <= stamp - self._bigmap_closed_at <= 3.0):
                return Observation('等待世界画面恢复', waiting=True, substep='close_map')
            return Observation('未确认世界操作界面，暂停按键与位置记录', substep='relocalize')
        fix = self.localizer.locate(frame, stamp, prior=self.prior, search_radius=260.)
        if not fix.accepted or fix.position is None or fix.captured_at != stamp:
            # 暂时没有纹理仍可在上次实测位置周围重试，不跨缺口连线。
            return Observation('小地图未定位，可手动开图重新定位', world_verified=True,
                               flight=self.flight(frame).status, substep='relocalize')
        self.prior = tuple(map(float, fix.position))
        self._bigmap_closed_at = None
        arrow = self.arrow.read_frame(frame)
        return Observation(position=self.prior, heading=arrow.heading if arrow.accepted else None,
                           flight=self.flight(frame).status)

    def _observe_manual(self, state, frame, stamp):
        if state.kind != 'world' or not self.world_hud(state, frame):
            # 切界面或关大地图过渡期间保留 prior，不丢掉刚确认的位置先验。
            return Observation('已保留上次坐标，等待游戏世界画面')
        if self.prior is None:
            now = time.perf_counter()
            if self._manual_fail_at is not None and now - self._manual_fail_at >= 3.0:
                self.manual_search.reset()
                self._manual_fail_at = None
            hint, phase = self.manual_search.poll(frame, stamp)
            if phase == 'failed':
                if self._manual_fail_at is None:
                    self._manual_fail_at = now
                return Observation('小地图自动定位未成功，可按 M 打开大地图快速校准', substep='open_map')
            if hint is None or stamp <= hint[1]:
                return Observation('正在从小地图寻找当前位置', substep='relocalize')
            # 全图结果始终停留在搜索先验，不能直接成为 Observation.position。
            self.prior, self._hint_at = hint[0], hint[2]
        if self._hint_at is not None and time.perf_counter() - self._hint_at >= ManualSearch.HINT_SECONDS:
            self.prior = None
            self._hint_at = None
            self.localizer.reset_geometry()
            return Observation('小地图位置复核未成功，可按 M 打开大地图快速校准', substep='open_map')
        stale_sec = (stamp - self._measured_at) if self._measured_at is not None else 0.0
        radius = 450. if stale_sec > 3.5 else 260.
        fix = self.localizer.locate(frame, stamp, prior=self.prior, search_radius=radius)
        if (not fix.accepted or fix.position is None or fix.captured_at != stamp
                or not 0 <= time.perf_counter()-stamp < 2.0
                or len(fix.position) != 2 or not all(math.isfinite(v) and abs(v) <= 4096 for v in fix.position)):
            # 超过 8 秒连续失配（例如已传送到远处），重新触发全图搜索。
            if self._measured_at is not None and stale_sec > 8.0:
                self.prior = None
                self._measured_at = None
                self.manual_search.reset()
                self.localizer.reset_geometry()
                return Observation('正在重新搜索小地图位置，或按 M 快速校准', world_verified=True, substep='relocalize')
            return Observation('正在用新画面复核小地图位置', world_verified=True, substep='relocalize')
        self.prior = tuple(map(float, fix.position))
        self._measured_at, self._hint_at, self._bigmap_closed_at = stamp, None, None
        arrow = self.arrow.read_frame(frame)
        return Observation('常驻坐标已同步', position=self.prior,
                           heading=arrow.heading if arrow.accepted else None)


def production_observer(world, units, mask, assets, data_root, checkpoint, *, manual=False):
    import cv2
    from PIL import Image
    from src.autopilot.arrow import ArrowReader
    from src.autopilot.geometry import MINIMAP_RADIUS_PX
    from src.autopilot.localizer import CorridorImage
    from src.map.recording_localizer import RecordingSiftLocalizer
    from src.core.ocr import get_ocr_engine
    from src.image.bigmap_marker import BigMapMarkerDetector
    from src.image.detection_assets import read_image
    from src.image.flight_pixel_detector import detect_flight_pixels
    from src.map.bigmap_registrar import BigMapRegistrar
    from src.map.map_data import MAP_NAME_ALIASES
    from src.tasks.screen_state import ADVENTURE_TITLES, ScreenClassifier

    title = MAP_NAME_ALIASES.get(world.name, world.name)
    if title not in ADVENTURE_TITLES or world.world_size != (8192, 8192) or world.minimap.rotate_with_player:
        raise RecordingError('此地图没有受支持的标题或北向小地图标定')
    path = world.base_image_path
    if not path or path.stat().st_size > 256 * 1024**2:
        raise RecordingError('所选地图的导航底图缺失或过大')
    with Image.open(path) as im:
        if im.width != im.height or not 512 <= im.width <= 8192:
            raise RecordingError('所选地图的底图尺寸不受支持')
    side = round(8192 * MINIMAP_RADIUS_PX / (world.minimap.radius_m * units))
    if not 512 <= side <= 4608:
        raise RecordingError('小地图尺度超出录制定位预算')
    checkpoint()
    # 在大图 SIFT 分配金字塔前先释放 8192 原图；两种绝对定位共用同次解码。
    base = read_image(path, cv2.IMREAD_COLOR)
    if base is None:
        raise RecordingError('所选地图的底图无法解码')
    checkpoint()
    small = cv2.resize(base, (1920, 1920), interpolation=cv2.INTER_AREA)
    grid = CorridorImage.recording_grid(base, MINIMAP_RADIUS_PX / (world.minimap.radius_m * units))
    del base
    checkpoint()
    registrar = BigMapRegistrar(small)
    del small
    checkpoint()
    # 固定内存底图；SIFT 只惰性搜索实测点周围的瓦片，不需预存或猜测航线。
    localizer = RecordingSiftLocalizer(grid, icon_mask_enabled=mask)
    localizer._tiles = _TileCache()
    marker = BigMapMarkerDetector(diagnostic_only=False, locate_only=True, min_spatial_margin=.05,
                                  mask_path=assets/'bigmap_arrow_south_mask.png', check_cancelled=checkpoint)
    arrow = ArrowReader(asset_dir=assets)
    checkpoint()
    ocr = get_ocr_engine()
    if not ocr.initialize():
        raise RecordingError('本地 OCR 未就绪，无法确认所选地图')
    from src.core.template_matcher import TemplateMatcher
    from src.data.main_hud import MAIN_HUD_FEATURE
    from src.image.world_frame_guard import check_world_hud, world_frame_allowed
    hud, bbox = TemplateMatcher(str(data_root/'assets')).get_template(MAIN_HUD_FEATURE)
    if hud is None or bbox is None:
        raise RecordingError('缺少世界操作界面模板，录制不能安全开始')
    if hud.ndim == 3 and hud.shape[2] == 4:
        hud = cv2.cvtColor(hud, cv2.COLOR_BGRA2BGR)
    def world_hud(state, frame):
        return world_frame_allowed(state.kind, state.source, ocr.status['last_call'], None,
                                   check_world_hud(frame, hud, bbox))
    classifier = ScreenClassifier(cache_size=1, ttl=0)
    search = None
    if manual:
        from src.autopilot.localizer import SiftCorridorLocalizer

        class HintLocalizer(SiftCorridorLocalizer):
            def _tile(self, tx, ty):
                self.check_cancelled()
                return super()._tile(tx, ty)

            def _gather(self, u0, v0, u1, v1):
                import numpy as np
                from src.autopilot.localizer import TILE
                h, w = self._gray_corridor.shape
                u0, v0 = max(0., u0), max(0., v0)
                u1, v1 = min(float(w-1), u1), min(float(h-1), v1)
                points, descriptors, count, tiles = [], [], 0, 0
                for ty in range(int(v0//TILE), int(v1//TILE)+1):
                    for tx in range(int(u0//TILE), int(u1//TILE)+1):
                        self.check_cancelled()
                        tiles += 1
                        if tiles > 144:
                            raise _SearchCancelled
                        tile = self._tile(tx, ty)
                        if len(tile.points):
                            selected = ((tile.points[:,0] >= u0) & (tile.points[:,0] <= u1)
                                        & (tile.points[:,1] >= v0) & (tile.points[:,1] <= v1))
                            count += int(np.count_nonzero(selected))
                            if count > 250_000:
                                raise _SearchCancelled
                            points.append(tile.points[selected])
                            descriptors.append(tile.descriptors[selected])
                self.check_cancelled()
                if not points:
                    return np.zeros((0,2),np.float32), np.zeros((0,128),np.float32)
                return np.concatenate(points), np.concatenate(descriptors)

        def hint_factory(check):
            hint = HintLocalizer(grid, icon_mask_enabled=mask)
            hint._tiles = _TileCache()
            hint.check_cancelled = check
            hint._matcher = _HintMatcher(hint, hint._matcher)
            return hint

        search = ManualSearch(hint_factory)
    return VisualObserver(lambda frame: classifier.classify(frame, ocr.ocr, force=True), title, registrar,
                          marker, localizer, arrow, detect_flight_pixels, world_hud, manual_search=search)
