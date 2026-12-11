"""WebView2 clipped to the discovery markers, filters and open detail card."""
from __future__ import annotations

import json
import logging
import math
from pathlib import Path
import time
from urllib.parse import urlsplit


def hit_regions(values, width, height):
    """Convert normalized DOM shapes into physical client pixels."""
    for row in values:
        if not isinstance(row, list) or len(row) not in (4, 5) or not all(
                type(n) in (int, float) and math.isfinite(n) for n in row[:4]):
            continue
        x1, y1, x2, y2 = (max(0., min(1., n)) for n in row[:4])
        left, top = math.floor(x1*width), math.floor(y1*height)
        right, bottom = math.ceil(x2*width), math.ceil(y2*height)
        if right > left and bottom > top:
            w, h = right-left, bottom-top
            shape = row[4] if len(row) == 5 else 0
            if shape != 'diamond':
                shape = min(w//2, h//2, round(shape*width)) if (
                    type(shape) in (int, float) and 0 <= shape <= 1) else 0
            yield left, top, w, h, shape


def reset_region_for(previous, current):
    """Keep the last DOM region during projection-only updates."""
    return (previous and previous[:3]) != (current and current[:3])


def run_window(host):
    import pythoncom
    pythoncom.CoInitializeEx(pythoncom.COINIT_APARTMENTTHREADED)
    try:
        _run_forms(host)
    except Exception:
        logging.getLogger(__name__).exception('Game map overlay window failed')
    finally:
        host.overlay_hwnd = 0
        pythoncom.CoUninitialize()


def _run_forms(host):
    import ctypes
    import platform
    import win32con
    import win32gui
    from skibo.desktop_clr import prepare_desktop_clr
    prepare_desktop_clr()
    from webview.util import interop_dll_path
    arch = 'win-x86' if ctypes.sizeof(ctypes.c_void_p) == 4 else (
        'win-arm64' if platform.machine().lower() == 'arm64' else 'win-x64')
    # Preload the matching loader by absolute path, including in native-host and child-worker modes.
    loader = ctypes.WinDLL(str(Path(interop_dll_path(arch)) / 'WebView2Loader.dll'))
    from System import Uri
    from System.Diagnostics import Process
    from System.Drawing import Color, Point, Rectangle, Region
    from System.Drawing.Drawing2D import GraphicsPath
    from System.Windows.Forms import Application, DockStyle, Form, FormBorderStyle, FormStartPosition, Timer
    from Microsoft.Web.WebView2.WinForms import CoreWebView2CreationProperties, WebView2

    user = ctypes.windll.user32
    user.SetThreadDpiAwarenessContext(ctypes.c_void_p(-4))
    user.SetWindowPos.argtypes = [
        ctypes.c_void_p, ctypes.c_void_p,
        ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int,
        ctypes.c_uint,
    ]
    user.SetWindowPos.restype = ctypes.c_bool
    form = Form()
    form.Text = 'APAP · 游戏地图发现'
    form.FormBorderStyle = getattr(FormBorderStyle, 'None')
    form.ShowInTaskbar = False
    form.StartPosition = FormStartPosition.Manual
    form.Location = Point(-32000, -32000)
    form.TopMost = True
    # Clipping via form.Region handles transparency & click-through natively without
    # WS_EX_LAYERED / TransparencyKey, which breaks WebView2 DirectComposition on Win11.
    form.BackColor = Color.FromArgb(24, 24, 32)
    view = WebView2()
    view.DefaultBackgroundColor = Color.FromArgb(24, 24, 32)
    props = CoreWebView2CreationProperties()
    session_id = Process.GetCurrentProcess().SessionId
    props.UserDataFolder = str(Path(host.root) / 'desktop-profile' / f'game-map-{session_id}')
    view.CreationProperties = props
    view.Dock = DockStyle.Fill
    form.Controls.Add(view)
    hwnd = form.Handle.ToInt64()
    host.overlay_hwnd = hwnd
    style = win32gui.GetWindowLong(hwnd, win32con.GWL_EXSTYLE)
    win32gui.SetWindowLong(hwnd, win32con.GWL_EXSTYLE, style | win32con.WS_EX_NOACTIVATE | win32con.WS_EX_TOOLWINDOW)
    # Detach WinForms' hidden non-topmost ParkingWindow owner (created by ShowInTaskbar=False),
    # otherwise Windows silently refuses WS_EX_TOPMOST on SetWindowPos(-1).
    win32gui.SetWindowLong(hwnd, win32con.GWL_HWNDPARENT, 0)
    user.SetWindowDisplayAffinity(ctypes.c_void_p(hwnd), 0x11)
    region = Region()
    region.MakeEmpty()
    form.Region = region
    last_rects = ()
    bounds = None
    last = None
    generation = 0
    ready = False
    topmost_tick = 0
    _HWND_TOPMOST = ctypes.c_void_p(-1)
    origin = urlsplit(host.url)

    def local(uri):
        parts = urlsplit(str(uri))
        return (parts.scheme, parts.netloc, parts.path) == (origin.scheme, origin.netloc, origin.path)

    def set_region(rects):
        nonlocal region, last_rects
        rects = tuple(rects)
        if rects == last_rects:
            return
        new = Region()
        new.MakeEmpty()
        for x, y, w, h, shape in rects:
            if not shape:
                new.Union(Rectangle(x, y, w, h))
                continue
            path = GraphicsPath()
            try:
                if shape == 'diamond':
                    path.AddLines([Point(x + w//2, y), Point(x + w, y + h//2),
                                   Point(x + w//2, y + h), Point(x, y + h//2)])
                else:
                    diameter = shape * 2
                    path.AddArc(x, y, diameter, diameter, 180, 90)
                    path.AddArc(x + w - diameter, y, diameter, diameter, 270, 90)
                    path.AddArc(x + w - diameter, y + h - diameter, diameter, diameter, 0, 90)
                    path.AddArc(x, y + h - diameter, diameter, diameter, 90, 90)
                path.CloseFigure()
                new.Union(path)
            finally:
                path.Dispose()
        form.Region = new
        region.Dispose()
        region = new
        last_rects = rects

    def message(_, event):
        nonlocal ready
        if not local(event.Source):
            return
        data = json.loads(event.WebMessageAsJson)
        if data == 'ready':
            if not ready:
                logging.getLogger(__name__).info('Game map overlay WebView2 ready')
            ready = True
        elif isinstance(data, dict) and last and bounds:
            msg_gen = data.get('generation')
            if isinstance(msg_gen, int) and msg_gen >= generation - 2:
                values = data.get('regions')
                if isinstance(values, list):
                    rects = list(hit_regions(values, bounds[2], bounds[3]))
                    changed_cnt = len(rects) != len(last_rects)
                    set_region(rects)
                    if changed_cnt:
                        ex_now = win32gui.GetWindowLong(hwnd, win32con.GWL_EXSTYLE)
                        logging.getLogger(__name__).info(
                            'Game map overlay regions updated: gen=%s/%s count=%d topmost=%s vis=%s sample=%s',
                            msg_gen, generation, len(rects),
                            bool(ex_now & win32con.WS_EX_TOPMOST),
                            bool(win32gui.IsWindowVisible(hwnd)),
                            rects[:2],
                        )

    def initialized(_, event):
        if not event.IsSuccess:
            logging.getLogger(__name__).error('Game map WebView2 initialization failed: %s', event.InitializationException)
            Application.ExitThread()
            return
        core = view.CoreWebView2
        core.Settings.AreDefaultContextMenusEnabled = False
        core.Settings.AreDevToolsEnabled = False
        def navigation(_, args):
            if not local(args.Uri):
                args.Cancel = True
        def new_window(_, args):
            args.Handled = True
        core.NavigationStarting += navigation
        core.NewWindowRequested += new_window
        core.WebMessageReceived += message

    def _promote_topmost(rect_bounds=None, *, show=False):
        flags = win32con.SWP_NOACTIVATE
        if show:
            flags |= win32con.SWP_SHOWWINDOW
        if rect_bounds is not None:
            user.SetWindowPos(
                ctypes.c_void_p(hwnd), _HWND_TOPMOST,
                int(rect_bounds[0]), int(rect_bounds[1]), int(rect_bounds[2]), int(rect_bounds[3]),
                flags,
            )
        else:
            user.SetWindowPos(
                ctypes.c_void_p(hwnd), _HWND_TOPMOST,
                0, 0, 0, 0,
                flags | win32con.SWP_NOMOVE | win32con.SWP_NOSIZE,
            )

    def tick(_, __):
        nonlocal last, generation, bounds, topmost_tick
        if host.stopped.is_set():
            Application.ExitThread()
            return
        if not ready:
            return
        state = host.current
        if state and (time.perf_counter()-state.captured > 1.5
                      or win32gui.GetForegroundWindow() not in (state.hwnd, hwnd)):
            state = None
        signature = (state.map_id, state.hwnd, state.bounds, state.projection) if state else None
        if signature == last:
            if state is not None:
                topmost_tick += 1
                if topmost_tick >= 8:
                    topmost_tick = 0
                    _promote_topmost(None, show=False)
            return
        opening = last is None
        if reset_region_for(last, signature):
            set_region(())
        last = signature
        generation += 1
        payload = {'generation': generation}
        if state:
            bounds_changed = state.bounds != bounds
            if bounds_changed:
                bounds = state.bounds
                form.SetBounds(bounds[0], bounds[1], bounds[2], bounds[3])
            if opening or bounds_changed:
                win32gui.ShowWindow(hwnd, win32con.SW_SHOWNOACTIVATE)
                _promote_topmost(bounds, show=True)
                topmost_tick = 0
            if opening:
                ex_now = win32gui.GetWindowLong(hwnd, win32con.GWL_EXSTYLE)
                logging.getLogger(__name__).info(
                    'Game map overlay showing: map=%s gen=%d bounds=%s topmost=%s',
                    state.map_id, generation, bounds, bool(ex_now & win32con.WS_EX_TOPMOST),
                )
            payload.update(mapId=state.map_id, projection=state.projection, roundedRegions=True)
        else:
            topmost_tick = 0
            win32gui.ShowWindow(hwnd, win32con.SW_HIDE)
        view.CoreWebView2.PostWebMessageAsJson(json.dumps(payload))

    timer = Timer()
    timer.Interval = 80
    timer.Tick += tick
    view.CoreWebView2InitializationCompleted += initialized
    try:
        form.Show()
        view.Source = Uri(host.url)
        timer.Start()
        Application.Run()
    finally:
        timer.Stop()
        timer.Dispose()
        form.Dispose()
        region.Dispose()
