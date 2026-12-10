"""Exact client-frame flight indicator based on right-side Space/Ctrl keycap hints."""
from dataclasses import dataclass

import numpy as np

#: 保留兼容常量（翅膀 HUD 现仅用于面板速度与饱食度识别，不再作为在空判据）。
FLIGHT_CENTER_MAIN = (1097, 795)
FLIGHT_CENTER_BUFF = (1103, 835)
FLIGHT_RGB = "49D19F"
FLIGHT_RGB_YELLOW = "FFEBA7"
FLIGHT_TOLERANCE = 22

#: 1080p 客户端大世界右侧按键提示区：飞行中独占的「提升高度 Space」与「降低高度 Ctrl」。
#: 坐标经 1920x1080 实拍帧（stop_last_world.png）标定：Ctrl 胶囊实际落在 x=1838..1859、
#: y=641..660；框四周各留 2px 容忍 HUD 微小位移，避免框沿压在胶囊边界上导致逐帧翻转。
FLIGHT_HINT_SPACE_BOX = (1792, 603, 1859, 624)
FLIGHT_HINT_CTRL_LEFT_BOX = (1836, 639, 1861, 662)


@dataclass(frozen=True)
class FlightPixelResult:
    status: str  # airborne, ground (indicator absent), unavailable
    matches: tuple[bool, ...]
    reason: str


def _keycap_pill_present(frame: np.ndarray, box: tuple[int, int, int, int]) -> bool:
    """校验固定位置是否存在白底黑字按键胶囊（高白底占比 + 深色字形笔画，防止纯白天空间误判）。"""
    x0, y0, x1, y1 = box
    patch = frame[y0:y1, x0:x1]
    c0 = patch[:, :, 0].astype(np.int16)
    c1 = patch[:, :, 1].astype(np.int16)
    c2 = patch[:, :, 2].astype(np.int16)
    mx = np.maximum(np.maximum(c0, c1), c2)
    mn = np.minimum(np.minimum(c0, c1), c2)
    white_frac = float(((mn >= 200) & ((mx - mn) <= 30)).mean())
    dark_frac = float((mx <= 155).mean())
    return (0.45 <= white_frac <= 0.88) and (0.08 <= dark_frac <= 0.40)


def detect_flight_pixels(frame, centers=(FLIGHT_CENTER_MAIN, FLIGHT_CENTER_BUFF), *,
                         tolerance=FLIGHT_TOLERANCE, channel_order="BGR"):
    """通过右侧按键提示「提升高度 Space」与「降低高度 Ctrl」白底按键胶囊判定是否处于飞行中。

    陆行坐骑与步行状态下仅有 T/G/U/Z，该两处无按键胶囊；同时不受饱食度绿/黄/红变色影响。
    """
    if (not isinstance(frame, np.ndarray) or frame.ndim != 3 or frame.shape[2] != 3
            or channel_order not in ("RGB", "BGR") or not 0 <= tolerance <= 255):
        return FlightPixelResult("unavailable", (), "invalid frame or detector settings")
    h, w = frame.shape[:2]
    if h != 1080 or w != 1920:
        return FlightPixelResult("unavailable", (),
            f"expected 1920x1080 client frame, got {w}x{h}")
    space_ok = _keycap_pill_present(frame, FLIGHT_HINT_SPACE_BOX)
    ctrl_ok = _keycap_pill_present(frame, FLIGHT_HINT_CTRL_LEFT_BOX)
    matches = (space_ok, ctrl_ok)
    is_airborne = space_ok and ctrl_ok
    if is_airborne:
        reason = "检测到右侧飞行按键提示（Space/Ctrl）"
    else:
        reason = "right-side Space/Ctrl flight hint absent"
    return FlightPixelResult("airborne" if is_airborne else "ground", matches, reason)
