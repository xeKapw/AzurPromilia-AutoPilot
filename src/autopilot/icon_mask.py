"""SIFT 查询 ROI 的图标遮挡掩膜；只依赖 OpenCV/NumPy，不加载旧 matcher。"""

from __future__ import annotations

import cv2
import numpy as np

# 与 src/image/minimap_local.py 的阈值一致，独立镜像以免引入任务框架。
WHITE_ICON_MAX_SATURATION = 50
WHITE_ICON_MIN_VALUE = 205

# 工程假设：crop_minimap 已归一到 1080p 尺度，白色兔头/帐篷的单个
# 连通笔画占 3~512 像素、宽高均在 2~32px；这不是经过全地图标定的分类器。
# 面积上限保留大片亮地形，尺寸上限保留细长海岸；相连的多个图标可能被保留。
# 在完整 ROI 上量尺寸，不能先裁环把大片地形切成貌似图标的小组件。
WHITE_ICON_MIN_AREA = 3
WHITE_ICON_MAX_AREA = 512
WHITE_ICON_MIN_SIZE = 2
WHITE_ICON_MAX_SIZE = 32


def build_icon_query_mask(image: np.ndarray, ring: np.ndarray) -> np.ndarray:
    """返回同帧 BGR ROI 与固定环相交后的 uint8 掩膜（255 = 可提特征）。

    尺寸必须严格一致，不缩放/广播掩膜，不修改输入；颜色分割在灰度/CLAHE 前做。
    金/蓝/红沿旧 HSV 区间，白色只取图标尺度组件，膨胀沿用旧 9×9 椭圆核。
    环外候选不会膨胀进环内；最终也不会重新开放中心或外圈。
    """
    if (not isinstance(image, np.ndarray) or image.ndim != 3
            or image.shape[2] != 3 or image.dtype != np.uint8):
        raise ValueError("图标掩膜需要 uint8 BGR ROI")
    if (not isinstance(ring, np.ndarray) or ring.ndim != 2 or ring.dtype != np.uint8
            or ring.shape != image.shape[:2] or not ring.size):
        raise ValueError("图标掩膜与同帧 ROI 尺寸必须严格一致，且为非空 uint8 单通道")

    hsv = cv2.cvtColor(image, cv2.COLOR_BGR2HSV)
    h, s, v = hsv[:, :, 0], hsv[:, :, 1], hsv[:, :, 2]
    golden = (h >= 15) & (h <= 35) & (s >= 150) & (v >= 200)
    blue = (h >= 88) & (h <= 135) & (s >= 120) & (v >= 120)
    red = ((h <= 10) | (h >= 170)) & (s >= 140) & (v >= 150)
    white = (s <= WHITE_ICON_MAX_SATURATION) & (v >= WHITE_ICON_MIN_VALUE)
    _, labels, stats, _ = cv2.connectedComponentsWithStats(white.astype(np.uint8), connectivity=8)
    area = stats[:, cv2.CC_STAT_AREA]
    width, height = stats[:, cv2.CC_STAT_WIDTH], stats[:, cv2.CC_STAT_HEIGHT]
    icon_component = ((area >= WHITE_ICON_MIN_AREA) & (area <= WHITE_ICON_MAX_AREA)
                      & (width >= WHITE_ICON_MIN_SIZE) & (width <= WHITE_ICON_MAX_SIZE)
                      & (height >= WHITE_ICON_MIN_SIZE) & (height <= WHITE_ICON_MAX_SIZE))
    icon_component[0] = False  # 背景标签永不当作图标。
    white_icons = icon_component[labels]
    dynamic = ((golden | blue | red | white_icons) & (ring > 0)).astype(np.uint8) * 255
    kernel = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (9, 9))
    dynamic = cv2.dilate(dynamic, kernel)
    return cv2.bitwise_and(ring, cv2.bitwise_not(dynamic))
