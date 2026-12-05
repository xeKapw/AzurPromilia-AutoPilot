"""繁体中文 OCR 规范化的回归测试（unittest，随 tools/check_offline.py 运行）。"""
from __future__ import annotations

import json
import os
import tempfile
import unittest
from pathlib import Path

from src.core import ocr_text

ROOT = Path(__file__).resolve().parents[1]
PACK = ROOT / "assets" / "lang" / "zh_tw_to_zh_cn.json"
LICENSE = ROOT / "assets" / "lang" / "zh_tw_to_zh_cn.LICENSE.txt"

CASES = (
    ("傳送", "传送"),
    ("冒險地圖", "冒险地图"),
    ("世界地圖", "世界地图"),
    ("星脈節點", "星脉节点"),
    ("採集獲得", "采集获得"),
    ("已獲得", "已获得"),
    ("擊敗", "击败"),
    ("閃爍", "闪烁"),
    ("錨點", "锚点"),
    ("3個", "3个"),
    ("這裡", "这里"),
    ("乾淨", "干净"),
    ("自訂標記", "自定义标记"),
    ("自訂義標記", "自定义标记"),
    ("新增標記", "添加标记"),
    ("刪除標記", "删除标记"),
    ("移除標記", "删除标记"),
    ("標記名稱", "标记名称"),
)


class ZhTwAdaptationTest(unittest.TestCase):
    def setUp(self):
        os.environ.pop(ocr_text.GAME_LOCALE_ENV, None)
        ocr_text.reset_game_locale_cache()

    def tearDown(self):
        os.environ.pop(ocr_text.GAME_LOCALE_ENV, None)
        ocr_text.reset_game_locale_cache()

    def test_pack_present_and_well_formed(self):
        self.assertTrue(PACK.is_file(), "缺少繁体中文适配词表")
        pack = json.loads(PACK.read_text(encoding="utf-8-sig"))
        self.assertEqual(pack["schema"], 1)
        self.assertEqual([entry["name"] for entry in pack["passes"]],
                         ["tsphrases", "tscharacters"])
        self.assertEqual(pack["game_phrases"]["自訂標記"], "自定义标记")
        self.assertEqual(pack["game_phrases"]["新增標記"], "添加标记")
        self.assertEqual(pack["source"]["license"], "Apache-2.0")

    def test_license_bundled(self):
        self.assertTrue(LICENSE.is_file(), "缺少 OpenCC 许可文本")
        text = LICENSE.read_text(encoding="utf-8")
        self.assertIn("Apache License", text)
        self.assertIn("BYVoid/OpenCC", text)

    def test_canonicalize_traditional(self):
        ocr_text.set_game_locale("繁體中文")
        for source, expected in CASES:
            with self.subTest(source=source):
                self.assertEqual(ocr_text.canonicalize_ocr_text(source), expected)

    def test_canonicalize_keeps_simplified(self):
        ocr_text.set_game_locale("zh_CN")
        for text in ("传送", "冒险地图", "世界地图", "星脉节点", "自定义标记"):
            with self.subTest(text=text):
                self.assertEqual(ocr_text.canonicalize_ocr_text(text), text)

    def test_identity_names_survive(self):
        ocr_text.set_game_locale("zh_TW")
        for name in ("弗利斯城邦", "新芽山谷", "夏露露村"):
            with self.subTest(name=name):
                self.assertEqual(ocr_text.canonicalize_ocr_text(name), name)

    def test_locale_aliases(self):
        self.assertEqual(ocr_text.normalize_game_locale("繁體中文"), "zh_TW")
        self.assertEqual(ocr_text.normalize_game_locale("zh-TW"), "zh_TW")
        self.assertEqual(ocr_text.normalize_game_locale("简体"), "zh_CN")
        self.assertIsNone(ocr_text.normalize_game_locale("fr_FR"))

    def test_env_overrides_task_setting(self):
        ocr_text.set_game_locale("简体中文")
        os.environ[ocr_text.GAME_LOCALE_ENV] = "zh_TW"
        self.assertEqual(ocr_text.get_game_locale(), "zh_TW")
        self.assertEqual(ocr_text.canonicalize_ocr_text("傳送"), "传送")

    def test_missing_pack_raises_only_when_required(self):
        original = ocr_text.pack_path
        with tempfile.TemporaryDirectory() as directory:
            missing = Path(directory) / "missing.json"
            ocr_text.pack_path = lambda: missing
            try:
                ocr_text.set_game_locale("zh_TW")
                with self.assertRaisesRegex(ValueError, "繁体中文适配词表缺失或无效"):
                    ocr_text.require_game_locale_assets()
                # 运行期缺词表不能打断巡航：原样返回。
                self.assertEqual(ocr_text.canonicalize_ocr_text("傳送"), "傳送")
                ocr_text.set_game_locale("zh_CN")
                ocr_text.require_game_locale_assets()
            finally:
                ocr_text.pack_path = original
                ocr_text.reset_game_locale_cache()

    def test_ocr_engine_parse_canonicalizes_boxes(self):
        try:
            import numpy as np
        except ImportError:
            self.skipTest("需要 numpy")
        from src.core.ocr import OCREngine

        poly = np.array([[0, 0], [60, 0], [60, 20], [0, 20]], dtype=float)
        results = [[[poly, ("傳送", 0.99)]]]

        ocr_text.set_game_locale("zh_TW")
        self.assertEqual([box.name for box in OCREngine._parse_result(results, 0, 0, 0.0)],
                         ["传送"])

        ocr_text.set_game_locale("zh_CN")
        self.assertEqual([box.name for box in OCREngine._parse_result(results, 0, 0, 0.0)],
                         ["傳送"])

    def test_screen_state_reads_converted_titles(self):
        try:
            from src.tasks.screen_state import (
                ADVENTURE_MAP, WORLD_MAP, map_level_from_texts)
        except ImportError:
            self.skipTest("需要完整运行依赖")
        ocr_text.set_game_locale("zh_TW")
        adventure = ocr_text.canonicalize_ocr_text("冒險地圖")
        world = ocr_text.canonicalize_ocr_text("世界地圖")
        self.assertEqual(map_level_from_texts([(adventure, 0.99)]), ADVENTURE_MAP)
        self.assertEqual(map_level_from_texts([(world, 0.99)]), WORLD_MAP)

    def test_task_exposes_game_language_config(self):
        try:
            from src.tasks.onetime import special_kibo_scan_task as task_module
        except ImportError:
            self.skipTest("需要完整运行依赖")
        with tempfile.TemporaryDirectory() as directory:
            task = task_module.SpecialKiboScanTask(metadata_only=True, data_root=Path(directory))
            key = task_module.GAME_LANGUAGE_KEY
            self.assertEqual(task.default_config[key], "zh_CN")
            self.assertEqual(task.config_type[key]["type"], "drop_down")
            self.assertEqual(set(task.config_type[key]["options"]), {"zh_CN", "zh_TW"})
            self.assertEqual(task.config_type[key]["option_labels"]["zh_TW"], "繁體中文")

            task.load_config()
            task.config[key] = "zh_TW"
            task._apply_game_locale()
            self.assertEqual(ocr_text.get_game_locale(), "zh_TW")


if __name__ == "__main__":
    unittest.main()
