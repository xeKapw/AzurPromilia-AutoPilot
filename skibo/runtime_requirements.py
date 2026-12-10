"""离线检查 Windows 桌面环境；导入、检测均不加载 CLR 或启动任何程序。"""
from __future__ import annotations

import os
from pathlib import Path
import re
import sys

from . import desktop


_REQUIREMENTS = (
    {
        'id': 'dotnet_desktop8',
        'name': '.NET 8 Desktop Runtime (x64)',
        'description': '可选：用于后台子会话、独立桌面与原生截图加速；未安装仍可使用常规前台功能。需要 x64 的 .NET 8 稳定版桌面运行时及配套核心运行时；SDK 若包含它们也适用。',
        'download_url': 'https://aka.ms/dotnet/8.0/windowsdesktop-runtime-win-x64.exe',
        'docs_url': 'https://dotnet.microsoft.com/en-us/download/dotnet/8.0',
        'required': False,
        'windows_default': 'Windows 10/11 不保证预装，需要检测。',
    },
    {
        'id': 'webview2',
        'name': 'Microsoft Edge WebView2 Runtime',
        'description': '桌面界面需要 WebView2 Evergreen Runtime；普通 Edge 浏览器不能代替它。',
        'download_url': 'https://go.microsoft.com/fwlink/p/?LinkId=2124703',
        'docs_url': 'https://developer.microsoft.com/microsoft-edge/webview2/',
        'required': True,
        'windows_default': 'Windows 11 自带，绝大多数 Windows 10 已有；仍需检测。',
    },
    {
        'id': 'net_framework',
        'name': '.NET Framework',
        'description': '备用桌面需要 4.7.2 或更高版本；与 .NET 8 Desktop Runtime 独立，不互相替代。',
        'download_url': 'https://dotnet.microsoft.com/en-us/download/dotnet-framework/net48',
        'docs_url': 'https://learn.microsoft.com/en-us/dotnet/framework/migration-guide/versions-and-dependencies',
        'required': False,
        'windows_default': 'Windows 10/11 内置 .NET Framework 4.x，较新版本通常自带 4.8/4.8.1。',
    },
)
_DOWNLOADS = {row['id']: row['download_url'] for row in _REQUIREMENTS}
_DOTNET_KEY = r'SOFTWARE\dotnet\Setup\InstalledVersions\x64'
_FRAMEWORK_KEY = r'SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full'
_STABLE_VERSION = re.compile(r'(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)')
_FRAMEWORK_RELEASES = (
    (533320, '4.8.1'), (528040, '4.8'), (461808, '4.7.2'),
    (461308, '4.7.1'), (460798, '4.7'), (394802, '4.6.2'),
    (394254, '4.6.1'), (393295, '4.6'), (379893, '4.5.2'),
    (378675, '4.5.1'), (378389, '4.5'),
)


def _registry_values(registry, path, name):
    if registry is None:
        return
    # .NET 的注册项可能位于 32 位注册表视图；架构由 InstalledVersions\x64 指定。
    for view in (registry.KEY_WOW64_64KEY, registry.KEY_WOW64_32KEY):
        try:
            with registry.OpenKey(registry.HKEY_LOCAL_MACHINE, path, 0, registry.KEY_READ | view) as key:
                yield registry.QueryValueEx(key, name)[0]
        except OSError:
            continue


def _dotnet_roots(registry, environ):
    candidates = list(_registry_values(registry, _DOTNET_KEY, 'InstallLocation'))
    program64 = environ.get('ProgramW6432')
    if program64:
        candidates.append(str(Path(program64) / 'dotnet'))
    # 32 位进程的 ProgramFiles 指向 x86，不能拿来判断 x64 运行时。
    if environ.get('PROCESSOR_ARCHITECTURE', '').upper() in ('AMD64', 'ARM64'):
        program_files = environ.get('ProgramFiles')
        if program_files:
            candidates.append(str(Path(program_files) / 'dotnet'))
    roots = []
    for value in candidates:
        if not isinstance(value, str) or not value or '\x00' in value:
            continue
        # 拒绝相对路径及 UNC，避免探测网络共享或当前工作目录。
        path = Path(value)
        if not path.is_absolute() or value.startswith(('\\\\', '//')):
            continue
        if path not in roots:
            roots.append(path)
    return roots


def _versions(directory, *, runtime=False):
    try:
        entries = list(directory.iterdir())
    except OSError:
        return []
    versions = []
    for entry in entries:
        match = _STABLE_VERSION.fullmatch(entry.name)
        if match:
            version = tuple(map(int, match.groups()))
            if version >= (8, 0, 0) and (not runtime or version[:2] == (8, 0)):
                versions.append((version, entry))
    return sorted(versions, reverse=True)


def _files_present(directory, names):
    try:
        return all((directory / name).is_file() and (directory / name).stat().st_size > 0 for name in names)
    except OSError:
        return False


def _x64_pe(path):
    """只读 PE 头，防止将 x86/ARM64 或空占位文件误认为可用的 x64 本机组件。"""
    try:
        with path.open('rb') as stream:
            header = stream.read(64)
            if len(header) != 64 or header[:2] != b'MZ':
                return False
            offset = int.from_bytes(header[60:64], 'little')
            if not 64 <= offset <= 1024 * 1024:
                return False
            stream.seek(offset)
            return stream.read(6) == b'PE\x00\x00\x64\x86'
    except OSError:
        return False


def _desktop_version(registry, environ):
    found = []
    for root in _dotnet_roots(registry, environ):
        if not _x64_pe(root / 'dotnet.exe'):
            continue
        # 较新的稳定版 hostfxr 也能承载已安装的 .NET 8。
        if not any(_x64_pe(path / 'hostfxr.dll') for _, path in _versions(root / 'host' / 'fxr')):
            continue
        cores = [version for version, path in _versions(root / 'shared' / 'Microsoft.NETCore.App', runtime=True)
                 if _files_present(path, ('System.Private.CoreLib.dll', 'Microsoft.NETCore.App.deps.json',
                                          'Microsoft.NETCore.App.runtimeconfig.json'))
                 and _x64_pe(path / 'coreclr.dll') and _x64_pe(path / 'hostpolicy.dll')]
        for version, path in _versions(root / 'shared' / 'Microsoft.WindowsDesktop.App', runtime=True):
            if any(core >= version for core in cores) and _files_present(path, (
                    'System.Windows.Forms.dll', 'PresentationFramework.dll',
                    'Microsoft.WindowsDesktop.App.deps.json', 'Microsoft.WindowsDesktop.App.runtimeconfig.json')):
                found.append(version)
    return '.'.join(map(str, max(found))) if found else None


def _framework_version(registry):
    release = max((value for value in _registry_values(registry, _FRAMEWORK_KEY, 'Release')
                   if type(value) is int), default=0)
    version = next((version for minimum, version in _FRAMEWORK_RELEASES if release >= minimum), None)
    return version, release >= 461808


def runtime_requirements(*, registry=None, environ=None, platform=None, webview_version=None) -> list[dict]:
    """返回设置页可直接使用的状态，不包含安装路径；available 表示满足此项要求。

    .NET Framework 额外返回 supported（>= 4.7.2），保留过旧版本号供提示。
    注入 registry/environ/platform/webview_version 可完全使用假环境检测。
    """
    versions = dict.fromkeys(_DOWNLOADS)
    framework_supported = False
    if (sys.platform if platform is None else platform) == 'win32':
        if registry is None:
            try:
                import winreg as registry
            except ImportError:
                pass
        versions['dotnet_desktop8'] = _desktop_version(registry, os.environ if environ is None else environ)
        versions['net_framework'], framework_supported = _framework_version(registry)
        try:
            value = webview_version() if webview_version is not None else desktop.webview2_version(registry=registry)
        except OSError:
            value = None
        if isinstance(value, str) and re.fullmatch(r'[0-9]+(?:\.[0-9]+)*', value) and any(int(p) for p in value.split('.')):
            versions['webview2'] = value
    rows = [dict(spec, available=versions[spec['id']] is not None, version=versions[spec['id']])
            for spec in _REQUIREMENTS]
    rows[2].update(available=framework_supported, supported=framework_supported)
    return rows


def _task_dialog(missing):
    import ctypes as c

    # commctrl.h 的 TASKDIALOGCONFIG/TASKDIALOG_BUTTON 使用 1 字节对齐。
    class Button(c.Structure):
        _pack_ = 1
        _fields_ = [('id', c.c_int32), ('text', c.c_wchar_p)]

    class Config(c.Structure):
        _pack_ = 1
        _fields_ = [
            ('cbSize', c.c_uint32), ('hwndParent', c.c_void_p), ('hInstance', c.c_void_p),
            ('dwFlags', c.c_uint32), ('dwCommonButtons', c.c_uint32), ('pszWindowTitle', c.c_wchar_p),
            ('hMainIcon', c.c_void_p), ('pszMainInstruction', c.c_wchar_p), ('pszContent', c.c_wchar_p),
            ('cButtons', c.c_uint32), ('pButtons', c.POINTER(Button)), ('nDefaultButton', c.c_int32),
            ('cRadioButtons', c.c_uint32), ('pRadioButtons', c.POINTER(Button)), ('nDefaultRadioButton', c.c_int32),
            ('pszVerificationText', c.c_wchar_p), ('pszExpandedInformation', c.c_wchar_p),
            ('pszExpandedControlText', c.c_wchar_p), ('pszCollapsedControlText', c.c_wchar_p),
            ('hFooterIcon', c.c_void_p), ('pszFooter', c.c_wchar_p), ('pfCallback', c.c_void_p),
            ('lpCallbackData', c.c_ssize_t), ('cxWidth', c.c_uint32),
        ]

    actions = {1000 + index: 'download:' + row['id'] for index, row in enumerate(missing)}
    buttons = [(1000 + index, '下载 ' + row['name']) for index, row in enumerate(missing)]
    buttons += [(100, '重新检测'), (2, '退出')]
    native_buttons = (Button * len(buttons))(*(Button(*button) for button in buttons))
    config = Config()
    config.cbSize = c.sizeof(Config)
    config.dwFlags = 0x08 | 0x10  # 允许关闭/取消，使用命令链接按钮。
    config.pszWindowTitle = 'APAP · 缺少运行环境'
    config.pszMainInstruction = '请安装所需运行环境'
    config.pszContent = '\n'.join(row['name'] for row in missing) + '\n\n下载按钮只打开微软官方地址，请自行安装。安装完成后点击“重新检测”。'
    config.cButtons, config.pButtons, config.nDefaultButton = len(buttons), native_buttons, 100
    task_dialog = c.WinDLL('comctl32.dll').TaskDialogIndirect
    task_dialog.argtypes = [c.POINTER(Config), c.POINTER(c.c_int32), c.POINTER(c.c_int32), c.POINTER(c.c_int32)]
    task_dialog.restype = c.c_int32
    selected = c.c_int32()
    if task_dialog(c.byref(config), c.byref(selected), None, None) != 0:
        raise OSError('无法显示运行环境提示')
    return 'recheck' if selected.value == 100 else actions.get(selected.value, 'exit')


def _message_box_dialog(missing):
    """无 Common Controls v6 时使用系统消息框，逐项提供下载、重新检测及退出。"""
    import ctypes as c

    message_box = c.WinDLL('user32.dll').MessageBoxW
    message_box.argtypes = [c.c_void_p, c.c_wchar_p, c.c_wchar_p, c.c_uint32]
    message_box.restype = c.c_int32
    title = 'APAP · 缺少运行环境'
    for row in missing:
        text = (row['name'] + '\n' + _DOWNLOADS[row['id']]
                + '\n\n是：打开微软官方下载，请自行安装。\n否：下一项 / 重新检测。\n取消：退出。')
        result = message_box(None, text, title, 0x23)  # YESNOCANCEL | ICONQUESTION
        if result == 6:
            return 'download:' + row['id']
        if result != 7:
            return 'exit'
    result = message_box(None, '完成安装后点击“重试”重新检测；点击“取消”退出。', title, 0x35)
    return 'recheck' if result == 4 else 'exit'


def _native_dialog(missing):
    if sys.platform != 'win32':
        return 'exit'
    try:
        return _task_dialog(missing)
    except (OSError, AttributeError):
        try:
            return _message_box_dialog(missing)
        except (OSError, AttributeError):
            return 'exit'


def _open_download(url):
    import webbrowser
    try:
        return webbrowser.open(url, new=2)
    except (OSError, webbrowser.Error):
        return False


def ensure_runtime_requirements(required_ids, *, show_dialog=True, detector=None, dialog=None, open_url=None) -> bool:
    """主线程在创建原生主窗口前调用；只打开固定官方下载地址，不下载或执行安装器。

    dialog(missing) 返回 download:<id>、recheck 或 exit；重新检测时重新调用 detector()。
    show_dialog=False 只返回布尔状态；调用方可用 runtime_requirements() 打印逐项状态。
    """
    requested = set((required_ids,) if isinstance(required_ids, str) else required_ids)
    unknown = requested.difference(_DOWNLOADS)
    if unknown:
        raise ValueError('未知运行环境 ID：' + ', '.join(sorted(unknown)))
    detect = runtime_requirements if detector is None else detector
    prompt = _native_dialog if dialog is None else dialog
    opener = _open_download if open_url is None else open_url

    def check():
        states = {row['id']: row for row in detect()}
        return [dict(spec, **{key: states.get(spec['id'], {}).get(key, default)
                             for key, default in (('available', False), ('version', None))})
                for spec in _REQUIREMENTS if spec['id'] in requested
                and states.get(spec['id'], {}).get('available') is not True]

    missing = check() if requested else []
    while missing:
        if not show_dialog:
            return False
        action = prompt(missing)
        if action == 'recheck':
            missing = check()
        elif action in {'download:' + row['id'] for row in missing}:
            try:
                if opener(_DOWNLOADS[action.removeprefix('download:')]) is False:
                    return False
            except OSError:
                return False
        else:
            return False
    return True
