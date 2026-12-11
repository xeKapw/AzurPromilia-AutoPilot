"""发行包必须携带追踪锚点选点读取的基准点位表。

``load_map_points`` 对缺失的表静默跳过，所以打包遗漏不会报错、只会让锚点选择
返回空表并跳过功能。这里只核对构建清单与 stage 复制结果，不执行完整安装包构建。
"""
from __future__ import annotations

import hashlib
from pathlib import Path
import shutil
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

from tools import build_desktop as builder

ROOT = Path(__file__).resolve().parents[1]
OFFICIAL_TABLES = (
    'assets/map/official_tables/collectibles_felis.json',
    'assets/map/official_tables/collectibles_sprout_valley.json',
    'assets/map/official_tables/exploration_points.json',
    'assets/map/official_tables/kibo_eggs.json',
)


class OfficialTablePackagingContracts(unittest.TestCase):
    def test_anchor_tables_are_staged_and_payload_whitelisted(self):
        for relative in OFFICIAL_TABLES:
            with self.subTest(relative=relative):
                self.assertIn(relative, builder.REQUIRED_INPUTS)
                self.assertIn(relative, builder.PROGRAM_MAP_ASSETS)
                self.assertFalse(builder.forbidden_payload(relative))
                self.assertFalse(builder.forbidden_payload('_internal/' + relative))

    def test_unrelated_official_tables_are_not_added(self):
        # load_map_points 只读三张数据表（按地图拆成四个文件）；图标表与 macro 规划
        # 由地图 UI 端点读取，不属于本次锚点选点功能，不扩大发行包白名单。
        for relative in ('assets/map/official_tables/collectible_icon_map.json',
                         'assets/map/official_tables/macro_plan_kibo_eggs.json'):
            with self.subTest(relative=relative):
                self.assertNotIn(relative, builder.PROGRAM_MAP_ASSETS)

    def test_stage_copies_present_anchor_tables_byte_identical(self):
        present = [relative for relative in OFFICIAL_TABLES if (ROOT / relative).is_file()]
        if not present:
            self.skipTest('本地未提供基准点位表；数据文件不入库，跳过 stage 复制校验')
        with TemporaryDirectory() as directory:
            directory = Path(directory)
            project = directory / 'project'
            staging = directory / 'staging'
            for relative in builder.REQUIRED_INPUTS:
                path = project / relative
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(b'fixture')
            (project / 'release-policy.json').write_text('{"files": []}', encoding='utf-8')
            for relative in present:
                shutil.copyfile(ROOT / relative, project / relative)
            with patch.object(builder, 'ROOT', project):
                builder.stage_sources(staging)
            staged = {path.relative_to(staging).as_posix()
                      for path in staging.rglob('*') if path.is_file()}
            self.assertEqual(staged, set(builder.REQUIRED_INPUTS))
            for relative in OFFICIAL_TABLES:
                self.assertTrue((staging / relative).is_file(), relative)
            for relative in present:
                with self.subTest(relative=relative):
                    self.assertEqual(
                        hashlib.sha256((staging / relative).read_bytes()).hexdigest(),
                        hashlib.sha256((ROOT / relative).read_bytes()).hexdigest())


if __name__ == '__main__':
    unittest.main()