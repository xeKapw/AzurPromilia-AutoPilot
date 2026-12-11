"""独立于 3D 浮标模型（world_buoy_cnn）的战斗目标 CNN 采集与推理模块。

专门覆盖三类战斗视觉候选：
- hp_bar / hp_bar_low：敌方红血条（含 <15% 丝血）
- lockon_star：锁定米字星
- kibo_ring：蓝色奇波环（奇波位置引导）
"""

from __future__ import annotations

import threading
import time
from pathlib import Path
from typing import Any, Sequence

import cv2

DATASET_SUBDIR = "combat_target_cnn_dataset"
CATEGORIES = ("hp_bar", "hp_bar_low", "lockon_star", "kibo_ring", "bg_noise")

_LOCK = threading.Lock()
_LAST_SAVE_T: dict[str, float] = {}
_SAVE_COUNTS: dict[str, int] = {}

_MIN_INTERVAL_S: dict[str, float] = {
    "hp_bar": 0.45,
    "hp_bar_low": 0.25,
    "lockon_star": 0.45,
    "kibo_ring": 0.60,
}
_MAX_PER_CATEGORY = 600


def get_dataset_dir(storage_root: str | Path) -> Path:
    root = Path(storage_root) / "special_kibo_outputs" / DATASET_SUBDIR
    for sub in CATEGORIES:
        (root / sub).mkdir(parents=True, exist_ok=True)
    return root


def reset_collection_session() -> None:
    with _LOCK:
        _LAST_SAVE_T.clear()
        _SAVE_COUNTS.clear()


def get_collection_stats() -> dict[str, int]:
    with _LOCK:
        return dict(_SAVE_COUNTS)


def _crop_with_pad(frame, bbox: tuple[int, int, int, int], *, kind: str):
    fh, fw = frame.shape[:2]
    bx, by, bw, bh = (int(bbox[0]), int(bbox[1]), max(1, int(bbox[2])), max(1, int(bbox[3])))
    cx = bx + bw // 2
    cy = by + bh // 2
    if kind == "lockon_star":
        # 紧贴米字星本身（约 64×64），减少背景与周遭文字干扰
        half = max(28, min(36, int(max(bw, bh) * 0.70)))
        x0, y0 = max(0, cx - half), max(0, cy - half)
        x1, y1 = min(fw, cx + half), min(fh, cy + half)
    elif kind == "kibo_ring":
        # 紧贴蓝色奇波圆环本体（约 56×56~64×64），避免带出旁边的等级和奇波名称噪音
        half = max(26, min(34, int(max(bw, bh) * 0.65)))
        x0, y0 = max(0, cx - half), max(0, cy - half)
        x1, y1 = min(fw, cx + half), min(fh, cy + half)
    else:
        # 血条（含丝血）：纵向严控留白（总高约 24~32px），彻底切掉上方属性圆标、等级与 ELITE 字样噪音
        pad_x = max(12, int(bw * 0.12))
        pad_y = max(6, int(bh * 0.70))
        half_w = max(36, bw // 2 + pad_x)
        half_h = max(12, min(16, bh // 2 + pad_y))
        x0, y0 = max(0, cx - half_w), max(0, cy - half_h)
        x1, y1 = min(fw, cx + half_w), min(fh, cy + half_h)
    if (x1 - x0) < 16 or (y1 - y0) < 12:
        return None
    return frame[y0:y1, x0:x1]


def _save_one(root: Path, cat: str, crop, tag: str) -> bool:
    if crop is None or getattr(crop, "size", 0) == 0:
        return False
    now = time.perf_counter()
    with _LOCK:
        cnt = _SAVE_COUNTS.get(cat, 0)
        if cnt >= _MAX_PER_CATEGORY:
            return False
        if (now - _LAST_SAVE_T.get(cat, 0.0)) < _MIN_INTERVAL_S.get(cat, 0.45):
            return False
        _LAST_SAVE_T[cat] = now
        _SAVE_COUNTS[cat] = cnt + 1
        seq = cnt + 1
    ts = time.strftime("%Y%m%d_%H%M%S")
    out_path = root / cat / f"{ts}_{tag}_{seq:04d}.jpg"
    try:
        ok, buf = cv2.imencode(".jpg", crop, [int(cv2.IMWRITE_JPEG_QUALITY), 92])
        if ok:
            buf.tofile(str(out_path))
            return True
    except Exception:
        pass
    return False


def collect_combat_target_crops(
    frame,
    *,
    storage_root: str | Path,
    hp_bars: Sequence[Any] = (),
    lock_stars: Sequence[Any] = (),
    kibo_rings: Sequence[Any] = (),
) -> None:
    """将血条（区分常规与 <15% 丝血）、锁定米字星、蓝色奇波环候选框切片保存到独立数据集目录。"""
    if frame is None or getattr(frame, "ndim", 0) != 3:
        return
    if not hp_bars and not lock_stars and not kibo_rings:
        return
    try:
        root = get_dataset_dir(storage_root)
    except Exception:
        return

    for b in hp_bars[:3]:
        bbox = getattr(b, "bbox", None)
        if not bbox:
            continue
        ratio = float(getattr(b, "hp_ratio", 0.0))
        tw = int(getattr(b, "total_width", 0) or 0)
        cat = "hp_bar_low" if ratio < 0.15 else "hp_bar"
        crop = _crop_with_pad(frame, bbox, kind=cat)
        tag = f"{'hplow' if cat == 'hp_bar_low' else 'hp'}_r{int(round(ratio * 100)):03d}_w{tw:03d}"
        if _save_one(root, cat, crop, tag):
            break

    for s in lock_stars[:2]:
        bbox = getattr(s, "bbox", None)
        if not bbox:
            continue
        crop = _crop_with_pad(frame, bbox, kind="lockon_star")
        if _save_one(root, "lockon_star", crop, "star"):
            break

    for p in kibo_rings[:3]:
        bbox = getattr(p, "bbox", None)
        if not bbox:
            continue
        sc = float(getattr(p, "score", 0.0))
        crop = _crop_with_pad(frame, bbox, kind="kibo_ring")
        tag = f"ring_s{int(round(sc * 100)):03d}"
        if _save_one(root, "kibo_ring", crop, tag):
            break
