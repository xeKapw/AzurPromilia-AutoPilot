"""飞行饱食度（翅膀 HUD 右侧进度条）检测。

坐标来源（实机 2026-10-26，14 个 airborne 帧交叉验证）：

    进度条带区  x 1115 .. 1208 ,  y 833 .. 839   （1080p 客户端坐标）
    已填充段    x 1115 .. 1164  （实测恒为 50px，色 RGB(73,209,159)）
    档位判据    看**最左侧** x≈1118 的颜色，与用户要求一致

    绿色 RGB(73,209,159)  H≈79  -> 满速 100%
    黄色（待取色）               -> 降速  80%
    红色（待取色）               -> 降速  50%

注意：绿色与 ``flight_pixel_detector`` 的 ``#49D19F`` 是同一个颜色，二者是
同一组 HUD 元素（翅膀图标 + 右侧饱食度条）。这也是为什么本模块的坐标必须
贴着 (1103,835) 那个食物 buff 图标向右找。

**当前限制（不得当成已验证）**：黄色与红色的实际取值尚未在游戏里采到。
本模块因此把它们做成可配置阈值，并在未标定时只区分"绿 / 非绿"，
绝不猜一个颜色就宣称能分出三档。进度条只用于**提示与降速预警**，
不参与定位判定。
"""
from __future__ import annotations

from dataclasses import dataclass

import numpy as np

#: 饱食度进度条带区（1080p 客户端绝对坐标，含两端）。
BAR_X0, BAR_X1 = 1115, 1208
BAR_Y0, BAR_Y1 = 833, 839

#: 判定档位用的采样列：贴近最左端（用户要求看最左侧颜色）。
SAMPLE_X = 1118
SAMPLE_Y = 836

#: 绿色档（满速）。实机 14 帧恒为 RGB(73,209,159)。
GREEN_RGB = (73, 209, 159)
#: 黄色档（饥饿 80% 速）。实机 2026-11-29 3 帧交叉验证恒为 RGB(255,235,167..168) (#FFEBA7, HSV 23/87/255)。
YELLOW_RGB = (255, 235, 167)
RGB_TOLERANCE = 22

#: 三档速度倍率。绿=满速，黄=80%，红=50%。
SPEED_RATIO = {"green": 1.00, "yellow": 0.80, "red": 0.50, "unknown": None}

#: 色相窗口（OpenCV H 取 0..180）。
_HUE_GREEN = (60, 95)
_HUE_YELLOW = (15, 35)
_HUE_RED_A = (0, 10)
_HUE_RED_B = (170, 180)

MIN_SATURATION = 75
MIN_VALUE = 80
#: 黄色（饥饿 80%）HSV 回退判定的最低明度，过滤地面/树干等暗土黄误报（实机 #FFEBA7 为 V=255）。
MIN_YELLOW_FALLBACK_VALUE = 170
#: 进度条左侧多像素采样条带的最低一致比例（防单像素粒子/光斑误报）。
STRIP_CONSENSUS_RATIO = 0.60
#: 进度条 1080p 参考基准分辨率。
_REF_W, _REF_H = 1920.0, 1080.0


@dataclass(frozen=True)
class SatietyState:
    """一帧的饱食度判定。"""

    level: str          # green / yellow / red / unknown
    speed_ratio: float | None
    filled_px: int      # 绿色填充段长度（诊断用）
    rgb: tuple[int, int, int] | None
    reason: str

    @property
    def is_full_speed(self) -> bool:
        return self.level == "green"


def _hsv(px):
    import cv2
    b, g, r = int(px[0]), int(px[1]), int(px[2])
    h, s, v = cv2.cvtColor(np.uint8([[[b, g, r]]]), cv2.COLOR_BGR2HSV)[0][0]
    return int(h), int(s), int(v)


def _scale_xy(frame, x: int, y: int) -> tuple[int, int]:
    """把 1080p 客户端坐标按帧尺寸等比缩放（支持 2K/4K 等分辨率）。"""
    h, w = frame.shape[:2]
    if w == int(_REF_W) and h == int(_REF_H):
        return x, y
    return int(round(x * (w / _REF_W))), int(round(y * (h / _REF_H)))


def _classify_pixel(rgb: tuple[int, int, int], h: int, s: int, v: int) -> str:
    """判定单个像素的颜色档位。"""
    if all(abs(rgb[i] - GREEN_RGB[i]) <= RGB_TOLERANCE for i in range(3)):
        return "green"
    if all(abs(rgb[i] - YELLOW_RGB[i]) <= RGB_TOLERANCE for i in range(3)):
        return "yellow"
    if s < MIN_SATURATION or v < MIN_VALUE:
        return "unknown"
    if _HUE_GREEN[0] <= h <= _HUE_GREEN[1]:
        return "green"
    if _HUE_YELLOW[0] <= h <= _HUE_YELLOW[1] and v >= MIN_YELLOW_FALLBACK_VALUE:
        return "yellow"
    if _HUE_RED_A[0] <= h <= _HUE_RED_A[1] or _HUE_RED_B[0] <= h <= _HUE_RED_B[1]:
        return "red"
    return "unknown"


def classify_satiety(frame, *, airborne: bool, sample_x: int | None = None,
                     sample_y: int | None = None) -> SatietyState:
    """按进度条左侧多像素条带共识判定饱食度档位（自适应分辨率，防单像素误报）。

    ``airborne`` 是**硬前置**：饱食度条只在飞行 HUD 出现。地面/大地图画面里
    该坐标是游戏场景（实测 ground_origin 帧会读出 RGB(165,122,79) 这类
    土黄色，若不加前置会被误判成 yellow）。调用方须先用
    ``detect_flight_pixels(...).status == 'airborne'`` 确认。
    """
    if frame is None or getattr(frame, "ndim", 0) != 3 or frame.shape[2] != 3:
        return SatietyState("unknown", None, 0, None, "invalid frame")
    if not airborne:
        return SatietyState("unknown", None, 0, None,
                            "not airborne; satiety bar is not on screen")

    fh, fw = frame.shape[:2]
    if sample_x is None or sample_y is None:
        cx, cy = _scale_xy(frame, SAMPLE_X, SAMPLE_Y)
        sx_scale = fw / _REF_W
        sy_scale = fh / _REF_H
        x0_s = max(0, cx - max(1, int(round(2 * sx_scale))))
        x1_s = min(fw - 1, cx + max(4, int(round(12 * sx_scale))))
        y0_s = max(0, cy - max(1, int(round(1 * sy_scale))))
        y1_s = min(fh - 1, cy + max(1, int(round(1 * sy_scale))))
    else:
        cx, cy = int(sample_x), int(sample_y)
        if not (0 <= cy < fh and 0 <= cx < fw):
            return SatietyState("unknown", None, 0, None, "sample outside frame")
        x0_s = max(0, cx - 1)
        x1_s = min(fw - 1, cx + 1)
        y0_s = max(0, cy - 1)
        y1_s = min(fh - 1, cy + 1)

    if not (0 <= cy < fh and 0 <= cx < fw):
        return SatietyState("unknown", None, 0, None, "sample outside frame")

    import cv2
    patch = frame[y0_s:y1_s + 1, x0_s:x1_s + 1]
    hsv_patch = cv2.cvtColor(patch, cv2.COLOR_BGR2HSV)
    counts = {"green": 0, "yellow": 0, "red": 0, "unknown": 0}
    total = int(patch.shape[0] * patch.shape[1])
    for py in range(patch.shape[0]):
        for px_i in range(patch.shape[1]):
            bgr = patch[py, px_i]
            rgb_i = (int(bgr[2]), int(bgr[1]), int(bgr[0]))
            h_i, s_i, v_i = int(hsv_patch[py, px_i, 0]), int(hsv_patch[py, px_i, 1]), int(hsv_patch[py, px_i, 2])
            counts[_classify_pixel(rgb_i, h_i, s_i, v_i)] += 1

    px = frame[cy, cx]
    rgb = (int(px[2]), int(px[1]), int(px[0]))
    h, s, v = _hsv(px)
    filled = green_length(frame)

    for lvl in ("green", "yellow", "red"):
        ratio = counts[lvl] / max(1, total)
        if ratio >= STRIP_CONSENSUS_RATIO:
            return SatietyState(
                lvl, SPEED_RATIO[lvl], filled, rgb,
                f"{lvl} bar consensus={counts[lvl]}/{total} RGB={rgb} H={h} S={s} V={v}",
            )
    return SatietyState(
        "unknown", None, filled, rgb,
        f"no bar consensus g={counts['green']} y={counts['yellow']} r={counts['red']}/{total} RGB={rgb} H={h} S={s} V={v}",
    )


def green_length(frame, *, x0: int | None = None, x1: int | None = None,
                 y: int | None = None) -> int:
    """从条带左端起连续绿色像素的数量（填充程度，诊断用，自适应分辨率）。"""
    if frame is None or getattr(frame, "ndim", 0) != 3:
        return 0
    if x0 is None or x1 is None or y is None:
        sx0, sy = _scale_xy(frame, BAR_X0, SAMPLE_Y)
        sx1, _ = _scale_xy(frame, BAR_X1, SAMPLE_Y)
        x0 = sx0 if x0 is None else x0
        x1 = sx1 if x1 is None else x1
        y = sy if y is None else y
    if not (0 <= y < frame.shape[0]):
        return 0
    x0 = max(0, x0)
    x1 = min(frame.shape[1] - 1, x1)
    if x1 < x0:
        return 0
    import cv2
    row = frame[y, x0:x1 + 1]
    hsv = cv2.cvtColor(row.reshape(1, -1, 3), cv2.COLOR_BGR2HSV)[0]
    count = 0
    for h, s, v in hsv:
        if (_HUE_GREEN[0] <= h <= _HUE_GREEN[1]
                and s >= MIN_SATURATION and v >= MIN_VALUE):
            count += 1
        else:
            break   # 只数从左端起连续的那一段
    return count


def describe(state: SatietyState) -> str:
    """给 UI 用的一句话提示。"""
    if state.level == "green":
        return "饱食度充足 · 满速"
    if state.level == "yellow":
        return "饱食度偏低 · 速度 80%"
    if state.level == "red":
        return "饱食度危险 · 速度 50%，请进食"
    return "饱食度未知（未标定颜色）"
