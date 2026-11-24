"""只读手飞观测；没有巡航任务、输入通道、钩子或后台窗口回退。"""
from __future__ import annotations

import math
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
         ('Shift', 0x10))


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
    def __init__(self, classify, title, registrar, marker, localizer, arrow, flight, world_hud):
        self.classify, self.title, self.registrar, self.marker = classify, title, registrar, marker
        self.localizer, self.arrow, self.flight, self.world_hud = localizer, arrow, flight, world_hud
        self.reset()

    def reset(self):
        self.prior = None
        self.on_map = False
        reset_geometry = getattr(type(self.localizer), 'reset_geometry', None)
        if callable(reset_geometry):
            reset_geometry(self.localizer)

    def observe(self, frame, stamp):
        state = self.classify(frame)
        if state.kind == 'bigmap':
            if state.map_level != 'adventure_map' or state.map_name != self.title:
                self.reset()
                return Observation('地图标题未确认，请手动打开所选冒险地图', substep='open_map')
            if self.on_map:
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
                        return Observation(position=pos, anchor=True, substep='close_map')
            return Observation('未确认玩家标记，请保持大地图开启并移开鼠标', substep='expose_arrow')
        self.on_map = False
        if state.kind != 'world' or self.prior is None:
            self.reset()
            return Observation('请手动打开所选冒险地图，确认玩家位置', substep='open_map')
        if not self.world_hud(state, frame):
            return Observation('未确认世界操作界面，暂停按键与位置记录', substep='relocalize')
        fix = self.localizer.locate(frame, stamp, prior=self.prior, search_radius=180.)
        if not fix.accepted or fix.position is None or fix.captured_at != stamp:
            # 暂时没有纹理仍可在上次实测位置周围重试，不跨缺口连线。
            return Observation('小地图未定位，可手动开图重新定位', world_verified=True,
                               flight=self.flight(frame).status, substep='relocalize')
        self.prior = tuple(map(float, fix.position))
        arrow = self.arrow.read_frame(frame)
        return Observation(position=self.prior, heading=arrow.heading if arrow.accepted else None,
                           flight=self.flight(frame).status)


def production_observer(world, units, mask, assets, data_root, checkpoint):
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
    return VisualObserver(lambda frame: classifier.classify(frame, ocr.ocr, force=True), title, registrar,
                          marker, localizer, arrow, detect_flight_pixels, world_hud)
