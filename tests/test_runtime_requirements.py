"""仅使用假注册表、临时目录和模拟 Win32；不显示窗口、不联网、不安装软件。"""
import ctypes
import io
import json
import os
from pathlib import Path
import subprocess
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, call, patch
import webbrowser

from skibo import runtime_requirements as runtime


DOTNET_KEY = r'SOFTWARE\dotnet\Setup\InstalledVersions\x64'
FRAMEWORK_KEY = r'SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full'
DOTNET_DOWNLOAD = 'https://aka.ms/dotnet/8.0/windowsdesktop-runtime-win-x64.exe'
WEBVIEW_DOWNLOAD = 'https://go.microsoft.com/fwlink/p/?LinkId=2124703'
FRAMEWORK_DOWNLOAD = 'https://dotnet.microsoft.com/en-us/download/dotnet-framework/net48'


class FakeRegistry:
    HKEY_LOCAL_MACHINE = 'machine'
    HKEY_CURRENT_USER = 'user'
    KEY_READ = 0x20019
    KEY_WOW64_64KEY = 0x100
    KEY_WOW64_32KEY = 0x200

    def __init__(self):
        self.rows = {}
        self.reads = []

    def put(self, path, name, value, *, view=KEY_WOW64_64KEY, hive=HKEY_LOCAL_MACHINE):
        self.rows.setdefault((hive, path, view), {})[name] = value

    def OpenKey(self, hive, path, reserved=0, access=KEY_READ):
        self.reads.append((hive, path, access))
        row = self.rows.get((hive, path, access & (self.KEY_WOW64_64KEY | self.KEY_WOW64_32KEY)))
        if row is None:
            raise FileNotFoundError(path)
        key = Mock()
        key.__enter__ = Mock(return_value=row)
        key.__exit__ = Mock(return_value=False)
        return key

    def QueryValueEx(self, key, name):
        if name not in key:
            raise FileNotFoundError(name)
        return key[name], 1


def pe_file(path, machine=0x8664):
    path.parent.mkdir(parents=True, exist_ok=True)
    data = bytearray(128)
    data[:2] = b'MZ'
    data[60:64] = (128).to_bytes(4, 'little')
    path.write_bytes(data + b'PE\x00\x00' + machine.to_bytes(2, 'little') + bytes(32))


def installed_runtime(root, *, desktop='8.0.12', core=None, host=None):
    """最小文件样本只有 PE 头和占位内容，绝不执行。"""
    core = desktop if core is None else core
    host = core if host is None else host
    desktop_dir = root / 'shared' / 'Microsoft.WindowsDesktop.App' / desktop
    core_dir = root / 'shared' / 'Microsoft.NETCore.App' / core
    for directory, names in (
        (desktop_dir, ('System.Windows.Forms.dll', 'PresentationFramework.dll',
                       'Microsoft.WindowsDesktop.App.deps.json', 'Microsoft.WindowsDesktop.App.runtimeconfig.json')),
        (core_dir, ('System.Private.CoreLib.dll', 'Microsoft.NETCore.App.deps.json',
                    'Microsoft.NETCore.App.runtimeconfig.json')),
    ):
        directory.mkdir(parents=True, exist_ok=True)
        for name in names:
            (directory / name).write_bytes(b'fixture, never loaded')
    for file in (root / 'dotnet.exe', root / 'host' / 'fxr' / host / 'hostfxr.dll',
                 core_dir / 'coreclr.dll', core_dir / 'hostpolicy.dll'):
        pe_file(file)
    return root


class RuntimeTestCase(unittest.TestCase):
    def setUp(self):
        directory = self.enterContext(tempfile.TemporaryDirectory(prefix='apap-runtime-test-'))
        self.root = Path(directory)
        self.registry = FakeRegistry()
        self.enterContext(patch.object(ctypes, 'WinDLL', side_effect=AssertionError('禁止实际窗口'), create=True))
        self.enterContext(patch.object(webbrowser, 'open', side_effect=AssertionError('禁止实际浏览器')))
        self.enterContext(patch.object(subprocess, 'Popen', side_effect=AssertionError('禁止启动程序')))
        self.enterContext(patch.object(subprocess, 'run', side_effect=AssertionError('禁止运行安装器')))
        self.enterContext(patch.object(os, 'system', side_effect=AssertionError('禁止 shell')))

    def detect(self, **kwargs):
        return runtime.runtime_requirements(registry=self.registry, environ=kwargs.pop('environ', {}),
                                            platform='win32', webview_version=kwargs.pop('webview_version', lambda: None),
                                            **kwargs)

    def dotnet(self, **kwargs):
        return self.detect(**kwargs)[0]

    def register(self, root, *, view=FakeRegistry.KEY_WOW64_64KEY):
        self.registry.put(DOTNET_KEY, 'InstallLocation', str(root), view=view)

    def states(self, **available):
        return [dict(row, available=available.get(row['id'], False)) for row in self.detect()]


class DetectionTests(RuntimeTestCase):
    def test_empty_machine_is_missing_with_correct_contract_and_defaults(self):
        rows = self.detect()
        self.assertEqual([row['id'] for row in rows], ['dotnet_desktop8', 'webview2', 'net_framework'])
        keys = {'id', 'name', 'available', 'version', 'description', 'download_url', 'docs_url', 'required', 'windows_default'}
        for row in rows:
            self.assertTrue(keys <= row.keys())
            self.assertIs(row['available'], False)
            self.assertIsNone(row['version'])
        self.assertEqual([row['required'] for row in rows], [False, True, False])
        self.assertIn('未安装仍可使用常规前台功能', rows[0]['description'])
        self.assertIn('4.7.2', rows[2]['description'])
        self.assertIn('4.x', rows[2]['windows_default'])
        self.assertIs(rows[2]['supported'], False)

    def test_custom_registered_root_in_either_registry_view(self):
        root = installed_runtime(self.root / 'custom-installed-root')
        for view in (FakeRegistry.KEY_WOW64_64KEY, FakeRegistry.KEY_WOW64_32KEY):
            with self.subTest(view=view):
                self.registry = FakeRegistry()
                self.register(root, view=view)
                row = self.dotnet()
                self.assertIs(row['available'], True)
                self.assertEqual(row['version'], '8.0.12')
                self.assertIn((FakeRegistry.HKEY_LOCAL_MACHINE, DOTNET_KEY, FakeRegistry.KEY_READ | view), self.registry.reads)

    def test_only_explicit_64bit_program_files_fallbacks_are_used(self):
        program_files = self.root / 'Program Files'
        installed_runtime(program_files / 'dotnet')
        cases = [
            ({'ProgramFiles': str(program_files), 'PROCESSOR_ARCHITECTURE': 'AMD64'}, True),
            ({'ProgramW6432': str(program_files), 'ProgramFiles': str(self.root / 'x86'),
              'PROCESSOR_ARCHITECTURE': 'x86', 'PROCESSOR_ARCHITEW6432': 'AMD64'}, True),
            ({'ProgramFiles': str(program_files), 'PROCESSOR_ARCHITECTURE': 'x86'}, False),
            ({'ProgramFiles': str(program_files)}, False),
            ({'ProgramFiles(x86)': str(program_files), 'DOTNET_ROOT': str(program_files / 'dotnet')}, False),
        ]
        for environ, expected in cases:
            with self.subTest(environ=environ):
                self.assertIs(self.dotnet(environ=environ)['available'], expected)

    def test_x86_registry_installation_is_not_an_x64_root(self):
        root = installed_runtime(self.root / 'x86-only')
        self.registry.put(DOTNET_KEY.replace('x64', 'x86'), 'InstallLocation', str(root))
        self.assertFalse(self.dotnet()['available'])
        self.assertTrue(all('InstalledVersions\\x86' not in path for _, path, _ in self.registry.reads))

    def test_native_components_must_have_x64_pe_headers(self):
        root = installed_runtime(self.root / 'runtime')
        self.register(root)
        paths = [root / 'dotnet.exe', root / 'host/fxr/8.0.12/hostfxr.dll',
                 root / 'shared/Microsoft.NETCore.App/8.0.12/coreclr.dll',
                 root / 'shared/Microsoft.NETCore.App/8.0.12/hostpolicy.dll']
        for path in paths:
            for machine in (0x14c, 0xaa64):
                with self.subTest(file=path.name, machine=machine):
                    pe_file(path, machine)
                    self.assertFalse(self.dotnet()['available'])
                    pe_file(path)
        self.assertTrue(self.dotnet()['available'])

    def test_missing_empty_or_directory_instead_of_necessary_file_is_rejected(self):
        root = installed_runtime(self.root / 'runtime')
        self.register(root)
        files = [path for path in root.rglob('*') if path.is_file()]
        for file in files:
            original = file.read_bytes()
            with self.subTest(file=str(file.relative_to(root))):
                file.unlink()
                self.assertFalse(self.dotnet()['available'])
                file.mkdir()
                self.assertFalse(self.dotnet()['available'])
                file.rmdir()
                file.write_bytes(b'')
                self.assertFalse(self.dotnet()['available'])
                file.write_bytes(original)
        self.assertTrue(self.dotnet()['available'])

    def test_only_stable_8_desktop_and_compatible_core_count(self):
        cases = [
            ('8.0.0', '8.0.0', '8.0.0', True),
            ('8.0.12', '8.0.13', '9.0.1', True),
            ('8.0.12', '8.0.11', '8.0.12', False),
            ('8.0.12', '9.0.0', '9.0.0', False),
            ('8.0.12-preview.1', '8.0.12', '8.0.12', False),
            ('8.0.12', '8.0.12-rc.1', '8.0.12', False),
            ('8.0.12', '8.0.12', '8.0.12-preview.1', False),
            ('9.0.0', '9.0.0', '9.0.0', False),
            ('7.0.20', '7.0.20', '7.0.20', False),
            ('8.1.0', '8.1.0', '8.1.0', False),
        ]
        for index, (desktop, core, host, expected) in enumerate(cases):
            with self.subTest(desktop=desktop, core=core, host=host):
                root = installed_runtime(self.root / str(index), desktop=desktop, core=core, host=host)
                self.register(root)
                row = self.dotnet()
                self.assertIs(row['available'], expected)
                self.assertEqual(row['version'], desktop if expected else None)

    def test_highest_usable_patch_across_roots_is_selected_numerically(self):
        self.register(installed_runtime(self.root / 'custom', desktop='8.0.9'))
        fallback = self.root / 'program-files'
        installed_runtime(fallback / 'dotnet', desktop='8.0.10')
        installed_runtime(fallback / 'dotnet', desktop='8.0.11')
        (fallback / 'dotnet/shared/Microsoft.WindowsDesktop.App/8.0.11/System.Windows.Forms.dll').unlink()
        installed_runtime(fallback / 'dotnet', desktop='9.0.0')
        self.assertEqual(self.dotnet(environ={'ProgramW6432': str(fallback)})['version'], '8.0.10')

    def test_sdk_counts_only_when_it_contains_required_runtimes(self):
        root = self.root / 'sdk-install'
        (root / 'sdk/8.0.100').mkdir(parents=True)
        self.register(root)
        self.assertFalse(self.dotnet()['available'])
        installed_runtime(root)
        self.assertTrue(self.dotnet()['available'])

    def test_relative_unc_and_invalid_roots_are_not_read(self):
        for value in ('relative/path', r'\\server\share\dotnet', '//server/share/dotnet', '\x00invalid', 123):
            with self.subTest(value=value):
                self.registry.put(DOTNET_KEY, 'InstallLocation', value)
                with patch.object(Path, 'open', side_effect=AssertionError('不应读文件')), \
                        patch.object(Path, 'iterdir', side_effect=AssertionError('不应扫描目录')):
                    self.assertFalse(self.dotnet()['available'])

    def test_unreadable_installation_is_reported_missing(self):
        self.register(installed_runtime(self.root / 'runtime'))
        for method in ('open', 'iterdir', 'stat'):
            with self.subTest(method=method), patch.object(Path, method, side_effect=PermissionError('private path')):
                rows = self.detect()
                self.assertFalse(rows[0]['available'])
                self.assertNotIn('private path', json.dumps(rows))

    def test_framework_release_threshold_and_optional_status(self):
        for release, version, supported in ((0, None, False), (378389, '4.5', False),
                (461308, '4.7.1', False), (461808, '4.7.2', True), (461814, '4.7.2', True),
                (528040, '4.8', True), (528372, '4.8', True), (533320, '4.8.1', True),
                (533325, '4.8.1', True), ('533320', None, False), (True, None, False)):
            with self.subTest(release=release):
                self.registry.put(FRAMEWORK_KEY, 'Release', release)
                row = self.detect()[2]
                self.assertEqual(row['version'], version)
                self.assertIs(row['available'], supported)
                self.assertIs(row['supported'], supported)
                self.assertIs(row['required'], False)
                self.assertFalse(self.dotnet()['available'])
        self.registry.put(FRAMEWORK_KEY, 'Release', 533320, view=FakeRegistry.KEY_WOW64_32KEY)
        self.assertEqual(self.detect()[2]['version'], '4.8.1')

    def test_webview_reuses_existing_evergreen_detector(self):
        path = rf'SOFTWARE\Microsoft\EdgeUpdate\Clients\{runtime.desktop.WEBVIEW2_GUID}'
        for value, expected in (('145.0.3650.1', True), ('0.0.0.0', False), ('private/path', False)):
            with self.subTest(value=value), patch.object(runtime.sys, 'platform', 'win32'):
                self.registry.put(path, 'pv', value, view=0, hive=FakeRegistry.HKEY_CURRENT_USER)
                rows = runtime.runtime_requirements(registry=self.registry, environ={})
                self.assertIs(rows[1]['available'], expected)
                self.assertEqual(rows[1]['version'], value if expected else None)
        self.registry = FakeRegistry()
        self.registry.put(r'SOFTWARE\Microsoft\EdgeUpdate\Clients\{ordinary-edge}', 'pv', '145.0.0.1', view=0)
        with patch.object(runtime.sys, 'platform', 'win32'):
            self.assertFalse(runtime.runtime_requirements(registry=self.registry, environ={})[1]['available'])

    def test_non_windows_does_not_probe_registry_files_or_webview(self):
        probe = Mock(side_effect=AssertionError('非 Windows 不检测'))
        with patch.object(self.registry, 'OpenKey', probe), patch.object(Path, 'open', probe):
            rows = runtime.runtime_requirements(registry=self.registry, environ={}, platform='linux', webview_version=probe)
        self.assertTrue(all(not row['available'] for row in rows))
        probe.assert_not_called()

    def test_detection_is_readonly_path_free_and_does_not_cache_status(self):
        root = installed_runtime(self.root / 'private-installation-path')
        self.register(root)
        before = {str(path): path.read_bytes() for path in root.rglob('*') if path.is_file()}
        original_open = io.open
        def readonly(file, mode='r', *args, **kwargs):
            self.assertFalse(any(flag in mode for flag in ('w', 'a', 'x', '+')))
            return original_open(file, mode, *args, **kwargs)
        with patch.object(io, 'open', side_effect=readonly), \
                patch.object(Path, 'mkdir', side_effect=AssertionError('检测不写盘')), \
                patch('socket.create_connection', side_effect=AssertionError('检测不联网')):
            first = self.detect()
        self.assertNotIn(str(self.root), json.dumps(first))
        self.assertNotIn('private-installation-path', json.dumps(first))
        self.assertEqual(before, {str(path): path.read_bytes() for path in root.rglob('*') if path.is_file()})
        first[0]['download_url'] = 'https://example.invalid/'
        (root / 'dotnet.exe').unlink()
        second = self.detect()
        self.assertFalse(second[0]['available'])
        self.assertEqual(second[0]['download_url'], DOTNET_DOWNLOAD)


class PromptTests(RuntimeTestCase):
    def test_show_dialog_false_returns_state_without_ui_or_download(self):
        detector = Mock(return_value=self.states())
        prompt, opener = Mock(), Mock()
        self.assertFalse(runtime.ensure_runtime_requirements(['dotnet_desktop8', 'webview2'], show_dialog=False,
                                                            detector=detector, dialog=prompt, open_url=opener))
        detector.assert_called_once_with()
        prompt.assert_not_called()
        opener.assert_not_called()

    def test_available_selected_requirements_do_not_require_optional_framework(self):
        detector = Mock(return_value=self.states(dotnet_desktop8=True, webview2=True))
        prompt = Mock()
        self.assertTrue(runtime.ensure_runtime_requirements(['dotnet_desktop8', 'webview2'], detector=detector, dialog=prompt))
        prompt.assert_not_called()
        self.assertTrue(runtime.ensure_runtime_requirements('webview2', detector=detector, show_dialog=False))
        self.assertFalse(runtime.ensure_runtime_requirements(['net_framework'], detector=detector, show_dialog=False))

    def test_explicit_required_ids_prompt_for_optional_dotnet(self):
        rows = self.states(webview2=True)
        self.assertFalse(rows[0]['required'])
        prompt = Mock(return_value='exit')
        self.assertFalse(runtime.ensure_runtime_requirements(['dotnet_desktop8'], detector=lambda: rows, dialog=prompt))
        prompt.assert_called_once()
        self.assertEqual([row['id'] for row in prompt.call_args.args[0]], ['dotnet_desktop8'])
        self.assertTrue(runtime.ensure_runtime_requirements(['webview2'], detector=lambda: rows, dialog=prompt))
        self.assertEqual(prompt.call_count, 1)

    def test_empty_request_needs_no_detection_and_unknown_id_fails_closed(self):
        detector = Mock()
        self.assertTrue(runtime.ensure_runtime_requirements([], detector=detector))
        with self.assertRaises(ValueError):
            runtime.ensure_runtime_requirements(['dotnet9'], detector=detector)
        detector.assert_not_called()
        self.assertFalse(runtime.ensure_runtime_requirements(['webview2'], show_dialog=False, detector=lambda: []))

    def test_each_recheck_refreshes_missing_items_and_download_does_not_assume_installation(self):
        detector = Mock(side_effect=[self.states(), self.states(dotnet_desktop8=True),
                                     self.states(dotnet_desktop8=True, webview2=True)])
        prompt = Mock(side_effect=['download:dotnet_desktop8', 'recheck', 'download:webview2', 'recheck'])
        opener = Mock(return_value=True)
        self.assertTrue(runtime.ensure_runtime_requirements(['dotnet_desktop8', 'webview2'],
                                                           detector=detector, dialog=prompt, open_url=opener))
        self.assertEqual(detector.call_count, 3)
        self.assertEqual([[row['id'] for row in args.args[0]] for args in prompt.call_args_list],
                         [['dotnet_desktop8', 'webview2'], ['dotnet_desktop8', 'webview2'], ['webview2'], ['webview2']])
        self.assertEqual(opener.call_args_list, [call(DOTNET_DOWNLOAD), call(WEBVIEW_DOWNLOAD)])

    def test_cancel_close_or_invalid_download_action_exits_without_opening_url(self):
        for action in ('exit', None, 'https://example.invalid/', 'download:net_framework', 'download:unknown'):
            with self.subTest(action=action):
                opener = Mock()
                self.assertFalse(runtime.ensure_runtime_requirements(['webview2'], detector=lambda: self.states(),
                                                                     dialog=lambda _: action, open_url=opener))
                opener.assert_not_called()

    def test_only_fixed_microsoft_urls_are_opened_by_default_opener(self):
        for identifier, url in (('dotnet_desktop8', DOTNET_DOWNLOAD), ('webview2', WEBVIEW_DOWNLOAD),
                                ('net_framework', FRAMEWORK_DOWNLOAD)):
            with self.subTest(identifier=identifier):
                rows = self.states()
                for row in rows:
                    row['download_url'] = 'file:///malicious-installer.exe'
                with patch.object(webbrowser, 'open', return_value=True) as browser:
                    self.assertFalse(runtime.ensure_runtime_requirements([identifier], detector=lambda: rows,
                        dialog=Mock(side_effect=['download:' + identifier, 'exit'])))
                browser.assert_called_once_with(url, new=2)

    def test_failed_browser_open_exits_and_does_not_run_an_installer(self):
        for opener in (Mock(return_value=False), Mock(side_effect=OSError('no browser'))):
            with self.subTest(opener=opener):
                self.assertFalse(runtime.ensure_runtime_requirements(['webview2'], detector=lambda: self.states(),
                    dialog=lambda _: 'download:webview2', open_url=opener))
                opener.assert_called_once_with(WEBVIEW_DOWNLOAD)

    def test_task_dialog_has_per_item_download_recheck_and_exit_buttons(self):
        missing = self.states()
        for selection, expected in ((1000, 'download:dotnet_desktop8'), (1001, 'download:webview2'),
                                    (1002, 'download:net_framework'), (100, 'recheck'), (2, 'exit'), (0, 'exit')):
            def choose(config_ref, result_ref, radio, checked):
                config = config_ref._obj
                self.assertEqual(config.cbSize, 160 if ctypes.sizeof(ctypes.c_void_p) == 8 else 96)
                self.assertEqual(ctypes.sizeof(config.pButtons[0]), 12 if ctypes.sizeof(ctypes.c_void_p) == 8 else 8)
                self.assertEqual(config.cButtons, 5)
                self.assertEqual(config.nDefaultButton, 100)
                labels = [config.pButtons[index].text for index in range(config.cButtons)]
                self.assertEqual(labels, ['下载 ' + row['name'] for row in missing] + ['重新检测', '退出'])
                self.assertIn('请自行安装', config.pszContent)
                result_ref._obj.value = selection
                return 0
            with self.subTest(selection=selection), \
                    patch.object(ctypes, 'WinDLL', return_value=SimpleNamespace(TaskDialogIndirect=Mock(side_effect=choose))):
                self.assertEqual(runtime._task_dialog(missing), expected)

    def test_task_dialog_failure_falls_back_to_message_box_recheck(self):
        task = Mock(return_value=-2147467259)
        box = Mock(side_effect=[7, 7, 4])
        libraries = {'comctl32.dll': SimpleNamespace(TaskDialogIndirect=task),
                     'user32.dll': SimpleNamespace(MessageBoxW=box)}
        with patch.object(runtime.sys, 'platform', 'win32'), \
                patch.object(ctypes, 'WinDLL', side_effect=libraries.__getitem__):
            self.assertEqual(runtime._native_dialog(self.states()[:2]), 'recheck')
        self.assertEqual(box.call_count, 3)
        self.assertIn(DOTNET_DOWNLOAD, box.call_args_list[0].args[1])
        self.assertIn(WEBVIEW_DOWNLOAD, box.call_args_list[1].args[1])
        self.assertEqual(box.call_args_list[-1].args[3], 0x35)

    def test_message_box_each_download_and_cancel_paths(self):
        for selections, expected in (([6], 'download:dotnet_desktop8'), ([7, 6], 'download:webview2'),
                                     ([7, 7, 4], 'recheck'), ([2], 'exit'), ([7, 7, 2], 'exit'), ([0], 'exit')):
            box = Mock(side_effect=selections)
            with self.subTest(selections=selections), \
                    patch.object(ctypes, 'WinDLL', return_value=SimpleNamespace(MessageBoxW=box)):
                self.assertEqual(runtime._message_box_dialog(self.states()[:2]), expected)

    def test_unavailable_native_apis_exit_without_throwing_or_loading_clr(self):
        with patch.object(runtime.sys, 'platform', 'win32'), patch.object(ctypes, 'WinDLL', side_effect=OSError('missing API')):
            self.assertEqual(runtime._native_dialog(self.states()), 'exit')
        with patch.object(runtime.sys, 'platform', 'linux'):
            self.assertEqual(runtime._native_dialog(self.states()), 'exit')


if __name__ == '__main__':
    unittest.main()
