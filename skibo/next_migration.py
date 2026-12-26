"""Opt-in migration for classic APAP. Each product keeps its own installation and data."""
from __future__ import annotations

import hashlib
from http.client import HTTPException
import json
import os
from pathlib import Path
import queue
import re
import subprocess
import tempfile
import threading
from typing import NamedTuple
from urllib.request import Request, urlopen

GITHUB = 'https://github.com/xeKapw/AzurPromilia-AutoPilot/releases'
CNB = 'https://cnb.cool/APAPteam/AzurPromilia-AutoPilot/-/releases'
INDEX = 'https://api.github.com/repos/xeKapw/AzurPromilia-AutoPilot/releases?per_page=30'


class Setup(NamedTuple):
    tag: str
    name: str
    size: int
    sha: str

    def url(self, origin):
        return f'{origin}/download/{self.tag}/{self.name}'


# The verified release bundled as metadata remains usable when GitHub is inaccessible.
BASE = Setup('beta-v0.2.4', 'APAP-NEXT-0.2.4-win-x64-Setup.exe', 193486884,
             'ca48afc2bfd289b02ca9f3a76699a4636dc1c012dfccaee8c0bd05be70224790')


def select_setup(releases):
    best, rank = BASE, (0, 2, 4, 0)
    for release in releases:
        tag = release.get('tag_name', '')
        m = re.fullmatch(r'(beta-|rc-)?v(\d{1,5})\.(\d{1,5})\.(\d{1,5})', tag)
        if not m or release.get('draft') or (not m[1] and release.get('prerelease')):
            continue
        version = tuple(int(s) for s in m.groups()[1:])
        candidate = (*version, {'beta-': 0, 'rc-': 1, None: 2}[m[1]])
        if candidate <= rank:
            continue
        name = 'APAP-NEXT-%d.%d.%d-win-x64-Setup.exe' % version
        for asset in release.get('assets') or []:
            if asset.get('name') != name or asset.get('state') != 'uploaded':
                continue
            sha = re.fullmatch(r'sha256:([a-f0-9]{64})', asset.get('digest') or '')
            size = asset.get('size', 0)
            if sha and 0 < size <= 1024**3:
                best, rank = Setup(tag, name, size, sha[1]), candidate
    return best


def request(url, timeout):
    return urlopen(Request(url, headers={'User-Agent': 'APAP-Classic-Migration/93'}), timeout=timeout)


def latest():
    try:
        with request(INDEX, 6) as response:
            if response.geturl() != INDEX:
                return BASE
            return select_setup(json.loads(response.read(4 * 1024**2)))
    except (OSError, ValueError, AttributeError, TypeError, EOFError, HTTPException):
        return BASE


def fetch(setup, folder, report, cancelled):
    target = folder / setup.name
    part = folder / (setup.name + '.part')
    for origin, label in ((CNB, 'CNB'), (GITHUB, 'GitHub')):
        if cancelled.is_set():
            return None
        try:
            report(f'正在连接 {label} …', 0)
            with request(setup.url(origin), 12) as response:
                if response.status != 200 or not response.geturl().startswith('https://'):
                    continue
                if int(response.headers.get('Content-Length', setup.size)) != setup.size:
                    continue
                digest = hashlib.sha256()
                size, previous = 0, -1
                with part.open('xb') as out:
                    while chunk := response.read(128 * 1024):
                        if cancelled.is_set():
                            return None
                        size += len(chunk)
                        if size > setup.size:
                            raise ValueError('安装包过大')
                        digest.update(chunk)
                        out.write(chunk)
                        pct = size * 100 // setup.size
                        if pct != previous:
                            report(f'{label}   ·   {setup.tag}   ·   {pct}%  （{size/1048576:.0f} / {setup.size/1048576:.0f} MB）', pct)
                            previous = pct
            if size == setup.size and digest.hexdigest() == setup.sha and not cancelled.is_set():
                part.replace(target)
                return target
        except (OSError, ValueError, HTTPException):
            pass
        finally:
            part.unlink(missing_ok=True)
    return None


def installed():
    import winreg
    local = os.environ.get('LOCALAPPDATA')
    if local and (Path(local) / 'Programs/APAP-NEXT/APAP-NEXT.exe').is_file():
        return True
    key = r'Software\Microsoft\Windows\CurrentVersion\Uninstall\APAP-NEXT_is1'
    for root in (winreg.HKEY_CURRENT_USER, winreg.HKEY_LOCAL_MACHINE):
        try:
            with winreg.OpenKey(root, key, 0, winreg.KEY_READ | winreg.KEY_WOW64_64KEY) as k:
                location = winreg.QueryValueEx(k, 'InstallLocation')[0]
                if location and (Path(location) / 'APAP-NEXT.exe').is_file():
                    return True
        except OSError:
            pass
    return False


def launch(setup, path):
    # Do not pass the classic PyInstaller DLL search path to Inno Setup.
    import ctypes
    import sys
    with path.open('rb') as data:
        if path.stat().st_size != setup.size or hashlib.file_digest(data, 'sha256').hexdigest() != setup.sha:
            raise ValueError('安装包校验失败')
        reset = ctypes.windll.kernel32.SetDllDirectoryW
        reset(None)
        try:
            subprocess.Popen([str(path)], cwd=path.parent)
        finally:
            if hasattr(sys, '_MEIPASS'):
                reset(sys._MEIPASS)


def dialog():
    import win32gui as ui
    import win32con as c
    ui.InitCommonControls()
    style = c.WS_POPUP | c.WS_CAPTION | c.WS_SYSMENU | c.DS_SETFONT | c.DS_CENTER
    child = c.WS_CHILD | c.WS_VISIBLE
    btn = child | c.WS_TABSTOP
    template = [
        ['APAP 经典版 v93  ·  迁移助手', (0, 0, 330, 151), style, None, (10, 'Microsoft YaHei UI')],
        [130, '要安装 APAP NEXT 吗？', 10, (14, 11, 302, 16), child],
        [130, 'NEXT 将单独安装，请使用默认目录或新目录。旧版仍可使用，线路、配置和记录留在原处，不会自动导入 NEXT。',
         11, (14, 31, 302, 32), child],
        [130, '下载最新正式版或预览版，校验通过后由你确认安装。', 12, (14, 67, 302, 25), child],
        ['msctls_progress32', '', 13, (14, 95, 302, 6), child],
        [128, '下载 NEXT', 1, (226, 114, 90, 24), btn | c.BS_DEFPUSHBUTTON],
        [128, '继续使用旧版', 3, (127, 114, 90, 24), btn],
        [128, '关闭', 2, (14, 114, 61, 24), btn],
    ]
    events = queue.SimpleQueue()
    cancel = threading.Event()
    changed = c.WM_APP + 93
    busy = False
    ready = None

    def download(hwnd):
        def report(text, percent=0, result=None):
            if not cancel.is_set():
                events.put((text, percent, result))
                ui.PostMessage(hwnd, changed, 0, 0)
        folder = None
        try:
            setup = latest()
            if cancel.is_set():
                return
            folder = Path(tempfile.mkdtemp(prefix='APAP-NEXT-'))
            path = fetch(setup, folder, report, cancel)
            if path and not cancel.is_set():
                report(f'{setup.tag}  ·  SHA-256 校验通过。点击「开始安装」打开安装向导。', 100, (setup, path))
                return
        except Exception:
            pass
        if folder:
            try:
                folder.rmdir()
            except OSError:
                pass
        report('下载或校验失败。请检查网络和磁盘空间，或稍后重试。', 0, False)

    def update(hwnd, *_):
        nonlocal busy, ready
        while not events.empty():
            text, percent, result = events.get()
            ui.SetDlgItemText(hwnd, 12, text)
            ui.SendMessage(ui.GetDlgItem(hwnd, 13), c.WM_USER + 2, percent, 0)
            if result is not None:
                busy, ready = False, result
                ui.EnableWindow(ui.GetDlgItem(hwnd, 1), True)
                ui.SetDlgItemText(hwnd, 1, '开始安装' if ready else '重新下载')
                ui.SetDlgItemText(hwnd, 2, '关闭')
        return 1

    def finish(hwnd, code):
        cancel.set()
        if ready and code != 1:
            try:
                ready[1].unlink(missing_ok=True)
                ready[1].parent.rmdir()
            except OSError:
                pass
        ui.EndDialog(hwnd, code)
        return 1

    def command(hwnd, msg, wp, lp):
        nonlocal busy, ready
        button = wp & 0xffff
        if button in (2, 3):
            return finish(hwnd, button)
        if button != 1 or busy:
            return 0
        if ready:
            try:
                launch(*ready)
            except (OSError, ValueError):
                ready = None
                ui.SetDlgItemText(hwnd, 12, '安装程序未能启动，请重试或继续使用经典版。')
                ui.SetDlgItemText(hwnd, 1, '重新下载')
                return 1
            return finish(hwnd, 1)
        busy = True
        ui.EnableWindow(ui.GetDlgItem(hwnd, 1), False)
        ui.SetDlgItemText(hwnd, 2, '取消并退出')
        ui.SetDlgItemText(hwnd, 12, '正在查询 NEXT 最新发布…')
        threading.Thread(target=download, args=(hwnd,), daemon=False).start()
        return 1

    return ui.DialogBoxIndirect(0, template, 0, {
        c.WM_COMMAND: command, changed: update, c.WM_CLOSE: lambda hwnd, *_: finish(hwnd, 2)
    })


def offer(feedback):
    if installed():
        return False
    feedback.close()
    return dialog() in (1, 2)
