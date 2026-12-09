"""追踪距离读取：只伪造 OCR 结果与合成图像，不跑真实 onnx 推理。"""
from types import SimpleNamespace
import unittest
from unittest.mock import Mock

import numpy as np

from src.perception.tracked_distance import (
    TrackedDistance, has_marker_above, parse_distance_candidates, read_tracked_distance)


def _engine(boxes):
    """伪造 OCREngine：只有 .ocr 方法，自身不可调用。"""
    return SimpleNamespace(ocr=Mock(return_value=boxes))


class _CallableOCR:
    """模拟 IndependentRangeOCR：只有 __call__，没有 .ocr 属性。"""

    def __init__(self, boxes):
        self.boxes = boxes
        self.calls = 0

    def __call__(self, *, frame, box, threshold=.85, log=False):
        self.calls += 1
        return self.boxes


def _box(name, x, y, width, height, confidence=0.95):
    return SimpleNamespace(name=name, x=x, y=y, width=width, height=height, confidence=confidence)


def _frame(marker=False):
    """400x300 纯背景；marker=True 时在候选 A 的文字框正上方画高饱和色块。"""
    frame = np.full((300, 400, 3), 30, np.uint8)
    if marker:
        # 候选 A（OCR 坐标 100,100,40,20 -> 原图 90,86)-(110,96）正上方的标记区域
        frame[63:75, 86:114] = (0, 215, 255)
    return frame


class TrackedDistanceTests(unittest.TestCase):
    def test_single_69m_with_marker_is_read(self):
        ocr = _engine([_box('69m', 100, 100, 40, 20, 0.93)])
        result = read_tracked_distance(_frame(marker=True), ocr)
        self.assertEqual(result, TrackedDistance(69, 0.93, (90, 86, 110, 96)))

    def test_callable_only_wrapper_without_ocr_attribute_is_supported(self):
        wrapper = _CallableOCR([_box('69m', 100, 100, 40, 20, 0.93)])
        result = read_tracked_distance(_frame(marker=True), wrapper)
        self.assertEqual(result, TrackedDistance(69, 0.93, (90, 86, 110, 96)))
        self.assertFalse(hasattr(wrapper, 'ocr'))
        self.assertEqual(wrapper.calls, 1)

    def test_invalid_text_range_and_confidence_are_rejected(self):
        texts = ('999m', '0m', 'abc', '2501m', '-3m', '69')
        boxes = [_box(text, 100, 100, 40, 20) for text in texts]
        boxes.append(_box('69m', 150, 100, 40, 20, 0.50))
        self.assertIsNone(read_tracked_distance(_frame(marker=True), _engine(boxes)))

    def test_distance_bounds_are_inclusive(self):
        for text, distance_m in (('1m', 1), ('250m', 250)):
            with self.subTest(text=text):
                result = read_tracked_distance(
                    _frame(marker=True), _engine([_box(text, 100, 100, 40, 20)]),
                    require_marker=False)
                self.assertEqual(result.distance_m, distance_m)

    def test_marker_heuristic_selects_the_icon_backed_candidate(self):
        boxes = [_box('89m', 400, 300, 40, 20, 0.99), _box('69m', 100, 100, 40, 20, 0.90)]
        result = read_tracked_distance(_frame(marker=True), _engine(boxes))
        self.assertEqual(result.distance_m, 69)

    def test_highest_confidence_wins_without_marker_requirement(self):
        boxes = [_box('89m', 400, 300, 40, 20, 0.99), _box('69m', 100, 100, 40, 20, 0.90)]
        result = read_tracked_distance(_frame(), _engine(boxes), require_marker=False)
        self.assertEqual(result.distance_m, 89)

    def test_require_marker_without_icon_returns_none(self):
        ocr = _engine([_box('69m', 100, 100, 40, 20, 0.99)])
        self.assertIsNone(read_tracked_distance(_frame(marker=False), ocr))
        self.assertIsNotNone(read_tracked_distance(_frame(marker=False), ocr, require_marker=False))

    def test_upscaled_and_original_boxes_map_to_same_original_pixels(self):
        high = read_tracked_distance(
            _frame(marker=True), _engine([_box('69m', 100, 100, 40, 20)]), upscale=2.0)
        low = read_tracked_distance(
            _frame(marker=True), _engine([_box('69m', 50, 50, 20, 10)]), upscale=1.0)
        self.assertEqual(high.bbox, (90, 86, 110, 96))
        self.assertEqual(low.bbox, high.bbox)

    def test_parse_filters_edges_and_restores_coordinates(self):
        raw = [
            _box('69m', 100, 60, 40, 18, 0.91),
            _box('89m', 2, 60, 40, 18, 0.99),      # 贴左边缘，可能被块裁断
            _box('5m', 100, 470, 40, 18, 0.95),    # 贴下边缘
        ]
        rows = parse_distance_candidates(raw, origin=(80, 40), scale=2.0, tile_size=(640, 480))
        self.assertEqual(rows, [TrackedDistance(69, 0.91, (130, 70, 150, 79))])

    def test_marker_heuristic_checks_the_strip_above_text_only(self):
        frame = np.full((200, 300, 3), 25, np.uint8)
        bbox = (120, 100, 160, 112)  # 文字高 12，条带为 y 70..88、x 110..170
        self.assertFalse(has_marker_above(frame, bbox))
        below = frame.copy()
        below[116:130, 118:162] = (0, 215, 255)
        self.assertFalse(has_marker_above(below, bbox))
        tiny = frame.copy()
        tiny[70:75, 130:140] = (0, 215, 255)  # 约占条带 4.6%，低于覆盖率下限
        self.assertFalse(has_marker_above(tiny, bbox))
        small = frame.copy()
        small[70:77, 128:148] = (0, 215, 255)  # 约占条带 13%，达到覆盖率下限
        self.assertTrue(has_marker_above(small, bbox))
        above = frame.copy()
        above[70:84, 118:162] = (0, 215, 255)
        self.assertTrue(has_marker_above(above, bbox))

    def test_min_confidence_and_custom_distance_range(self):
        low = _engine([_box('30m', 100, 100, 40, 20, 0.69)])
        self.assertIsNone(read_tracked_distance(_frame(marker=True), low))
        exact = _engine([_box('30m', 100, 100, 40, 20, 0.70)])
        self.assertEqual(
            read_tracked_distance(_frame(marker=True), exact, min_confidence=0.70).distance_m, 30)
        self.assertIsNone(read_tracked_distance(
            _frame(marker=True), exact, min_distance_m=31))


if __name__ == '__main__':
    unittest.main()