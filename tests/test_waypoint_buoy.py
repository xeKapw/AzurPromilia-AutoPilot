"""外部浮标识别：距离文字锚点、跟踪、箭头方向、多目标与显示文案。

全部用例走脚本化 OCR 替身，不依赖本地模型；真实整帧/裁剪的实测数字见
任务报告（用 ``src.core.ocr`` 的 PP-OCRv5 单独跑）。
"""
import time

import cv2
import numpy as np
import pytest

from src.core.geometry import Box
from src.image import waypoint_buoy as wb
from src.image.waypoint_buoy import (BuoyDisplayWorker, detect, format_status,
                                     normalize_frame)


class _ScriptedOcr:
    """按输入尺寸/次数返回脚本化结果的 OCR 替身，并记录每次调用的图像尺寸。"""

    def __init__(self, handler):
        self._handler = handler
        self.calls = []

    def ocr(self, image):
        self.calls.append(image.shape)
        return self._handler(image) or []


class _BrokenOcr:
    def ocr(self, image):
        raise RuntimeError("ocr unavailable")


@pytest.fixture(autouse=True)
def _reset_tracking():
    wb.reset_tracking()
    yield
    wb.reset_tracking()


# ── normalize_frame ─────────────────────────────────────────────

def test_normalize_1080p_is_passthrough():
    frame = np.zeros((1080, 1920, 3), np.uint8)
    assert normalize_frame(frame) is frame


def test_normalize_1922x1112_crops_title_bar():
    frame = np.arange(1112 * 1922, dtype=np.uint32).reshape(1112, 1922)
    out = normalize_frame(frame)
    assert out.shape == (1080, 1920)
    assert out[0, 0] == frame[31, 1]
    assert out[-1, -1] == frame[1110, 1920]


def test_normalize_1280x720_scales_to_1080p():
    frame = np.zeros((720, 1280, 3), np.uint8)
    assert normalize_frame(frame).shape == (1080, 1920, 3)


def test_normalize_rejects_non_16_9():
    with pytest.raises(ValueError):
        normalize_frame(np.zeros((768, 1024, 3), np.uint8))


# ── 距离正则：排除 ms ──────────────────────────────────────────

def test_parse_distance_accepts_meters():
    assert wb._parse_distance("161m") == 161
    assert wb._parse_distance("169 m") == 169
    assert wb._parse_distance("距离214m") == 214
    assert wb._parse_distance("1234m") == 1234


def test_parse_distance_rejects_milliseconds_and_long_numbers():
    assert wb._parse_distance("69ms") is None
    assert wb._parse_distance("62ms") is None
    assert wb._parse_distance("161ms") is None
    assert wb._parse_distance("12345m") is None
    assert wb._parse_distance("m") is None
    assert wb._parse_distance("") is None


# ── detect：1.5x 回退、跟踪、多目标、空结果 ──────────────────────

def _black():
    return np.zeros((1080, 1920, 3), np.uint8)


def test_detect_empty_frame_returns_no_targets(monkeypatch):
    engine = _ScriptedOcr(lambda image: [])
    monkeypatch.setattr("src.core.ocr.get_ocr_engine", lambda: engine)
    result = detect(_black())
    assert result["found"] is False
    assert result["targets"] == []
    assert format_status(result) == "无浮标"
    # 原尺寸与 1.5x 两条路径都被试过
    assert result["timings"]["full"] is not None
    assert result["timings"]["upscale"] is not None


def test_detect_ocr_exception_is_not_found(monkeypatch):
    monkeypatch.setattr("src.core.ocr.get_ocr_engine", lambda: _BrokenOcr())
    result = detect(_black())
    assert result["found"] is False
    assert result["targets"] == []


def test_upscale_fallback_maps_coordinates(monkeypatch):
    def handler(image):
        # 只有 1.5x 的中央区域（1520*1.5=2280 宽）能读到
        if image.shape[1] >= 2000:
            return [Box(x=10, y=10, width=40, height=20,
                        name="123m", confidence=0.9)]
        return []

    engine = _ScriptedOcr(handler)
    monkeypatch.setattr("src.core.ocr.get_ocr_engine", lambda: engine)
    result = detect(_black())
    assert result["found"] is True
    assert result["path"] == "upscale"
    target = result["targets"][0]
    assert target["distance"] == 123
    x, y, w, h = target["box"]
    # 原图坐标 = 中央区域原点 + 缩放坐标/1.5
    assert abs(x - (189 + round(10 / 1.5))) <= 2
    assert abs(y - (188 + round(10 / 1.5))) <= 2
    assert w >= 26 and h >= 13
    assert target["direction"] in wb.NAMES


def test_track_hit_skips_full_scan(monkeypatch):
    engine = _ScriptedOcr(
        lambda image: [Box(x=5, y=5, width=30, height=14, name="55m", confidence=0.9)])
    monkeypatch.setattr("src.core.ocr.get_ocr_engine", lambda: engine)

    first = detect(_black())
    assert first["path"] == "full"
    calls_after_first = len(engine.calls)

    second = detect(_black())
    assert second["path"] == "track"
    # 跟踪命中只 OCR 一个小块，没有再扫全区域
    assert len(engine.calls) == calls_after_first + 1
    height, width = engine.calls[-1][:2]
    assert width < 400 and height < 200
    assert second["timings"]["full"] is None
    assert second["targets"][0]["distance"] == 55


def test_track_miss_falls_back_to_full_scan(monkeypatch):
    state = {"calls": 0}

    def handler(image):
        state["calls"] += 1
        if state["calls"] == 1:          # 第一次全区域命中
            return [Box(x=5, y=5, width=30, height=14, name="55m")]
        if image.shape[1] < 400:         # 跟踪小块丢失
            return []
        return [Box(x=500, y=300, width=40, height=18, name="44m")]

    engine = _ScriptedOcr(handler)
    monkeypatch.setattr("src.core.ocr.get_ocr_engine", lambda: engine)
    assert detect(_black())["path"] == "full"
    second = detect(_black())
    assert second["path"] == "full"
    assert second["timings"]["track"] is not None
    assert second["targets"][0]["distance"] == 44


def test_track_uses_every_last_box(monkeypatch):
    engine = _ScriptedOcr(
        lambda image: [Box(x=5, y=5, width=40, height=20, name="99m")]
        if image.shape[1] < 400 else [])
    monkeypatch.setattr("src.core.ocr.get_ocr_engine", lambda: engine)
    wb._LAST_TEXT_BOXES = [(400, 300, 40, 20), (1000, 300, 40, 20)]

    result = detect(_black())
    assert result["path"] == "track"
    # 两个上帧文字框各 OCR 一次小块，都没有回退到全区域
    assert len(engine.calls) == 2
    assert result["timings"]["full"] is None


def test_detect_returns_multiple_targets(monkeypatch):
    boxes = [Box(x=100, y=400, width=40, height=20, name="161m", confidence=0.99),
             Box(x=800, y=300, width=40, height=20, name="17m", confidence=0.97)]
    engine = _ScriptedOcr(lambda image: boxes)
    monkeypatch.setattr("src.core.ocr.get_ocr_engine", lambda: engine)
    result = detect(_black())
    assert result["found"] is True
    assert len(result["targets"]) == 2
    assert sorted(t["distance"] for t in result["targets"]) == [17, 161]
    assert format_status(result).count(" | ") == 1


def test_merge_targets_dedups_close_icons():
    def target(distance, icon, confidence=0.9):
        return {"distance": distance, "icon_center": icon,
                "confidence": confidence, "type": "未知", "direction": "前"}

    merged = wb._merge_targets([
        target(10, (100, 100), confidence=0.5),
        target(20, (110, 105), confidence=0.9),   # 距上一条 <30px，保留高置信度
        target(30, (400, 400), confidence=0.8),
    ])
    assert len(merged) == 2
    assert sorted(t["distance"] for t in merged) == [20, 30]


def test_merge_targets_keeps_targets_exactly_outside_threshold():
    def target(distance, icon):
        return {"distance": distance, "icon_center": icon,
                "confidence": 0.9, "type": "未知", "direction": "前"}

    merged = wb._merge_targets([target(10, (100, 100)),
                                target(20, (100 + wb.MERGE_DIST, 100))])
    assert len(merged) == 2


# ── 箭头与方向 ─────────────────────────────────────────────────

def _chevron_frame(arrow_box):
    frame = np.zeros((1080, 1920, 3), np.uint8)
    x, y, w, h = arrow_box
    patch = np.full((h, w, 3), (74, 180, 220), np.uint8)   # HSV 亮薄荷绿
    frame[y:y + h, x:x + w] = cv2.cvtColor(patch, cv2.COLOR_HSV2BGR)
    return frame


def test_has_chevron_detects_green_arrow_in_ring():
    frame = _chevron_frame((820, 855, 10, 7))
    # 图标中心 (800, 820)，箭头中心约 (825, 858)，距离约 46px
    assert wb._has_chevron(frame, 800, 820, (760, 840, 50, 20)) is True


def test_has_chevron_ignores_far_and_text_overlapping_blocks():
    far = _chevron_frame((900, 700, 10, 7))
    assert wb._has_chevron(far, 800, 820, None) is False
    overlapping = _chevron_frame((820, 855, 10, 7))
    assert wb._has_chevron(overlapping, 800, 820, (818, 850, 20, 20)) is False


def test_direction_offscreen_uses_ellipse_and_inside_uses_horizontal():
    direction, angle = wb._direction(wb.CX, wb.CY - wb.RY, offscreen=True)
    assert direction == "前" and abs(angle - 0.0) < 1.0
    direction, angle = wb._direction(wb.CX, wb.CY + wb.RY, offscreen=True)
    assert direction == "后"
    direction, _ = wb._direction(wb.CX - 300, 600, offscreen=False)
    assert direction == "左前"
    direction, _ = wb._direction(wb.CX, 600, offscreen=False)
    assert direction == "前"
    direction, _ = wb._direction(wb.CX + 300, 600, offscreen=False)
    assert direction == "右前"


# ── format_status ──────────────────────────────────────────────

def test_format_status_empty():
    assert format_status({}) == "无浮标"
    assert format_status({"found": False, "targets": []}) == "无浮标"


def test_format_status_multiple_targets():
    result = {"targets": [
        {"type": "未知", "direction": "前", "distance": 161},
        {"type": "未知", "direction": "左", "distance": 17},
    ]}
    assert format_status(result) == "浮标 未知 前 161m | 浮标 未知 左 17m"


def test_format_status_without_distance_and_caps_two():
    result = {"targets": [
        {"type": "蛋", "direction": "右前", "distance": None},
        {"type": "奇波", "direction": "后", "distance": 24},
        {"type": "未知", "direction": "左", "distance": 9},
    ]}
    text = format_status(result)
    assert text == "浮标 蛋 右前 | 浮标 奇波 后 24m"
    assert text.count(" | ") == 1


# ── 默认关闭：零线程、零 OCR ────────────────────────────────────

def test_disabled_worker_has_no_thread_and_never_submits():
    worker = BuoyDisplayWorker(False)
    assert worker.enabled is False
    assert worker._thread is None and worker._queue is None
    assert wb._LAST_TEXT_BOXES == []
    started = time.monotonic()
    assert worker.submit(_black()) is False
    assert time.monotonic() - started < 0.05
    worker.close()
    assert worker._thread is None
