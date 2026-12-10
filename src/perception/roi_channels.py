"""Runtime port of the 10-channel preprocessing used to train the v2 icon CNN.

This module is a byte-for-byte behaviour port of
``D:/APAP-cnn-datasets/work/channels.py`` (offline trainer).  The channel order
and every threshold must stay identical or the trained OpenVINO IR will receive
out-of-distribution inputs:

    0..2   RGB, scaled to [0, 1] (channel 0 = R)
    3..5   HSV: H/180, S/255, V/255
    6      purple mask   H 108..165, S >= 40, V >= 50
    7      white mask    S <= 60,  V >= 242
    8      gold mask     V >= 235 and (S <= 60 or (H 10..45 and S >= 40))
    9      Canny edge    0/1

The BGR input is treated as BGR (OpenCV order).  A non-128 input is resized to
128x128 with INTER_AREA before channels are computed.  Only numpy and OpenCV
are used; nothing is imported from the training workspace.
"""
from __future__ import annotations

import cv2
import numpy as np

ROI_SIZE = 128
CHANNEL_NAMES = (
    "R", "G", "B",
    "H/180", "S", "V",
    "purple", "white", "gold", "canny",
)

PURPLE_H_MIN = 108
PURPLE_H_MAX = 165
PURPLE_S_MIN = 40
PURPLE_V_MIN = 50

WHITE_S_MAX = 60
WHITE_V_MIN = 242

GOLD_V_MIN = 235
GOLD_S_MAX = 60
GOLD_H_MIN = 10
GOLD_H_MAX = 45
GOLD_S_MIN = 40

CANNY_LOW = 50
CANNY_HIGH = 150


def _as_uint8_bgr(roi_bgr: np.ndarray) -> np.ndarray:
    if roi_bgr is None or not isinstance(roi_bgr, np.ndarray):
        raise TypeError("roi_bgr must be a numpy array")
    if roi_bgr.ndim != 3 or roi_bgr.shape[2] < 3:
        raise ValueError(f"roi_bgr must be HxWx3+, got shape {getattr(roi_bgr, 'shape', None)}")
    bgr = roi_bgr[:, :, :3]
    if bgr.dtype != np.uint8:
        bgr = np.clip(bgr, 0, 255).astype(np.uint8)
    if bgr.shape[0] != ROI_SIZE or bgr.shape[1] != ROI_SIZE:
        bgr = cv2.resize(bgr, (ROI_SIZE, ROI_SIZE), interpolation=cv2.INTER_AREA)
    return bgr


def purple_mask(roi_bgr: np.ndarray) -> np.ndarray:
    """Boolean purple mask on BGR uint8, using the v2 explicit thresholds."""
    if roi_bgr is None or not isinstance(roi_bgr, np.ndarray):
        raise TypeError("roi_bgr must be a numpy array")
    if roi_bgr.ndim != 3 or roi_bgr.shape[2] < 3:
        raise ValueError(f"roi_bgr must be HxWx3+, got shape {getattr(roi_bgr, 'shape', None)}")
    hsv = cv2.cvtColor(roi_bgr[:, :, :3], cv2.COLOR_BGR2HSV)
    h, s, v = cv2.split(hsv)
    return ((h >= PURPLE_H_MIN) & (h <= PURPLE_H_MAX) &
            (s >= PURPLE_S_MIN) & (v >= PURPLE_V_MIN))


def white_mask(hsv: np.ndarray) -> np.ndarray:
    h, s, v = cv2.split(hsv)
    return (s <= WHITE_S_MAX) & (v >= WHITE_V_MIN)


def gold_mask(hsv: np.ndarray) -> np.ndarray:
    h, s, v = cv2.split(hsv)
    return (v >= GOLD_V_MIN) & (
        (s <= GOLD_S_MAX) | ((h >= GOLD_H_MIN) & (h <= GOLD_H_MAX) & (s >= GOLD_S_MIN))
    )


def to_channels(roi_bgr: np.ndarray) -> np.ndarray:
    """Return float32 (10, 128, 128) channels for one BGR ROI."""
    bgr = _as_uint8_bgr(roi_bgr)
    hsv = cv2.cvtColor(bgr, cv2.COLOR_BGR2HSV)
    h, s, v = cv2.split(hsv)

    rgb = bgr[:, :, ::-1].astype(np.float32) / 255.0
    rgb = np.transpose(rgb, (2, 0, 1))

    hsv_norm = np.stack((
        h.astype(np.float32) / 180.0,
        s.astype(np.float32) / 255.0,
        v.astype(np.float32) / 255.0,
    ), axis=0)

    masks = np.stack((
        ((h >= PURPLE_H_MIN) & (h <= PURPLE_H_MAX) &
         (s >= PURPLE_S_MIN) & (v >= PURPLE_V_MIN)),
        white_mask(hsv),
        gold_mask(hsv),
    ), axis=0).astype(np.float32)

    gray = cv2.cvtColor(bgr, cv2.COLOR_BGR2GRAY)
    edges = (cv2.Canny(gray, CANNY_LOW, CANNY_HIGH) > 0).astype(np.float32)[None, ...]

    out = np.concatenate((rgb, hsv_norm, masks, edges), axis=0).astype(np.float32)
    if out.shape != (10, ROI_SIZE, ROI_SIZE):
        raise RuntimeError(f"channel stack has unexpected shape {out.shape}")
    return out


__all__ = ["ROI_SIZE", "CHANNEL_NAMES", "to_channels"]