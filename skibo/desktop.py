"""桌面启动辅助：资源目录、用户数据目录与 Windows 前置条件；导入无副作用。"""
from __future__ import annotations

from pathlib import Path
import sys

WEBVIEW2_GUID = '{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}'
WEBVIEW2_DOWNLOAD = 'https://developer.microsoft.com/microsoft-edge/webview2/'


def resource_root():
    return Path(getattr(sys, '_MEIPASS', Path(__file__).resolve().parents[1])).resolve()


def data_root(requested=None):
    if requested:
        return Path(requested).expanduser().resolve()
    if getattr(sys, 'frozen', False):
        return Path(sys.executable).resolve().parent
    return Path(__file__).resolve().parents[1]


def webview2_version(registry=None):
    """只检查 Evergreen Runtime，不把普通 Edge 浏览器冒充 WebView2。"""
    if sys.platform != 'win32':
        return None
    if registry is None:
        import winreg as registry
    for hive in (registry.HKEY_CURRENT_USER, registry.HKEY_LOCAL_MACHINE):
        for prefix in ('SOFTWARE', r'SOFTWARE\WOW6432Node'):
            path = prefix + rf'\Microsoft\EdgeUpdate\Clients\{WEBVIEW2_GUID}'
            try:
                with registry.OpenKey(hive, path) as key:
                    version, _kind = registry.QueryValueEx(key, 'pv')
                if isinstance(version, str) and version != '0.0.0.0' and all(p.isdecimal() for p in version.split('.')):
                    return version
            except OSError:
                continue
    return None


def is_admin():
    if sys.platform != 'win32':
        return False
    import ctypes
    return bool(ctypes.windll.shell32.IsUserAnAdmin())


def notify_error(message, *, show_dialog=True):
    if sys.stderr is not None:
        print(message, file=sys.stderr, flush=True)
    if show_dialog and sys.platform == 'win32':
        import ctypes
        ctypes.windll.user32.MessageBoxW(None, message, 'Autopilot-AzurPromilia · 无法启动', 0x10)
