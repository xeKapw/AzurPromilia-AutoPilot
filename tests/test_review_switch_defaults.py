"""复检开关的默认值与旧版说明文本迁移。"""
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

from src.core.config_migration import apply_value_migrations, migrate_config_values
from src.tasks.onetime.special_kibo_scan_task import SpecialKiboScanTask


class ReviewSwitchTests(unittest.TestCase):
    keys = ('首次疑似停车复检', '巡航小地图留图复检')
    old = ('巡航首次发现疑似特殊奇波时停车 3 秒做同帧双标识复检（默认关闭）。',
           '巡航中按设定间距保存小地图原图并在结束后自动复检与补扫（默认关闭）。')

    def test_defaults_and_descriptions(self):
        with tempfile.TemporaryDirectory() as directory:
            task = SpecialKiboScanTask(metadata_only=True, data_root=directory)
            for key in self.keys:
                self.assertIs(task.default_config[key], False)
                self.assertTrue(task.config_description[key])

    def test_migrate_text_and_preserve_explicit_switches(self):
        rules = {k: fn for k, fn in SpecialKiboScanTask.config_value_migrations.items() if k in self.keys}
        for key, old in zip(self.keys, self.old):
            for value in (True, False, old, '自定义值'):
                data = {key: value, 'extra': 1}
                migrated, changed = apply_value_migrations(data, rules)
                self.assertIs(migrated[key], False if value == old else value)
                self.assertEqual(migrated['extra'], 1)
                self.assertEqual(changed, value == old)
                self.assertFalse(apply_value_migrations(migrated, rules)[1])
            self.assertNotIn(key, apply_value_migrations({}, rules)[0])

    def test_only_known_text_is_rewritten_once(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / 'SpecialKiboScanTask.json'
            data = {self.keys[0]: True, self.keys[1]: self.old[1], '起飞方式': '长按跳跃', 'extra': [1, 2]}
            path.write_text(json.dumps(data), encoding='utf-8')
            rules = SpecialKiboScanTask.config_value_migrations
            migrate_config_values(path.stem, rules, directory=directory)
            self.assertEqual(json.loads(path.read_bytes()), {**data, self.keys[1]: False})
            with patch('src.core.config_migration.write_json_file') as write:
                migrate_config_values(path.stem, rules, directory=directory)
                write.assert_not_called()

    def test_metadata_does_not_write(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / 'configs' / 'SpecialKiboScanTask.json'
            path.parent.mkdir()
            original = json.dumps(dict(zip(self.keys, self.old))).encode()
            path.write_bytes(original)
            task = SpecialKiboScanTask(metadata_only=True, data_root=directory)
            task.load_config()
            for key in self.keys:
                self.assertIs(task.config[key], False)
            self.assertEqual(path.read_bytes(), original)
