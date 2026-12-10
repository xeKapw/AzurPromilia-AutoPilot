"""运行环境缺失时止于启动边界，测试不创建引擎、窗口或真实子进程。"""
from __future__ import annotations

import os
from pathlib import Path
import sys
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import MagicMock, patch

import app_desktop as entry
from skibo.child_session import NativeHost, SessionError
from skibo import runtime_requirements as requirements


class ReachedEngine(Exception):
    pass


class RuntimeStartupTests(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.resources = self.root / 'program'
        (self.resources / 'native').mkdir(parents=True)
        (self.resources / 'native/apap_desktop_host.exe').write_bytes(b'fixture')
        self.dist = self.resources / 'frontend/dist'
        self.dist.mkdir(parents=True)
        (self.dist / 'index.html').write_text('fixture', encoding='utf-8')
        self.startup = SimpleNamespace(trace=MagicMock(), feedback=MagicMock(), runtime=None,
                                       server=None, worker=None, dispatcher=None)
        self.rows = [dict(id=name, available=True) for name in
                     ('webview2', 'dotnet_desktop8', 'net_framework')]
        self.before = Path.cwd()
        self.addCleanup(os.chdir, self.before)
        self.enterContext(patch.object(entry, 'ROOT', self.resources))
        self.enterContext(patch.object(entry, 'DIST', self.dist))
        self.enterContext(patch.object(entry.sys, 'frozen', False, create=True))
        self.enterContext(patch.dict(os.environ, {'APAP_NATIVE_DESKTOP': '1'}))
        self.make = self.enterContext(patch.object(entry, '_make_runtime', side_effect=ReachedEngine))
        self.server = self.enterContext(patch.object(entry, '_start_server', side_effect=AssertionError('No server')))
        self.enterContext(patch.object(entry, '_free_port', return_value=18765))
        self.dialog = self.enterContext(patch.object(requirements, 'ensure_runtime_requirements', return_value=True))
        self.detect = self.enterContext(patch.object(requirements, 'runtime_requirements', side_effect=lambda: self.rows))
        self.clr = self.enterContext(patch('skibo.desktop_clr.prepare_desktop_clr', return_value={'backend': 'fixture'}))
        self.enterContext(patch('skibo.desktop_network.configure_loopback_proxy_bypass'))
        self.enterContext(patch('subprocess.Popen', side_effect=AssertionError('No executable')))
        self.enterContext(patch('subprocess.run', side_effect=AssertionError('No command')))
        self.enterContext(patch('webbrowser.open', side_effect=AssertionError('No browser')))

    def args(self, *extra):
        with patch.object(sys, 'argv', ['app_desktop.py', '--simulate', '--data-root', str(self.root), *extra]):
            return entry._parse_args()

    def test_missing_webview_stops_before_engine_and_server(self):
        self.rows[0]['available'] = False
        self.dialog.return_value = False
        self.assertEqual(entry.main.__wrapped__(self.args(), self.startup), 1)
        self.dialog.assert_called_once_with(['webview2', 'dotnet_desktop8'])
        self.make.assert_not_called()
        self.server.assert_not_called()
        self.clr.assert_not_called()

    def test_installed_dotnet_selects_native_path_without_netfx(self):
        self.rows[2]['available'] = False
        with self.assertRaises(ReachedEngine):
            entry.main.__wrapped__(self.args(), self.startup)
        self.dialog.assert_called_once_with(['webview2', 'dotnet_desktop8'])
        self.clr.assert_not_called()

    def test_missing_dotnet_keeps_normal_frontend_via_framework(self):
        self.rows[1]['available'] = False
        with self.assertRaises(ReachedEngine):
            entry.main.__wrapped__(self.args(), self.startup)
        self.dialog.assert_called_once_with(['webview2', 'net_framework'])
        self.clr.assert_called_once_with()

    def test_missing_dotnet_capture_uses_python_without_starting_host(self):
        from src.core import native_capture
        self.rows[1]['available'] = False
        (self.resources / 'native/apap_capture_host.exe').write_bytes(b'fixture')
        geometry = object()
        with patch.object(native_capture, '__file__', str(self.resources / 'src/core/native_capture.py')), \
                patch.dict(os.environ, {'APAP_NATIVE_CAPTURE': '1'}), \
                patch.object(native_capture, 'NativeWgcCapture') as native, \
                patch.object(native_capture, 'WgcCapture', return_value='python-capture') as fallback:
            self.assertEqual(native_capture.create_best_wgc_capture(geometry), 'python-capture')
        native.assert_not_called()
        fallback.assert_called_once_with(geometry)

    def test_explicit_child_mode_prompts_for_optional_dotnet_before_engine(self):
        self.rows[1]['available'] = False
        self.dialog.side_effect = [True, False]
        args = self.args('--child-session')
        args.real = True
        with patch.object(entry, 'is_admin', return_value=True), \
                patch('skibo.child_session.ChildSessionManager', return_value=SimpleNamespace(mode='child')):
            self.assertEqual(entry.main.__wrapped__(args, self.startup), 1)
        self.assertEqual([call.args[0] for call in self.dialog.call_args_list],
                         [['webview2', 'net_framework'], ['dotnet_desktop8']])
        self.make.assert_not_called()
        self.server.assert_not_called()

    def test_legacy_window_selects_framework_requirement(self):
        (self.resources / 'native/apap_desktop_host.exe').unlink()
        with self.assertRaises(ReachedEngine):
            entry.main.__wrapped__(self.args(), self.startup)
        self.dialog.assert_called_once_with(['webview2', 'net_framework'])
        self.clr.assert_called_once_with()

    def test_browser_and_headless_do_not_prompt_for_window_dependencies(self):
        for option in ('--browser', '--serve-only'):
            with self.subTest(option=option), self.assertRaises(ReachedEngine):
                entry.main.__wrapped__(self.args(option), self.startup)
        self.dialog.assert_not_called()
        self.detect.assert_not_called()
        self.clr.assert_not_called()

    def test_missing_runtime_does_not_unload_local_mode_on_child_switch(self):
        import asyncio
        from skibo.child_session_gateway import ApapHostDispatcher
        self.rows[1]['available'] = False
        manager = SimpleNamespace(mode='local', config=MagicMock())
        dispatcher = SimpleNamespace(manager=manager, _unload_local=MagicMock())
        with patch('skibo.child_session.sys.platform', 'win32'), self.assertRaisesRegex(SessionError, '设置 → 运行资源'):
            asyncio.run(ApapHostDispatcher._switch(dispatcher, 'child'))
        dispatcher._unload_local.assert_not_called()
        manager.config.save.assert_not_called()
        self.assertEqual(manager.mode, 'local')

    def test_child_host_reports_missing_runtime_without_spawning(self):
        self.rows[1]['available'] = False
        host = NativeHost(self.resources / 'native/apap_desktop_host.exe', lambda event: None)
        with patch('skibo.child_session.sys.platform', 'win32'), self.assertRaisesRegex(SessionError, '设置 → 运行资源'):
            host.request('check_env')
        self.assertIsNone(host.process)


if __name__ == '__main__':
    unittest.main()
