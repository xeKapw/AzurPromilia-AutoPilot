"""界面状态判定契约：左上角 OCR 权威、像素仅降级、地名容错匹配。

回归背景（实机 201 航线，2026-10-26）：旧判定只用 ``fast_bigmap`` 的三个
固定单像素取色。游戏 UI 改版后右侧栏一个金色高亮图标压住第三点，命中率
从 100% 跌到 1.75%，开局定位 8.9s 即整轮中止。这里锁定新契约。
"""
import unittest

import numpy as np

from src.tasks.screen_state import (ADVENTURE_MAP, NOT_BIGMAP, WORLD_MAP,
                                    ScreenClassifier, map_level_from_texts, name_matches)


class _Box:
    def __init__(self, name, confidence=1.0):
        self.name = name
        self.confidence = confidence


def _frame(value=0):
    """一张 1080p 合成帧；默认全黑（不是大地图）。"""
    return np.full((1080, 1920, 3), value, dtype=np.uint8)


class MapLevelTextTests(unittest.TestCase):
    def test_adventure_and_world_titles(self):
        self.assertEqual(map_level_from_texts([("冒险地图", 1.0)]), ADVENTURE_MAP)
        self.assertEqual(map_level_from_texts([("世界地图", 1.0)]), WORLD_MAP)

    def test_title_survives_adjacent_text(self):
        # 实测左上角会同时输出等级昵称与标题两个 box。
        self.assertEqual(
            map_level_from_texts([("LV.68监羽西格尼", 0.891), ("冒险地图", 0.999)]),
            ADVENTURE_MAP)

    def test_world_screen_noise_is_not_a_map(self):
        # 实测世界帧左上角只有 Esc / 数字噪声。
        self.assertIsNone(map_level_from_texts([("Esc", 0.75)]))
        self.assertIsNone(map_level_from_texts([("7", 0.79), ("EsC", 0.794)]))
        self.assertIsNone(map_level_from_texts([]))


class NameMatchTests(unittest.TestCase):
    TARGET = "弗利斯城邦"

    def test_exact_and_prefix(self):
        for name in ("弗利斯城邦", "弗利斯城", "利斯城邦", "弗利斯"):
            self.assertTrue(name_matches(name, self.TARGET), name)

    def test_two_disjoint_chars_suffice(self):
        """用户要求：取几个字里有 2 个字对上即可，即使不连贯。"""
        self.assertTrue(name_matches("弗X利X邦", self.TARGET))
        self.assertTrue(name_matches("弗利", self.TARGET))
        self.assertTrue(name_matches("Lv.74环影猴弗利斯城邦", self.TARGET))

    def test_single_char_is_not_enough(self):
        for name in ("弗", "利", "斯", "城", "邦"):
            self.assertFalse(name_matches(name, self.TARGET), name)

    def test_generic_suffix_is_not_enough(self):
        # 冒险地图多以 城邦/山谷 结尾；只命中后缀不能确认是哪张图。
        self.assertFalse(name_matches("城邦", self.TARGET))
        self.assertFalse(name_matches("山谷", self.TARGET))
        self.assertFalse(name_matches("弗邦", self.TARGET))

    def test_other_map_rejected(self):
        for name in ("新芽山谷", "迷迹森林", ""):
            self.assertFalse(name_matches(name, self.TARGET), name)

    def test_sibling_adventure_map(self):
        """新芽山谷与弗利斯城邦是同级别冒险地图，互不误判。"""
        self.assertTrue(name_matches("新芽山谷", "新芽山谷"))
        self.assertTrue(name_matches("新芽", "新芽山谷"))
        self.assertFalse(name_matches("新芽山谷", self.TARGET))
        self.assertFalse(name_matches(self.TARGET, "新芽山谷"))


class CenteredTitleTests(unittest.TestCase):
    @staticmethod
    def box(text, center, y=51, width=90, confidence=.99):
        b = _Box(text, confidence)
        b.x, b.y = center-width/2-672, y-15-10  # coordinates local to TOP_BANNER
        b.width, b.height = width, 30
        return b

    def classify(self, boxes, level='冒险地图'):
        output = iter(([_Box(level)], boxes))
        return ScreenClassifier().classify(_frame(), lambda _: next(output), force=True).map_name

    def test_either_map_title_wins_over_both_side_labels_and_box_order(self):
        for name, other in (('弗利斯城邦', '新芽山谷'), ('新芽山谷', '弗利斯城邦')):
            side = [self.box('雾梦幽境',1180,24), self.box(other,770,75)]
            title = self.box(name,957)
            for boxes in ([*side,title], [title,*side]):
                self.assertEqual(self.classify(boxes),name)

    def test_split_title_joins_in_spatial_order_only(self):
        self.assertEqual(self.classify([self.box('山谷',992,width=54),self.box('新芽',932,width=56)]),'新芽山谷')
        self.assertEqual(self.classify([self.box('新',890,width=25), self.box('芽',1030,width=25)]),'')

    def test_no_title_on_world_map_or_from_conflicts_noise_or_edges(self):
        self.assertEqual(self.classify([self.box('新芽山谷',960)], level='世界地图'),'')
        for boxes in ([], [self.box('新芽山谷',760)], [self.box('新芽山谷',960,confidence=.31)],
                      [self.box('雾梦幽境',960)], [self.box('新芽山谷',960),self.box('弗利斯城邦',960,78)],
                      [self.box('新芽山谷弗利斯城邦',960)]):
            self.assertEqual(self.classify(boxes),'')


class ClassifierTests(unittest.TestCase):
    def test_ocr_is_authoritative_over_pixel_signature(self):
        """像素签名命中也不能绕过 OCR —— 这正是原 bug 的根因。"""
        frame = _frame()
        calls = []

        def ocr(_image):
            calls.append(1)
            return [_Box("冒险地图")]

        state = ScreenClassifier(cache_size=1).classify(frame, ocr, force=True)
        self.assertTrue(state.is_bigmap)
        self.assertEqual(state.map_level, ADVENTURE_MAP)
        self.assertEqual(state.source, "ocr")
        self.assertTrue(calls, "OCR must be consulted even when pixels look like a map")

    def test_pixel_signature_cannot_fake_a_bigmap(self):
        """左侧没有标题文本时，即便像素像大图也必须判 world。"""
        frame = _frame()
        state = ScreenClassifier(cache_size=1).classify(
            frame, lambda _i: [_Box("Esc", 0.75)], force=True)
        self.assertFalse(state.is_bigmap)
        self.assertEqual(state.source, "ocr")

    def test_low_confidence_text_is_discarded(self):
        state = ScreenClassifier(cache_size=1).classify(
            frame := _frame(), lambda _i: [_Box("冒险地图", 0.30)], force=True)
        self.assertFalse(state.is_bigmap)

    def test_cache_avoids_repeated_evaluation(self):
        """同一帧重复判定只做一次 OCR（大图帧含标题+地名两次 OCR 调用）。"""
        frame = _frame()
        counter = {"n": 0}

        def ocr(_image):
            counter["n"] += 1
            return [_Box("冒险地图")]

        cls = ScreenClassifier(cache_size=4, ttl=0.0)
        cls.classify(frame, ocr)
        first = counter["n"]
        self.assertGreater(first, 0, "first classify must consult OCR")
        for _ in range(5):
            cls.classify(frame, ocr)
        self.assertEqual(counter["n"], first,
                         "same frame must be classified exactly once")

    def test_force_bypasses_time_window_cache(self):
        counter = {"n": 0}

        def ocr(_image):
            counter["n"] += 1
            return [_Box("冒险地图")]

        cls = ScreenClassifier(cache_size=4, ttl=5.0)
        cls.classify(_frame(), ocr, force=True)
        first = counter["n"]
        # 不同的新帧 + force：必须重新判定，不能吃 ttl 时窗缓存。
        cls.classify(_frame(), ocr, force=True)
        self.assertEqual(counter["n"], first * 2,
                         "force=True must re-evaluate a new frame")

    def test_invalid_frame_is_unknown(self):
        cls = ScreenClassifier()
        for bad in (None, np.zeros((10, 10), dtype=np.uint8),
                    np.zeros((1080, 1920, 4), dtype=np.uint8)):
            self.assertEqual(cls.classify(bad, lambda _i: []).kind, "unknown")

    def test_no_ocr_falls_back_to_pixel_signature(self):
        """只有离线无 OCR 时才允许降级；此时给不出地图层级。"""
        frame = _frame()
        state = ScreenClassifier(cache_size=1).classify(frame, None, force=True)
        self.assertEqual(state.source, "pixel")




if __name__ == "__main__":
    unittest.main()
