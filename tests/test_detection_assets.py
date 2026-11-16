"""检测素材私有目录合同；合成PNG/假任务，不启动输入/捕获。"""
from pathlib import Path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import ast
import json
import threading
import unittest
from unittest.mock import Mock,patch

import numpy as np
from PIL import Image,ImageDraw
from src.image.detection_assets import inspect_detection_assets,require_detection_assets,CORE_ICON,ARROW_MASK
from src.image.actual_special_kibo import ActualSpecialKiboDetector
from src.image.bigmap_marker import _bank,_compact_bank,_mask_key
from skibo.engine import EngineRuntime
from skibo.server.api import Api
from skibo.live_setup import task_setup_smoke


def seed_assets(root,color=(13,74,193)):
    directory=Path(root)/'assets/map';directory.mkdir(parents=True,exist_ok=True)
    Image.new('RGB',(8,8),color).save(directory/CORE_ICON)
    mask=Image.new('L',(19,21),0);ImageDraw.Draw(mask).polygon([(9,18),(2,3),(9,7),(16,3)],fill=255)
    mask.save(directory/ARROW_MASK)
    return directory


class DetectionAssetContracts(unittest.TestCase):
    def setUp(self):
        directory=TemporaryDirectory();self.addCleanup(directory.cleanup)
        self.root=Path(directory.name);self.a=self.root/'用户甲';self.b=self.root/'用户乙'
        self.da=seed_assets(self.a);self.db=seed_assets(self.b,(21,144,22))

    def test_core8_uses_explicit_unicode_data_root_not_module_defaults(self):
        with patch('src.image.actual_special_kibo.ASSET_DIR',self.root/'空_internal'):
            a=ActualSpecialKiboDetector(self.da/CORE_ICON)
            b=ActualSpecialKiboDetector(self.db/CORE_ICON)
        np.testing.assert_array_equal(a.template[0,0],[193,74,13])
        np.testing.assert_array_equal(b.template[0,0],[22,144,21])
        self.assertTrue(all(row['ok'] for row in inspect_detection_assets(self.a)))

    def test_missing_or_wrong_shape_core8_is_not_silently_disabled(self):
        (self.da/CORE_ICON).unlink()
        with self.assertRaisesRegex(ValueError,'特殊图标模板'):require_detection_assets(self.a)
        Image.new('RGB',(9,8)).save(self.da/CORE_ICON)
        self.assertFalse(inspect_detection_assets(self.a)[0]['ok'])
        with self.assertRaises(ValueError):ActualSpecialKiboDetector(self.da/CORE_ICON)

    def test_empty_arrow_mask_is_rejected_before_runtime(self):
        Image.new('L',(19,21),0).save(self.da/ARROW_MASK)
        self.assertFalse(inspect_detection_assets(self.a)[1]['ok'])
        with self.assertRaisesRegex(ValueError,'箭头mask'):require_detection_assets(self.a)

    def test_arrow_bank_isolated_by_data_root_and_file_version(self):
        with patch('src.image.bigmap_marker.SOUTH_MASK',self.root/'空_internal/mask.png'):
            first_key=_mask_key(self.da/ARROW_MASK)
            first=_compact_bank((1.,),30,first_key)
            second=_compact_bank((1.,),30,_mask_key(self.db/ARROW_MASK))
            self.assertEqual(len(first),12);self.assertIsNot(first,second)
            Image.new('L',(22,24),255).save(self.da/ARROW_MASK)
            changed=_mask_key(self.da/ARROW_MASK)
            self.assertNotEqual(first_key,changed)
            self.assertIsNot(first,_compact_bank((1.,),30,changed))

    def test_start_rejects_missing_assets_before_queue_or_focus(self):
        runtime=EngineRuntime(self.a)
        runtime.task=SimpleNamespace(metadata_only=False,validate_detection_assets=Mock(side_effect=ValueError('缺少特殊模板')))
        runtime.runner=Mock();api=Api(runtime,self.a,readonly=False)
        result=api.command('start')
        self.assertFalse(result['ok']);self.assertIn('缺少特殊模板',result['error'])
        self.assertIsNone(runtime._action_thread);runtime.runner.start.assert_not_called()

    def test_task_probe_initializes_both_private_templates_without_channels(self):
        before={p.relative_to(self.a).as_posix():p.read_bytes() for p in self.a.rglob('*') if p.is_file()}
        with patch('src.image.actual_special_kibo.ASSET_DIR',self.root/'空_internal'),patch('src.image.bigmap_marker.SOUTH_MASK',self.root/'空_internal/mask.png'):
            result=task_setup_smoke(self.a)
        self.assertTrue(result['ok']);self.assertTrue(result['no_game_io'])
        self.assertEqual(result['special_icon_shape'],[8,8,3]);self.assertEqual(result['arrow_templates'],12)
        after={p.relative_to(self.a).as_posix():p.read_bytes() for p in self.a.rglob('*') if p.is_file()}
        self.assertEqual(before,after)

    def test_runtime_checks_before_first_world_focus_and_passes_explicit_paths(self):
        root=Path(__file__).resolve().parents[1]
        text=(root/'src/tasks/onetime/special_kibo_scan_task.py').read_text(encoding='utf-8')
        tree=ast.parse(text)
        task=next(node for node in tree.body if isinstance(node,ast.ClassDef) and node.name=='SpecialKiboScanTask')
        method=next(node for node in task.body if isinstance(node,ast.FunctionDef) and node.name=='_run_short_patrol')
        calls=[node for node in ast.walk(method) if isinstance(node,ast.Call) and isinstance(node.func,ast.Attribute)]
        validate=next(node.lineno for node in calls if node.func.attr=='validate_detection_assets')
        focus=next(node.lineno for node in calls if node.func.attr=='_patrol_ensure_world_screen')
        self.assertLess(validate,focus)
        self.assertIn("ActualSpecialKiboDetector(self.storage_root / 'assets/map/special_kibo_core8_source.png')",text)
        self.assertIn("mask_path=self.storage_root / 'assets/map/bigmap_arrow_south_mask.png'",text)
