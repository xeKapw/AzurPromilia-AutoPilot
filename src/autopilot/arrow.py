"""小地图角色箭头朝向：金色软掩膜 + 极坐标模板圆周相关（方案 B 感知层）。

做法（与现行轮廓/剪影模板库完全不同）：
1. HSV 软隶属度提取金色填充（连续权重，不做硬阈值二值化）。
2. 4× 上采样后，在圆心窗口内找"中心金色质量最大"的连通域；若与金色地形粘连，
   逐级腐蚀切断细桥再按原掩膜重建，直到面积回到合理范围。
3. 以连通域的软质心为极点做极坐标展开（行 = 角度，列 = 半径），与高分辨率
   精灵（``assets/map/arrow_sprite_*.png``，朝北）渲染出的参考做沿角度轴的
   FFT 圆周互相关，抛物线插值到亚度级。
4. 门控：归一化相关峰 ``score``、与 ±30° 外次峰的差 ``margin``、面积比。

质心随形状一起旋转，所以无需知道游戏里箭头的真实旋转中心。实测见
``docs/AUTOPILOT_SCHEME_B.md``：合成旋转 600 帧通过门控 485 帧，p50≈1.0°、p99≈4.2°
（偶发的大角度错读留给估计器门控）；2026-11-05 实机两条航线共 3174 帧，通过率随地形
在 47%～82% 之间，直飞稳态下与 SIFT 航迹角差 p50≈2°、p90≈6～7°（含参照自身噪声）。
"""

from __future__ import annotations

import math
from dataclasses import dataclass, field
from pathlib import Path

import cv2
import numpy as np

from .geometry import crop_minimap

_ASSET_DIR = Path(__file__).resolve().parents[2] / "assets" / "map"
SPRITE_BGR = "arrow_sprite_bgr.png"
SPRITE_ALPHA = "arrow_sprite_alpha.png"

ROI_HALF = 16           # 1080p 下 33×33 ROI
UPSAMPLE = 4
N_ANGLE = 360
N_RADIUS = 56
R_MAX = 14.0            # 极坐标最大半径（1080p 像素）
WINDOW_R = 13.0         # 只看圆心附近，屏蔽远处金色地物
INNER_R = 5.0           # 连通域选择：在此半径内的金色质量
REFERENCE_SCALES = (0.46,)  # 精灵 → 1080p 小地图箭头的缩放（实测 0.46）
# 不用多尺度参考：实机帧上换参考尺度会带来 ~4° 的系统偏差（箭头白边/阴影与精灵不完全一致），
# 非 1080p 帧已先重采样到 1080p 尺度，单一尺度足够。
CENTER_TOLERANCE = 4.0  # 软质心离 ROI 圆心的最大距离（1080p 像素）
SCORE_MIN = 0.80
MARGIN_MIN = 0.05
AREA_RATIO = (0.55, 1.6)
RIVAL_EXCLUSION_DEG = 30


def _read_image(path: Path, flags) -> np.ndarray | None:
    """中文路径安全读取。"""
    try:
        data = np.fromfile(str(path), dtype=np.uint8)
    except OSError:
        return None
    if data.size == 0:
        return None
    return cv2.imdecode(data, flags)


def gold_membership(bgr: np.ndarray) -> np.ndarray:
    """金色软隶属度 [0,1]：色相 ~[13,41]、饱和度 >~75、亮度 >~145 时接近 1。"""
    hsv = cv2.cvtColor(bgr, cv2.COLOR_BGR2HSV).astype(np.float32)
    h, s, v = hsv[..., 0], hsv[..., 1], hsv[..., 2]
    hue = np.clip(np.minimum(h - 9.0, 45.0 - h) / 4.0, 0.0, 1.0)
    return hue * np.clip((s - 55.0) / 40.0, 0.0, 1.0) * np.clip((v - 125.0) / 40.0, 0.0, 1.0)


@dataclass(frozen=True)
class ArrowReading:
    """一次读数。被拒时 ``heading`` 为 None，但诊断字段照常填写。"""

    heading: float | None
    score: float = 0.0
    margin: float = 0.0
    area: float = 0.0
    area_ratio: float = 0.0
    centroid: tuple[float, float] | None = None  # ROI 1080p 像素
    rival_heading: float | None = None
    raw_heading: float | None = None             # 未经门控的最佳角度
    scale: float | None = None
    sigma_deg: float = 180.0
    reason: str = ""

    @property
    def accepted(self) -> bool:
        return self.heading is not None and math.isfinite(self.heading)

    def to_dict(self) -> dict:
        # 固定字段投影，不展开图像或内部参考；无效数值只能以 null 留作诊断。
        def number(value, digits=None):
            if value is None:
                return None
            value = float(value)
            if not math.isfinite(value):
                return None
            return value if digits is None else round(value, digits)

        return dict(heading=number(self.heading), score=number(self.score, 4),
                    margin=number(self.margin, 4), area=number(self.area, 1),
                    area_ratio=number(self.area_ratio, 3), raw_heading=number(self.raw_heading, 2),
                    rival_heading=number(self.rival_heading, 1), scale=number(self.scale),
                    sigma_deg=number(self.sigma_deg, 2), reason=self.reason)


@dataclass
class _Reference:
    scale: float
    polar: np.ndarray       # 已去均值
    spectrum: np.ndarray    # rfft(axis=0)
    norm: float
    area: float


@dataclass
class ArrowReader:
    """线程不安全（复用缓冲区）；每个线程各建一个实例。"""

    asset_dir: Path = _ASSET_DIR
    scales: tuple[float, ...] = REFERENCE_SCALES
    score_min: float = SCORE_MIN
    margin_min: float = MARGIN_MIN
    area_ratio: tuple[float, float] = AREA_RATIO
    _refs: list = field(default_factory=list, init=False, repr=False)
    _grid: tuple = field(default=None, init=False, repr=False)

    def __post_init__(self):
        bgr = _read_image(Path(self.asset_dir) / SPRITE_BGR, cv2.IMREAD_COLOR)
        alpha = _read_image(Path(self.asset_dir) / SPRITE_ALPHA, cv2.IMREAD_GRAYSCALE)
        if bgr is None or alpha is None or bgr.shape[:2] != alpha.shape:
            raise FileNotFoundError("箭头精灵素材缺失：assets/map/arrow_sprite_bgr.png / _alpha.png")
        self._sprite = bgr.astype(np.float32)
        self._alpha = alpha.astype(np.float32) / 255.0
        side = 2 * ROI_HALF + 1
        n = side * UPSAMPLE
        ys, xs = np.mgrid[:n, :n].astype(np.float32)
        c = n / 2.0
        dist = np.hypot(xs - c, ys - c)
        r = (np.arange(N_RADIUS, dtype=np.float32) + 0.5) / N_RADIUS * R_MAX
        self._grid = (xs, ys, (dist <= WINDOW_R * UPSAMPLE), (dist <= INNER_R * UPSAMPLE),
                      np.sqrt(r)[None, :])
        for s in self.scales:
            composite = self.render(90.0, s)
            iso = self._isolate(composite, area_max=float("inf"))
            if iso is None:
                raise RuntimeError(f"箭头参考渲染失败（scale={s}）")
            weight, centroid, area = iso
            p = self._polar(weight, centroid)
            p = p - p.mean()
            self._refs.append(_Reference(s, p, np.fft.rfft(p, axis=0), float(np.linalg.norm(p)), area))

    # ── 渲染（也供测试/仿真使用）──

    def render(self, world_deg: float, scale: float, *, dx: float = 0.0, dy: float = 0.0,
               background=(90, 150, 110), side: int = 2 * ROI_HALF + 1, return_alpha: bool = False):
        """把朝北精灵旋转到 ``world_deg`` 并按面积缩小，贴到纯色背景（或返回预乘色+alpha）。"""
        h, w = self._alpha.shape
        k = 8
        m = cv2.getRotationMatrix2D(((w - 1) / 2.0, (h - 1) / 2.0), world_deg - 90.0, scale * k)
        big = side * k
        m[0, 2] += big / 2.0 - (w - 1) / 2.0 + dx * k
        m[1, 2] += big / 2.0 - (h - 1) / 2.0 + dy * k
        col = cv2.warpAffine(self._sprite * self._alpha[..., None], m, (big, big), flags=cv2.INTER_LINEAR)
        al = cv2.warpAffine(self._alpha, m, (big, big), flags=cv2.INTER_LINEAR)
        col = cv2.resize(col, (side, side), interpolation=cv2.INTER_AREA)
        al = cv2.resize(al, (side, side), interpolation=cv2.INTER_AREA)
        if return_alpha:
            return col, al
        bg = np.empty((side, side, 3), np.float32)
        bg[:] = background
        return np.clip(col + bg * (1.0 - al[..., None]), 0, 255).astype(np.uint8)

    # ── 主入口 ──

    def read_frame(self, frame: np.ndarray) -> ArrowReading:
        roi = crop_minimap(frame, ROI_HALF)
        if roi is None:
            return ArrowReading(None, reason="frame_invalid")
        return self.read_roi(roi.image)

    def read_roi(self, roi: np.ndarray) -> ArrowReading:
        side = 2 * ROI_HALF + 1
        if roi is None or roi.shape[:2] != (side, side):
            return ArrowReading(None, reason="roi_shape")
        area_max = self.area_ratio[1] * max(ref.area for ref in self._refs)
        iso = self._isolate(roi, area_max=area_max)
        if iso is None:
            return ArrowReading(None, reason="no_gold_component")
        weight, centroid, area = iso
        query = self._polar(weight, centroid)
        query = query - query.mean()
        qnorm = float(np.linalg.norm(query))
        if qnorm <= 1e-9:
            return ArrowReading(None, reason="empty_polar")
        qspec = np.conj(np.fft.rfft(query, axis=0))
        best = None
        for ref in self._refs:
            cc = np.fft.irfft((qspec * ref.spectrum).sum(axis=1), N_ANGLE) / (qnorm * ref.norm + 1e-9)
            k = int(np.argmax(cc))
            if best is None or cc[k] > best[1][best[0]]:
                best = (k, cc, ref)
        k, cc, ref = best
        a, b, c = cc[(k - 1) % N_ANGLE], cc[k], cc[(k + 1) % N_ANGLE]
        den = a - 2.0 * b + c
        offset = 0.5 * (a - c) / den if abs(den) > 1e-12 else 0.0
        shift = (k + max(-0.5, min(0.5, offset))) * 360.0 / N_ANGLE
        mask = np.ones(N_ANGLE, bool)
        mask[[(k + j) % N_ANGLE for j in range(-RIVAL_EXCLUSION_DEG, RIVAL_EXCLUSION_DEG + 1)]] = False
        k2 = int(np.argmax(np.where(mask, cc, -np.inf)))
        score = float(b)
        margin = float(b - cc[k2])
        # NumPy 2 的 FFT 插值仍为 float32；只在读出边界转型，不改角度运算。
        heading = float((90.0 + shift) % 360.0)
        rival = (90.0 + k2 * 360.0 / N_ANGLE) % 360.0
        ratio = area / ref.area if ref.area > 0 else 0.0
        centroid_px = (centroid[0] / UPSAMPLE, centroid[1] / UPSAMPLE)
        reason = ""
        off_center = math.hypot(centroid_px[0] - (ROI_HALF + 0.5), centroid_px[1] - ROI_HALF)
        if off_center > CENTER_TOLERANCE:
            reason = "off_center"
        elif score < self.score_min:
            reason = "score"
        elif margin < self.margin_min:
            reason = "margin"
        elif not self.area_ratio[0] <= ratio <= self.area_ratio[1]:
            reason = "area"
        sigma = 1.5 + 25.0 * max(0.0, 0.92 - score) + 20.0 * max(0.0, 0.1 - margin)
        if not math.isfinite(heading):
            heading = None
            reason = reason or "nonfinite_heading"
        return ArrowReading(None if reason else heading, score=score, margin=margin, area=area,
                            area_ratio=ratio, centroid=centroid_px, rival_heading=rival,
                            raw_heading=heading, scale=ref.scale, sigma_deg=sigma, reason=reason)

    # ── 内部 ──

    def _isolate(self, roi, *, area_max):
        xs, ys, window, inner, _ = self._grid
        soft = cv2.resize(gold_membership(roi), None, fx=UPSAMPLE, fy=UPSAMPLE,
                          interpolation=cv2.INTER_LINEAR)
        if soft.shape != window.shape:
            return None
        soft = soft * window
        base = (soft >= 0.45).astype(np.uint8)
        base = cv2.morphologyEx(base, cv2.MORPH_CLOSE, np.ones((3, 3), np.uint8))
        limit = area_max * UPSAMPLE * UPSAMPLE
        comp = None
        for erode in range(0, 5):
            kernel = np.ones((2 * erode + 1, 2 * erode + 1), np.uint8)
            mask = base if erode == 0 else cv2.erode(base, kernel)
            n, labels = cv2.connectedComponents(mask)
            if n < 2:
                break
            mass = np.bincount(labels[inner].ravel(), weights=soft[inner].ravel(), minlength=n)
            mass[0] = 0.0
            pick = int(np.argmax(mass))
            if mass[pick] <= 0:
                break
            cand = (labels == pick).astype(np.uint8)
            if erode:
                cand = cv2.dilate(cand, kernel) & base
            comp = cand
            if cand.sum() <= limit:
                break
        if comp is None:
            return None
        area = float(comp.sum()) / (UPSAMPLE * UPSAMPLE)
        weight = soft * cv2.dilate(comp, np.ones((3, 3), np.uint8))
        total = float(weight.sum())
        if total <= 0:
            return None
        centroid = (float((xs * weight).sum() / total), float((ys * weight).sum() / total))
        return weight, centroid, area

    def _polar(self, weight, centroid):
        sqrt_r = self._grid[4]
        p = cv2.warpPolar(weight.astype(np.float32), (N_RADIUS, N_ANGLE), centroid, R_MAX * UPSAMPLE,
                          cv2.WARP_POLAR_LINEAR + cv2.INTER_LINEAR + cv2.WARP_FILL_OUTLIERS)
        return p * sqrt_r


__all__ = ["ArrowReader", "ArrowReading", "gold_membership", "REFERENCE_SCALES", "ROI_HALF"]
