"""识别模型切换接口合同；不加载模型、不连接游戏。"""
from pathlib import Path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

from fastapi.testclient import TestClient

from skibo.server.app import create_app
from skibo.ui_preferences import UiPreferences
from src.image import special_icon_model


def make_app(root):
    runtime = SimpleNamespace(simulate=True, snapshot=Mock(return_value={}))
    app = create_app(runtime, root, token='test', readonly=True)
    app.state.api.warmup_async = lambda: None
    return app


class SpecialIconModelApiTests(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.assets = self.root / 'assets' / 'map'
        self.assets.mkdir(parents=True)
        (self.assets / 'special_kibo_cnn.npz').write_bytes(b'')
        # 接口测试只看数据根：显式停用程序资源根的仓库内模型。
        self.enterContext(patch('skibo.server.api._program_root', return_value=None))

    def read(self, **kwargs):
        with TestClient(make_app(self.root), base_url='http://127.0.0.1') as client:
            return client.get('/api/special-icon-model', **kwargs)

    def test_options_structure_and_default_selection(self):
        reply = self.read()
        self.assertEqual(reply.status_code, 200)
        self.assertEqual(reply.headers['cache-control'], 'no-store')
        body = reply.json()
        self.assertEqual(body['selected'], 'existing')
        self.assertEqual(body['effective'], 'existing')
        self.assertEqual(body['reason'], '')
        self.assertEqual([option['id'] for option in body['options']], ['existing', 'experimental'])
        existing, experimental = body['options']
        self.assertEqual(existing, {'id': 'existing', 'label': '现有模型', 'experimental': False,
                                    'ready': True, 'detail': '12,028 参数 · 46KB', 'reason': ''})
        self.assertEqual(experimental, {'id': 'experimental', 'label': '新训练模型', 'experimental': True,
                                        'ready': False, 'detail': '21,443,847 参数 · 82MB · 多尺度',
                                        'reason': '模型文件或推理管线未就绪'})

    def test_selected_experimental_falls_back_to_existing(self):
        UiPreferences(self.root).patch({'special_icon_model': 'experimental'})
        body = self.read().json()
        self.assertEqual(body['selected'], 'experimental')
        self.assertEqual(body['effective'], 'existing')
        self.assertIn('回退现有模型', body['reason'])

    def test_experimental_files_with_adapter_are_ready_and_effective(self):
        (self.assets / 'special_kibo_cnn_v2.xml').write_bytes(b'xml')
        (self.assets / 'special_kibo_cnn_v2.bin').write_bytes(b'bin')
        UiPreferences(self.root).patch({'special_icon_model': 'experimental'})
        body = self.read().json()
        experimental = body['options'][1]
        self.assertTrue(experimental['ready'])
        self.assertEqual(experimental['reason'], '')
        self.assertEqual(body['selected'], 'experimental')
        self.assertEqual(body['effective'], 'experimental')
        self.assertEqual(body['reason'], '')

    def test_experimental_files_without_adapter_are_not_ready(self):
        (self.assets / 'special_kibo_cnn_v2.xml').write_bytes(b'')
        (self.assets / 'special_kibo_cnn_v2.bin').write_bytes(b'')
        with patch.object(special_icon_model, 'ADAPTER_READY', False):
            body = self.read().json()
        experimental = body['options'][1]
        self.assertFalse(experimental['ready'])
        self.assertEqual(experimental['reason'], '模型文件或推理管线未就绪')
        self.assertEqual(body['effective'], 'existing')

    def test_missing_experimental_files_are_not_ready(self):
        UiPreferences(self.root).patch({'special_icon_model': 'experimental'})
        body = self.read().json()
        experimental = body['options'][1]
        self.assertFalse(experimental['ready'])
        self.assertEqual(body['effective'], 'existing')
        self.assertIn('回退现有模型', body['reason'])
        direct = special_icon_model.model_status(self.root, 'experimental', program_root=None)
        self.assertFalse(direct['options'][1]['ready'])
        self.assertEqual(direct['effective'], 'existing')

    def test_program_root_files_make_experimental_ready(self):
        program = self.root / 'program'
        program_assets = program / 'assets' / 'map'
        program_assets.mkdir(parents=True)
        (program_assets / 'special_kibo_cnn_v2.xml').write_bytes(b'xml')
        (program_assets / 'special_kibo_cnn_v2.bin').write_bytes(b'bin')
        status = special_icon_model.model_status(self.root, 'experimental',
                                                  program_root=program)
        experimental = status['options'][1]
        self.assertTrue(experimental['ready'])
        self.assertEqual(experimental['reason'], '')
        self.assertEqual(status['effective'], 'experimental')
        self.assertEqual(status['reason'], '')

    def test_corrupt_preferences_fall_back_to_existing(self):
        path = self.root / 'config' / 'ui_preferences.json'
        path.parent.mkdir()
        path.write_bytes(b'{bad')
        body = self.read().json()
        self.assertEqual(body['selected'], 'existing')
        self.assertEqual(body['effective'], 'existing')


if __name__ == '__main__':
    unittest.main()