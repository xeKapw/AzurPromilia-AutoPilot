"""启动安全门控检查，共享实际输入的进程/窗口身份选择器。"""
from __future__ import annotations

import ctypes


def is_admin() -> bool:
    try:
        return bool(ctypes.windll.shell32.IsUserAnAdmin())
    except Exception:
        return False


# 保留兼容常量；身份判断不再使用模糊标题匹配。
GAME_TITLE_KEYWORDS = ('蓝色星原', 'AzurPromilia', 'Project-AP', 'Azur')
GAME_WINDOW_CLASS = 'UnityWndClass'
EXPECTED_GAME_WIDTH = 1920
EXPECTED_GAME_HEIGHT = 1080


def find_game_window(target_hwnd: int | None = None, window_config: dict | None = None):
    """返回实际目标 (hwnd,title,物理客户区宽,高)；零目标不另选窗口。"""
    try:
        import win32gui
        from src.core.game_window import find_game_hwnd
        hwnd = find_game_hwnd(window_config, timeout=0) if target_hwnd is None else target_hwnd
        if not hwnd or not win32gui.IsWindow(hwnd) or not win32gui.IsWindowVisible(hwnd):
            return 0, '', 0, 0
        title = win32gui.GetWindowText(hwnd)
    except Exception:
        return 0, '', 0, 0

    try:
        if win32gui.IsIconic(hwnd):
            return hwnd, title, 0, 0
        awareness = ctypes.windll.user32.SetThreadDpiAwarenessContext
        awareness.argtypes = [ctypes.c_void_p]
        awareness.restype = ctypes.c_void_p
        previous = awareness(ctypes.c_void_p(-4))
        if not previous:
            return hwnd, title, 0, 0
        try:
            rect = win32gui.GetClientRect(hwnd)
            width, height = max(0, rect[2] - rect[0]), max(0, rect[3] - rect[1])
            if win32gui.IsIconic(hwnd):
                width, height = 0, 0
        finally:
            # 只临时改变当前线程，读取失败也恢复；不修改进程全局DPI策略。
            restored = awareness(previous)
        return hwnd, title, width if restored else 0, height if restored else 0
    except Exception:
        # 窗口身份与尺寸检查分开：未知客户区不允许退回逻辑尺寸或外框尺寸。
        return hwnd, title, 0, 0


GWL_STYLE = -16
GWL_EXSTYLE = -20
WS_CAPTION = 0x00C00000
WS_THICKFRAME = 0x00040000
WS_POPUP = 0x80000000
WS_EX_TOPMOST = 0x00000008
QUNS_RUNNING_D3D_FULL_SCREEN = 3


def detect_window_display_mode(hwnd: int) -> tuple[str, bool, str]:
    """检测目标游戏窗口显示模式：仅放行窗口化与无边框窗口，拦截独占全屏与最小化。

    返回 (mode_key, mode_ok, mode_label)。在非真实 HWND（例如单元测试 mock）下默认放行。
    """
    if not hwnd:
        return 'unknown', False, '未知'
    try:
        import win32gui
        if not win32gui.IsWindow(hwnd):
            return 'windowed', True, '窗口化'
        if win32gui.IsIconic(hwnd):
            return 'minimized', False, '已最小化'
        style = int(win32gui.GetWindowLong(hwnd, GWL_STYLE))
        ex_style = int(win32gui.GetWindowLong(hwnd, GWL_EXSTYLE))
        has_frame = bool((style & WS_CAPTION) or (style & WS_THICKFRAME))
        if has_frame:
            return 'windowed', True, '窗口化'
        # 无标题栏窗口：检查是否为 D3D 独占全屏（SHQueryUserNotificationState 或 Unity 置顶独占全屏样式）
        is_d3d_fs = False
        try:
            state = ctypes.c_int(0)
            hr = ctypes.windll.shell32.SHQueryUserNotificationState(ctypes.byref(state))
            if hr == 0 and state.value == QUNS_RUNNING_D3D_FULL_SCREEN:
                fg = win32gui.GetForegroundWindow()
                if not fg or fg == hwnd:
                    is_d3d_fs = True
        except Exception:
            pass
        if is_d3d_fs or ((ex_style & WS_EX_TOPMOST) and (style & WS_POPUP)):
            return 'exclusive_fullscreen', False, '独占全屏'
        return 'borderless', True, '无边框'
    except Exception:
        return 'windowed', True, '窗口化'


MIN_GAME_WIDTH = 1280
MIN_GAME_HEIGHT = 720
_SAVED_WINDOW_GEOMETRY: dict[int, tuple[int, int, int, int, int]] = {}


def is_supported_16_9_resolution(width: int, height: int) -> bool:
    """放行标准 16:9 分辨率（下限 1280×720，含 1366×768 / 1600×900 / 1920×1080 / 2560×1440 / 3840×2160）。"""
    if width < MIN_GAME_WIDTH or height < MIN_GAME_HEIGHT:
        return False
    if width == EXPECTED_GAME_WIDTH and height == EXPECTED_GAME_HEIGHT:
        return True
    return abs((float(width) / float(height)) - (16.0 / 9.0)) <= 0.025


def toggle_game_borderless_fullscreen(target_hwnd: int | None = None, window_config: dict | None = None) -> dict:
    """一键切换游戏窗口的「伪无边框全屏」与普通窗口化（仅改窗口样式与尺寸，不触发独占全屏）。"""
    from ctypes import wintypes
    import win32gui

    hwnd, title, width, height = find_game_window(target_hwnd, window_config)
    if not hwnd or not win32gui.IsWindow(hwnd):
        return {'ok': False, 'error': '未检测到运行中的游戏窗口，请先打开游戏'}

    user32 = ctypes.windll.user32
    SWP_FRAMECHANGED = 0x0020
    SWP_SHOWWINDOW = 0x0040
    HWND_NOTOPMOST = -2
    WS_OVERLAPPEDWINDOW = 0x00CF0000
    WS_MINIMIZEBOX = 0x00020000
    WS_MAXIMIZEBOX = 0x00010000
    WS_SYSMENU = 0x00080000
    MONITOR_DEFAULTTONEAREST = 2

    class _MONITORINFO(ctypes.Structure):
        _fields_ = [
            ('cbSize', wintypes.DWORD),
            ('rcMonitor', wintypes.RECT),
            ('rcWork', wintypes.RECT),
            ('dwFlags', wintypes.DWORD),
        ]

    if win32gui.IsIconic(hwnd):
        win32gui.ShowWindow(hwnd, 9)  # SW_RESTORE

    awareness = user32.SetThreadDpiAwarenessContext
    awareness.argtypes = [ctypes.c_void_p]
    awareness.restype = ctypes.c_void_p
    prev_dpi = awareness(ctypes.c_void_p(-4))
    try:
        style = int(win32gui.GetWindowLong(hwnd, GWL_STYLE))
        has_frame = bool((style & WS_CAPTION) or (style & WS_THICKFRAME))
        hmon = user32.MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST)
        mi = _MONITORINFO()
        mi.cbSize = ctypes.sizeof(_MONITORINFO)
        if not hmon or not user32.GetMonitorInfoW(hmon, ctypes.byref(mi)):
            return {'ok': False, 'error': '无法获取游戏所在显示器分辨率'}
        ml, mt, mr, mb = mi.rcMonitor.left, mi.rcMonitor.top, mi.rcMonitor.right, mi.rcMonitor.bottom
        mw, mh = mr - ml, mb - mt
        if has_frame:
            # 切入伪无边框前先记住原始样式和外框坐标，切回时原样无损恢复
            wrect = wintypes.RECT()
            if user32.GetWindowRect(hwnd, ctypes.byref(wrect)):
                _SAVED_WINDOW_GEOMETRY[hwnd] = (
                    style, wrect.left, wrect.top, wrect.right - wrect.left, wrect.bottom - wrect.top,
                )
            new_style = style & ~(WS_CAPTION | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU)
            win32gui.SetWindowLong(hwnd, GWL_STYLE, new_style)
            user32.SetWindowPos(hwnd, HWND_NOTOPMOST, ml, mt, mw, mh, SWP_FRAMECHANGED | SWP_SHOWWINDOW)
            mode = 'borderless'
            msg = f'已切换为伪无边框全屏（{mw}×{mh}）'
        else:
            saved = _SAVED_WINDOW_GEOMETRY.pop(hwnd, None)
            if saved is not None:
                orig_style, ox, oy, ow, oh = saved
                win32gui.SetWindowLong(hwnd, GWL_STYLE, orig_style)
                user32.SetWindowPos(hwnd, HWND_NOTOPMOST, ox, oy, ow, oh, SWP_FRAMECHANGED | SWP_SHOWWINDOW)
            else:
                new_style = style | WS_OVERLAPPEDWINDOW
                ex_style = int(win32gui.GetWindowLong(hwnd, GWL_EXSTYLE))
                win32gui.SetWindowLong(hwnd, GWL_STYLE, new_style)
                tw, th = (1600, 900) if mw <= 1920 else (1920, 1080)
                rect = wintypes.RECT(0, 0, tw, th)
                dpi = 96
                try:
                    d = int(user32.GetDpiForWindow(hwnd))
                    if d >= 72:
                        dpi = d
                except Exception:
                    pass
                try:
                    user32.AdjustWindowRectExForDpi(ctypes.byref(rect), new_style, False, ex_style, dpi)
                except Exception:
                    user32.AdjustWindowRectEx(ctypes.byref(rect), new_style, False, ex_style)
                ow, oh = rect.right - rect.left, rect.bottom - rect.top
                ox = ml + max(0, (mw - ow) // 2)
                oy = mt + max(0, (mh - oh) // 2)
                user32.SetWindowPos(hwnd, HWND_NOTOPMOST, ox, oy, ow, oh, SWP_FRAMECHANGED | SWP_SHOWWINDOW)
            mode = 'windowed'
            msg = '已恢复窗口化'
    finally:
        if prev_dpi:
            awareness(prev_dpi)

    _, _, nw, nh = find_game_window(hwnd)
    if mode == 'windowed' and nw > 0 and nh > 0:
        msg = f'已恢复窗口化（{nw}×{nh}）'
    return {'ok': True, 'mode': mode, 'width': nw, 'height': nh, 'message': msg}


def game_gate(target_hwnd: int | None = None, window_config: dict | None = None) -> dict:
    """只读校验物理客户区为支持的 16:9 分辨率（优先 1920×1080，自动适配 ≥1280×720 标准 16:9）且为窗口化/无边框。"""
    hwnd, title, width, height = find_game_window(target_hwnd, window_config)
    mode_key, mode_ok, mode_label = detect_window_display_mode(hwnd) if hwnd else ('unknown', False, '未知')
    is_native_1080p = bool(hwnd and width == EXPECTED_GAME_WIDTH and height == EXPECTED_GAME_HEIGHT)
    size_ok = bool(hwnd and is_supported_16_9_resolution(width, height))
    resolution_ok = bool(size_ok and mode_ok)
    current = f'{width}×{height}' if width > 0 and height > 0 else '未知'
    if not hwnd:
        reason = '未检测到目标游戏窗口'
    elif mode_key == 'exclusive_fullscreen':
        reason = f'当前独占全屏（{current}），请改为窗口化或伪无边框'
    elif width <= 0 or height <= 0 or mode_key == 'minimized':
        reason = '游戏窗口已最小化或尺寸未知，请恢复窗口'
    elif not size_ok:
        reason = f'当前 {current}，需 16:9 窗口化或伪无边框，如需恢复请在游戏内调整'
    else:
        reason = ''
    return {'ok': resolution_ok, 'hwnd': hwnd, 'title': title,
            'width': width, 'height': height, 'connected': bool(hwnd),
            'expected_width': EXPECTED_GAME_WIDTH, 'expected_height': EXPECTED_GAME_HEIGHT,
            'is_native_1080p': is_native_1080p,
            'current': current, 'reason': reason, 'resolution_ok': resolution_ok,
            'window_mode': mode_key, 'window_mode_ok': mode_ok, 'window_mode_label': mode_label}
