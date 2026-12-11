"""Runtime port of the fixed 16-d contour/colour descriptor for the v2 CNN.

This is a behaviour-preserving port of ``D:/APAP-cnn-datasets/work/features.py``
(offline trainer).  The feature order, formulas and clamps must never change
without retraining the model.

Feature order (fixed, float32, shape (16,)):
     0  contour_area_ratio    largest external contour area / (128*128)
     1  perimeter_ratio       contour perimeter / (4*128)
     2  circularity           4*pi*area / perimeter^2, clipped to [0, 1]
     3  solidity              contour area / convex-hull area, clipped [0, 1]
     4  bbox_fill_ratio       contour area / bounding-rect area
     5  aspect_ratio          bounding-rect width / height
     6  hole_count_norm       number of child holes / 4
     7  hole_area_ratio       total child-hole area / largest contour area
     8  purple_pixel_ratio    mean of the purple mask over the whole ROI
     9  white_pixel_ratio     mean of the white mask over the whole ROI
    10  gold_pixel_ratio      mean of the gold mask over the whole ROI
    11  edge_density          mean of the Canny channel over the whole ROI
    12  mean_hue              mean H / 180 over the whole ROI
    13  mean_saturation       mean S / 255 over the whole ROI
    14  mean_value            mean V / 255 over the whole ROI
    15  center_purple_ratio   purple-mask mean over the centre 40x40 box
                              (rows/cols 44:84)

The contour is the largest external contour of the union of the purple, white
and gold masks after a 3x3 morphological close.  When that union contains no
contour at all the descriptor is the all-zero vector (16 zeros); every value is
guaranteed finite.  Only numpy and OpenCV are used.
"""
from __future__ import annotations

import cv2
import numpy as np

from .roi_channels import ROI_SIZE, to_channels

FEATURE_DIM = 16
FEATURE_NAMES = (
    "contour_area_ratio",
    "perimeter_ratio",
    "circularity",
    "solidity",
    "bbox_fill_ratio",
    "aspect_ratio",
    "hole_count_norm",
    "hole_area_ratio",
    "purple_pixel_ratio",
    "white_pixel_ratio",
    "gold_pixel_ratio",
    "edge_density",
    "mean_hue",
    "mean_saturation",
    "mean_value",
    "center_purple_ratio",
)

_FEATURES_VERSION = "roi128-descriptor-v1"
_CENTER_BOX = (44, 84)  # 40x40 around pixel centre 63.5


def _empty_features() -> np.ndarray:
    return np.zeros(FEATURE_DIM, dtype=np.float32)


def _colours_and_edges(channels: np.ndarray) -> tuple[float, ...]:
    purple = channels[6]
    white = channels[7]
    gold = channels[8]
    canny = channels[9]
    hsv = channels[3:6]
    lo, hi = _CENTER_BOX
    return (
        float(purple.mean()),
        float(white.mean()),
        float(gold.mean()),
        float(canny.mean()),
        float(hsv[0].mean()),
        float(hsv[1].mean()),
        float(hsv[2].mean()),
        float(purple[lo:hi, lo:hi].mean()),
    )


def describe_roi(roi_bgr: np.ndarray, channels: np.ndarray | None = None) -> np.ndarray:
    """Return the fixed 16-dim descriptor for one BGR ROI.

    ``channels`` may be supplied when the caller already computed the
    10x128x128 stack with ``roi_channels.to_channels`` to avoid recomputation.
    """
    if channels is None:
        channels = to_channels(roi_bgr)
    channels = np.asarray(channels, dtype=np.float32)
    if channels.shape != (10, ROI_SIZE, ROI_SIZE):
        raise ValueError(f"channels must be (10, {ROI_SIZE}, {ROI_SIZE}), got {channels.shape}")

    colours = _colours_and_edges(channels)

    mask = np.maximum.reduce((channels[6], channels[7], channels[8])) > 0.5
    mask_u8 = mask.astype(np.uint8)
    mask_u8 = cv2.morphologyEx(mask_u8, cv2.MORPH_CLOSE, np.ones((3, 3), np.uint8))

    contours, hierarchy = cv2.findContours(mask_u8, cv2.RETR_CCOMP, cv2.CHAIN_APPROX_SIMPLE)
    if not contours or hierarchy is None:
        return _empty_features()

    hierarchy = hierarchy[0]
    outer = [
        (int(i), cv2.contourArea(c))
        for i, c in enumerate(contours)
        if hierarchy[i][3] == -1 and len(c) >= 3
    ]
    if not outer:
        return _empty_features()
    best_i, best_area = max(outer, key=lambda item: item[1])
    if best_area <= 0.0:
        return _empty_features()
    contour = contours[best_i]

    area = float(best_area)
    perimeter = float(cv2.arcLength(contour, True))
    hull_area = float(cv2.contourArea(cv2.convexHull(contour)))
    x, y, w, h = cv2.boundingRect(contour)
    bbox_area = float(w * h)

    circularity = 0.0
    if perimeter > 0.0:
        circularity = min(1.0, max(0.0, 4.0 * np.pi * area / (perimeter * perimeter)))
    solidity = 0.0
    if hull_area > 0.0:
        solidity = min(1.0, max(0.0, area / hull_area))
    bbox_fill = 0.0
    if bbox_area > 0.0:
        bbox_fill = min(1.0, max(0.0, area / bbox_area))
    aspect = float(w) / float(max(h, 1))

    hole_count = 0
    hole_area = 0.0
    for i, c in enumerate(contours):
        if hierarchy[i][3] == best_i:
            hole_count += 1
            hole_area += float(max(0.0, cv2.contourArea(c)))
    hole_area_ratio = min(1.0, max(0.0, hole_area / area)) if area > 0.0 else 0.0

    img_area = float(ROI_SIZE * ROI_SIZE)
    (
        purple_ratio,
        white_ratio,
        gold_ratio,
        edge_density,
        mean_h,
        mean_s,
        mean_v,
        center_purple_ratio,
    ) = colours

    out = np.array(
        (
            area / img_area,
            perimeter / (4.0 * ROI_SIZE),
            circularity,
            solidity,
            bbox_fill,
            aspect,
            hole_count / 4.0,
            hole_area_ratio,
            purple_ratio,
            white_ratio,
            gold_ratio,
            edge_density,
            mean_h,
            mean_s,
            mean_v,
            center_purple_ratio,
        ),
        dtype=np.float32,
    )
    out = np.nan_to_num(out, nan=0.0, posinf=0.0, neginf=0.0)
    return np.ascontiguousarray(out, dtype=np.float32)


__all__ = ["FEATURE_DIM", "FEATURE_NAMES", "describe_roi"]