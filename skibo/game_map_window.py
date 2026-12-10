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
    form = Form()
    form.Text = 'APAP · 游戏地图发现'
    form.FormBorderStyle = getattr(FormBorderStyle, 'None')
    form.ShowInTaskbar = False
    form.StartPosition = FormStartPosition.Manual
    form.Location = Point(-32000, -32000)
    form.TopMost = True
    # WebView2's transparent canvas exposes the WinForms background.
    clear = Color.FromArgb(1, 2, 3)
    form.BackColor = clear
    form.TransparencyKey = clear
    view = WebView2()
    view.DefaultBackgroundColor = Color.Transparent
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
    user.SetWindowDisplayAffinity(ctypes.c_void_p(hwnd), 0x11)
    region = Region()
    region.MakeEmpty()
    form.Region = region
    last_rects = ()
    bounds = None
    last = None
    generation = 0
    ready = False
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
            ready = True
        elif isinstance(data, dict) and data.get('generation') == generation and last and bounds:
            values = data.get('regions')
            if isinstance(values, list):
                set_region(hit_regions(values, bounds[2], bounds[3]))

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

    def tick(_, __):
        nonlocal last, generation, bounds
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
            return
        opening = last is None
        if reset_region_for(last, signature):
            set_region(())
        last = signature
        generation += 1
        payload = {'generation': generation}
        if state:
            if state.bounds != bounds:
                bounds = state.bounds
                win32gui.SetWindowPos(hwnd, win32con.HWND_TOPMOST, *bounds, win32con.SWP_NOACTIVATE)
            if opening:
                win32gui.ShowWindow(hwnd, win32con.SW_SHOWNOACTIVATE)
            payload.update(mapId=state.map_id, projection=state.projection, roundedRegions=True)
        else:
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
