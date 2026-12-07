"""视觉索敌与战斗血条追踪（零 OCR 亚毫秒级定位 + 可选极小 ROI 微 OCR 名字筛选）。

基于 1080p 实机头顶 UI 标定：
1. 未进战奇波头顶：右侧高亮青蓝圆环（HSV H∈[92,106], S≥145, V≥160，近处 63×63px，远处可小至 16~22px）
   + 环内白色缺口卡片模板匹配（圆形掩膜 TM_CCOEFF_NORMED，远处 22px 实测 0.825）；
2. 进战敌方血条：高亮珊瑚红水平长条（H∈[0,9]∪[171,180]）+ 下方紧贴细白破防条，
   同时输出血条中心坐标与剩余血量比例（红条宽度 / 破防条总宽）；
3. 若指定目标物种名，仅在命中青蓝环后裁出其左下方极小文字框做 2× 放大微 OCR。
"""
from __future__ import annotations

from dataclasses import dataclass
import math
from pathlib import Path
import sys
import cv2
import numpy as np


_RING_TMPL_CACHE: tuple[np.ndarray, np.ndarray] | None = None


@dataclass(frozen=True)
class NameplateHit:
    cx: float
    cy: float
    diameter: float
    score: float
    bbox: tuple[int, int, int, int]  # (x, y, w, h) in full frame


@dataclass(frozen=True)
class HpBarHit:
    cx: float
    cy: float
    width: int
    total_width: int
    hp_ratio: float
    bbox: tuple[int, int, int, int]  # (x, y, w, h) in full frame


def _load_ring_template() -> tuple[np.ndarray, np.ndarray] | None:
    global _RING_TMPL_CACHE
    if _RING_TMPL_CACHE is not None:
        return _RING_TMPL_CACHE
    candidates = [
        Path.cwd() / 'assets' / 'map' / 'kibo_nameplate_ring.png',
        Path(__file__).resolve().parents[2] / 'assets' / 'map' / 'kibo_nameplate_ring.png',
    ]
    meipass = getattr(sys, '_MEIPASS', None)
    if meipass:
        candidates.insert(0, Path(meipass) / 'assets' / 'map' / 'kibo_nameplate_ring.png')
    for p in candidates:
        if p.is_file():
            raw = cv2.imdecode(np.fromfile(str(p), dtype=np.uint8), cv2.IMREAD_UNCHANGED)
            if raw is not None and raw.ndim == 3 and raw.shape[2] == 4:
                bgr = raw[:, :, :3].copy()
                mask = (raw[:, :, 3] >= 128).astype(np.uint8) * 255
                _RING_TMPL_CACHE = (bgr, mask)
                return _RING_TMPL_CACHE
    return None


def _in_minimap_box(cx: float, cy: float, fw: int, fh: int) -> bool:
    """排除游戏四周固定 HUD 干扰区（左上小地图、右上功能键栏、右侧队伍栏、左下聊天区、底部角色血条、右下技能区），只保留有效战斗视野。"""
    if fw < 640 or fh < 360:
        return False
    # 左上角小地图
    if cx < fw * 0.145 and cy < fh * 0.235:
        return True
    # 右上角一排游戏功能按键
    if cx > fw * 0.650 and cy < fh * 0.110:
        return True
    # 右侧队伍头像与队友血条栏
    if cx > fw * 0.860 and cy < fh * 0.480:
        return True
    # 左下角聊天/系统提示区
    if cx < fw * 0.220 and cy > fh * 0.840:
        return True
    # 底部中央角色自身血条与体力条区
    if fw * 0.250 < cx < fw * 0.750 and cy > fh * 0.875:
        return True
    # 右下角技能键位与大招图标区
    if cx > fw * 0.780 and cy > fh * 0.800:
        return True
    return False


def detect_kibo_nameplates(
    frame: np.ndarray,
    *,
    roi: tuple[float, float, float, float] | None = None,
    min_score: float = 0.68,
    min_diameter: int = 16,
    max_diameter: int = 84,
) -> list[NameplateHit]:
    """检测画面中未进战奇波头顶的青蓝圆环名牌（高精通道，避免把蓝紫草地误判为圆环）。"""
    if frame is None or not isinstance(frame, np.ndarray) or frame.ndim != 3:
        return []
    tmpl_pair = _load_ring_template()
    if tmpl_pair is None:
        return []
    tmpl_bgr, tmpl_mask = tmpl_pair
    fh, fw = frame.shape[:2]
    if roi is not None and fw >= 640 and fh >= 360:
        x0 = max(0, int(round(fw * roi[0])))
        y0 = max(0, int(round(fh * roi[1])))
        x1 = min(fw, int(round(fw * roi[2])))
        y1 = min(fh, int(round(fh * roi[3])))
    else:
        # 默认全屏时直接裁掉底部纯 HUD 死区（左下角 + 角色血条 + 右下技能栏），减小整帧计算开销
        x0, y0, x1, y1 = 0, 0, fw, (int(round(fh * 0.88)) if fh >= 360 else fh)
    sub = frame[y0:y1, x0:x1]
    if sub.size == 0:
        return []

    hsv = cv2.cvtColor(sub, cv2.COLOR_BGR2HSV)
    cyan = cv2.inRange(hsv, (92, 145, 160), (106, 255, 255))
    kernel = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (3, 3))
    cnts, _ = cv2.findContours(cv2.morphologyEx(cyan, cv2.MORPH_CLOSE, kernel), cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)

    hits: list[NameplateHit] = []
    sh, sw = sub.shape[:2]
    for c in cnts:
        bx, by, bw, bh = cv2.boundingRect(c)
        d = max(bw, bh)
        if not (min_diameter <= d <= max_diameter):
            continue
        aspect = bw / max(1.0, float(bh))
        if not (0.74 <= aspect <= 1.35):
            continue
        pad = max(2, d // 8)
        px0 = max(0, bx - pad)
        py0 = max(0, by - pad)
        px1 = min(sw, bx + bw + pad)
        py1 = min(sh, by + bh + pad)
        patch = sub[py0:py1, px0:px1]
        if patch.shape[0] < d or patch.shape[1] < d:
            continue
        rt = cv2.resize(tmpl_bgr, (d, d), interpolation=cv2.INTER_AREA)
        rm = cv2.resize(tmpl_mask, (d, d), interpolation=cv2.INTER_NEAREST)
        res = cv2.matchTemplate(patch, rt, cv2.TM_CCOEFF_NORMED, mask=rm)
        _, mx, _, loc = cv2.minMaxLoc(res)
        if not np.isfinite(mx) or float(mx) < min_score:
            continue
        fx = x0 + px0 + loc[0]
        fy = y0 + py0 + loc[1]
        cx_new = fx + d * 0.5
        cy_new = fy + d * 0.5
        if _in_minimap_box(cx_new, cy_new, fw, fh):
            continue
        if any(abs(cx_new - h.cx) <= 14.0 and abs(cy_new - h.cy) <= 14.0 for h in hits):
            continue
        hits.append(NameplateHit(
            cx=cx_new,
            cy=cy_new,
            diameter=float(d),
            score=round(float(mx), 3),
            bbox=(int(fx), int(fy), int(d), int(d)),
        ))

    center_x = fw * 0.5
    hits.sort(key=lambda h: (abs(h.cx - center_x), -h.diameter, -h.score))
    return hits


def _has_empty_hp_trough_right(sub: np.ndarray, bx: int, by: int, bw: int, bh: int) -> int:
    """检查候选块右侧是否紧连一条暗灰低饱和的「空血条槽」（区分残血最后一点点血条 vs 锁定米字星）。
    返回检测到的空槽像素宽度（>=32 视为真实空血条槽，0 表示不是血条槽）。"""
    sh, sw = sub.shape[:2]
    tx0 = bx + bw + 1
    tx1 = min(sw, tx0 + 72)
    ty0 = max(0, by)
    ty1 = min(sh, by + max(3, min(14, bh)))
    if (tx1 - tx0) < 32 or (ty1 - ty0) < 3:
        return 0
    strip = sub[ty0:ty1, tx0:tx1]
    b_ch = strip[:, :, 0].astype(np.int16)
    g_ch = strip[:, :, 1].astype(np.int16)
    r_ch = strip[:, :, 2].astype(np.int16)
    vmax = np.maximum(np.maximum(b_ch, g_ch), r_ch)
    vmin = np.minimum(np.minimum(b_ch, g_ch), r_ch)
    # 血条空槽为深灰/暗黑低饱和水平条（V<=118 且 色彩极差<=35）
    dark_col = ((vmax <= 118) & ((vmax - vmin) <= 35)).mean(axis=0) >= 0.65
    # 统计从左端起的连续暗槽长度（允许 2px 容差）
    run = 0
    gaps = 0
    for ok in dark_col:
        if ok:
            run += 1
            gaps = 0
        else:
            gaps += 1
            if gaps > 2:
                break
    if run < 32:
        return 0
    # 槽体必须明显比正上方或正下方 3px 背景更暗（排除纯黑夜空/暗岩壁误判）
    trough_v = float(vmax[:, :run].mean())
    above_v = float(sub[max(0, ty0 - 4):max(1, ty0 - 1), tx0:tx0 + run].max(axis=2).mean()) if ty0 >= 4 else trough_v
    below_v = float(sub[min(sh - 1, ty1 + 1):min(sh, ty1 + 4), tx0:tx0 + run].max(axis=2).mean()) if ty1 + 4 <= sh else trough_v
    if max(above_v - trough_v, below_v - trough_v) < 18.0:
        return 0
    return int(run)


def detect_enemy_hp_bars(
    frame: np.ndarray,
    *,
    roi: tuple[float, float, float, float] | None = None,
) -> list[HpBarHit]:
    """检测进战后的敌方血条（基于实机粉红->正红垂直渐变特征：B≈G, 上半粉红 G≈155 -> 下半正红 G≈60），
    结合血条高度比例精确反推满血槽宽度与剩余血量比，彻底抗红光特效误报。"""
    if frame is None or not isinstance(frame, np.ndarray) or frame.ndim != 3:
        return []
    fh, fw = frame.shape[:2]
    if roi is not None and fw >= 640 and fh >= 360:
        x0 = max(0, int(round(fw * roi[0])))
        y0 = max(0, int(round(fh * roi[1])))
        x1 = min(fw, int(round(fw * roi[2])))
        y1 = min(fh, int(round(fh * roi[3])))
    else:
        # 默认全屏时直接裁掉底部纯 HUD 死区（左下角 + 角色血条 + 右下技能栏），减小整帧计算开销
        x0, y0, x1, y1 = 0, 0, fw, (int(round(fh * 0.88)) if fh >= 360 else fh)
    sub = frame[y0:y1, x0:x1]
    if sub.size == 0:
        return []

    sh, sw = sub.shape[:2]
    sb = sub[:, :, 0].astype(np.int16)
    sg = sub[:, :, 1].astype(np.int16)
    sr = sub[:, :, 2].astype(np.int16)
    # 实机粉红+正红血条通道（收紧宽度与渐变门槛，杜绝花草/红字/光点误判血条导致打空气）
    pr_mask = ((sr >= 182) & ((sr - sg) >= 52) & (np.abs(sb - sg) <= 24)).astype(np.uint8) * 255
    pr_mask = cv2.morphologyEx(pr_mask, cv2.MORPH_CLOSE, cv2.getStructuringElement(cv2.MORPH_RECT, (5, 1)))
    cnts, _ = cv2.findContours(pr_mask, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)

    rg_diff = sr - sg
    hits: list[HpBarHit] = []
    for c in cnts:
        bx, by, bw, bh = cv2.boundingRect(c)
        if not (3 <= bh <= 22):
            continue
        trough_w = 0
        if bw < 24:
            # 残血最后一点点（8~23px）：必须右侧紧连真实暗灰空血条槽才认，彻底杜绝花草误报同时稳抓残血条
            if bw < 8:
                continue
            trough_w = _has_empty_hp_trough_right(sub, bx, by, bw, bh)
            if trough_w < 32:
                continue
        else:
            aspect = bw / max(1.0, float(bh))
            if aspect < 2.8:
                continue
            fill = cv2.contourArea(c) / max(1.0, float(bw * bh))
            if fill < 0.58:
                continue
        # 1) 垂直粉红->正红渐变校验（残血带空槽时略放宽至 dG>=20, top_r>=185；独立血条维持 dG>=30, top_r>=200）
        band_h = max(1, bh // 3)
        top_g = float(sg[by:by + band_h, bx:bx + bw].mean())
        bot_g = float(sg[by + bh - band_h:by + bh, bx:bx + bw].mean())
        top_r = float(sr[by:by + band_h, bx:bx + bw].mean())
        min_dg = 20.0 if trough_w >= 32 else 30.0
        min_tr = 185.0 if trough_w >= 32 else 200.0
        if (top_g - bot_g) < min_dg or top_r < min_tr:
            continue
        # 2) 上下边缘锐度校验：血条内部红度显著高于正上方/正下方 2px 场景背景
        bar_rg = float(rg_diff[by:by + bh, bx:bx + bw].mean())
        edge_drops: list[float] = []
        if by >= 3:
            edge_drops.append(bar_rg - float(rg_diff[by - 3:by - 1, bx:bx + bw].mean()))
        if by + bh + 3 <= sh:
            edge_drops.append(bar_rg - float(rg_diff[by + bh + 1:by + bh + 3, bx:bx + bw].mean()))
        if edge_drops and max(edge_drops) < (20.0 if trough_w >= 32 else 26.0):
            continue

        fx = x0 + bx
        fy = y0 + by
        # 3) 按血条高度与标准槽长宽比反推完整血条槽宽（大血条 236×10 -> 23.6×bh，远距小血条 127×5 -> 25.4×bh，削去左右半圆帽约 4px）
        is_top_boss_bar = (
            fw >= 640 and fh >= 360
            and (0.28 * fw <= fx <= 0.65 * fw)
            and (0.04 * fh <= fy <= 0.14 * fh)
            and bw >= int(0.18 * fw)
            and bh >= 12
            and aspect >= 10.0
            and fill >= 0.70
        )
        if is_top_boss_bar:
            total_w = max(bw, int(round(0.30 * fw)))
        else:
            # 实机大血条 10px 高对应满槽 236px（净槽 228px），小血条 5px 高对应满槽 127px
            cap_trim = 8 if bh >= 8 else 2
            est_full = int(round(bh * (23.6 if bh >= 8 else 25.0))) - cap_trim
            total_w = max(bw, est_full)
        ratio = max(0.0, min(1.0, float(bw) / float(max(1, total_w))))
        h_cx = fx + total_w * 0.5
        h_cy = fy + bh * 0.5
        if _in_minimap_box(h_cx, h_cy, fw, fh):
            continue
        hits.append(HpBarHit(
            cx=h_cx,
            cy=h_cy,
            width=int(bw),
            total_width=int(total_w),
            hp_ratio=round(ratio, 3),
            bbox=(int(fx), int(fy), int(bw), int(bh)),
        ))
    center_x = fw * 0.5
    hits.sort(key=lambda h: (abs(h.cx - center_x), -h.total_width))
    return hits


def read_nameplate_species_ocr(frame: np.ndarray, hit: NameplateHit, ocr_engine) -> str:
    """按需极小 ROI 微 OCR：仅对青蓝环左下方名字区域做 2× 放大识别，单次 ~5-8ms。"""
    if frame is None or ocr_engine is None or hit.diameter < 18:
        return ''
    fh, fw = frame.shape[:2]
    d = hit.diameter
    x0 = max(0, int(round(hit.cx - 2.6 * d)))
    x1 = min(fw, int(round(hit.cx + 0.35 * d)))
    y0 = max(0, int(round(hit.cy + 0.45 * d)))
    y1 = min(fh, int(round(hit.cy + 1.45 * d)))
    if x1 - x0 < 16 or y1 - y0 < 10:
        return ''
    crop = frame[y0:y1, x0:x1]
    up = cv2.resize(crop, (crop.shape[1] * 2, crop.shape[0] * 2), interpolation=cv2.INTER_CUBIC)
    try:
        boxes = ocr_engine.ocr(up, box=None) or []
    except Exception:
        return ''
    parts = [str(getattr(b, 'name', '') or '').strip() for b in boxes if float(getattr(b, 'confidence', 0) or 0) >= 0.5]
    return ''.join(parts)


def detect_hostile_red_nameplates(
    frame: np.ndarray,
    *,
    roi: tuple[float, float, float, float] | None = None,
) -> list[NameplateHit]:
    """检测暗紫森林/雾效下中远距离敌对奇波头顶的红色 Lv/三角警示名牌 + 下方白色物种名。"""
    if frame is None or not isinstance(frame, np.ndarray) or frame.ndim != 3:
        return []
    fh, fw = frame.shape[:2]
    if roi is not None and fw >= 640 and fh >= 360:
        x0 = max(0, int(round(fw * roi[0])))
        y0 = max(0, int(round(fh * roi[1])))
        x1 = min(fw, int(round(fw * roi[2])))
        y1 = min(fh, int(round(fh * roi[3])))
    else:
        # 默认全屏时直接裁掉底部纯 HUD 死区（左下角 + 角色血条 + 右下技能栏），减小整帧计算开销
        x0, y0, x1, y1 = 0, 0, fw, (int(round(fh * 0.88)) if fh >= 360 else fh)
    sub = frame[y0:y1, x0:x1]
    if sub.size == 0:
        return []
    sb = sub[:, :, 0].astype(np.int16)
    sg = sub[:, :, 1].astype(np.int16)
    sr = sub[:, :, 2].astype(np.int16)
    # 红色警示/等级文字相对紫树/蓝雾/金宠具备显著的 R>B 且 R>G 优势
    rm = ((sr - sb >= 35) & (sr - sg >= 25) & (sr >= 115)).astype(np.uint8) * 255
    rm = cv2.morphologyEx(rm, cv2.MORPH_CLOSE, cv2.getStructuringElement(cv2.MORPH_RECT, (15, 3)))
    cnts, _ = cv2.findContours(rm, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
    if not cnts:
        return []
    sub_hsv = cv2.cvtColor(sub, cv2.COLOR_BGR2HSV)
    white = cv2.inRange(sub_hsv, (0, 0, 175), (180, 70, 255))
    sh, sw = sub.shape[:2]
    hits: list[NameplateHit] = []
    for c in cnts:
        bx, by, bw, bh = cv2.boundingRect(c)
        if not (18 <= bw <= 135 and 5 <= bh <= 22 and bw / max(1.0, float(bh)) >= 2.0):
            continue
        wy0, wy1 = min(sh, by + bh), min(sh, by + bh + 28)
        wx0, wx1 = max(0, bx - 6), min(sw, bx + bw + 32)
        if wy1 <= wy0 or wx1 <= wx0:
            continue
        w_cnt = int(np.count_nonzero(white[wy0:wy1, wx0:wx1]))
        if w_cnt < 14:
            continue
        fx = x0 + bx
        fy = y0 + by
        r_cx = fx + bw * 0.5
        r_cy = fy + bh * 0.5
        if _in_minimap_box(r_cx, r_cy, fw, fh):
            continue
        hits.append(NameplateHit(
            cx=r_cx,
            cy=r_cy,
            diameter=float(max(18.0, min(52.0, bw * 0.55))),
            score=round(min(1.0, w_cnt / 120.0), 3),
            bbox=(int(fx), int(fy), int(bw), int(bh + 18)),
        ))
    center_x = fw * 0.5
    hits.sort(key=lambda h: (abs(h.cx - center_x), -h.diameter))
    return hits


def detect_lockon_star(
    frame: np.ndarray,
    *,
    roi: tuple[float, float, float, float] | None = None,
) -> list[NameplateHit]:
    """检测鼠标中键自动索敌后的白色米字星 + 四象限红光晕锁定标记（<0.5ms，不受半透明和紫树干扰）。"""
    if frame is None or not isinstance(frame, np.ndarray) or frame.ndim != 3:
        return []
    fh, fw = frame.shape[:2]
    if roi is not None and fw >= 640 and fh >= 360:
        x0 = max(0, int(round(fw * roi[0])))
        y0 = max(0, int(round(fh * roi[1])))
        x1 = min(fw, int(round(fw * roi[2])))
        y1 = min(fh, int(round(fh * roi[3])))
    else:
        # 默认全屏时直接裁掉底部纯 HUD 死区（左下角 + 角色血条 + 右下技能栏），减小整帧计算开销
        x0, y0, x1, y1 = 0, 0, fw, (int(round(fh * 0.88)) if fh >= 360 else fh)
    sub = frame[y0:y1, x0:x1]
    if sub.size == 0:
        return []
    sh, sw = sub.shape[:2]
    white = ((sub[:, :, 0] >= 240) & (sub[:, :, 1] >= 240) & (sub[:, :, 2] >= 245)).astype(np.uint8) * 255
    n, _, st, cen = cv2.connectedComponentsWithStats(white, 8)
    if n <= 1:
        return []
    sb = sub[:, :, 0].astype(np.int16)
    sg = sub[:, :, 1].astype(np.int16)
    sr = sub[:, :, 2].astype(np.int16)
    red_glow = (sr - sb >= 32) & (sr - sg >= 24) & (sr >= 135) & (white == 0)

    hits: list[NameplateHit] = []
    f_break_checked = False
    f_break_box: tuple[int, int, int, int] | None = None
    for i in range(1, n):
        bx = int(st[i, cv2.CC_STAT_LEFT])
        by = int(st[i, cv2.CC_STAT_TOP])
        bw = int(st[i, cv2.CC_STAT_WIDTH])
        bh = int(st[i, cv2.CC_STAT_HEIGHT])
        area = int(st[i, cv2.CC_STAT_AREA])
        # 稳态米字星约 14~45px，刚锁定大闪烁瞬间星芒可达 ~180px
        if not (10 <= bw <= 180 and 10 <= bh <= 180 and 36 <= area <= 2400):
            continue
        aspect = bw / max(1.0, float(bh))
        if not (0.65 <= aspect <= 1.55):
            continue
        fill = area / max(1.0, float(bw * bh))
        if not (0.04 <= fill <= 0.55):
            continue
        cx, cy = float(cen[i][0]), float(cen[i][1])
        rx0, ry0 = max(0, int(cx - 30)), max(0, int(cy - 30))
        rx1, ry1 = min(sw, int(cx + 30)), min(sh, int(cy + 30))
        patch_rg = red_glow[ry0:ry1, rx0:rx1]
        rg_cnt = int(np.count_nonzero(patch_rg))
        if rg_cnt < 75:
            continue
        h_mid, w_mid = patch_rg.shape[0] // 2, patch_rg.shape[1] // 2
        quads = int(np.count_nonzero(patch_rg[:h_mid, :w_mid]) >= 8) \
            + int(np.count_nonzero(patch_rg[:h_mid, w_mid:]) >= 8) \
            + int(np.count_nonzero(patch_rg[h_mid:, :w_mid]) >= 8) \
            + int(np.count_nonzero(patch_rg[h_mid:, w_mid:]) >= 8)
        if quads < 4:
            continue
        # 径向光晕衰减校验：真实锁定米字星为局部紧凑红晕，外环迅速衰减；过滤全屏红白大招特效
        ox0, oy0 = max(0, int(cx - 46)), max(0, int(cy - 46))
        ox1, oy1 = min(sw, int(cx + 46)), min(sh, int(cy + 46))
        outer_area = max(1, (ox1 - ox0) * (oy1 - oy0) - patch_rg.size)
        if outer_area >= 400:
            outer_cnt = max(0, int(np.count_nonzero(red_glow[oy0:oy1, ox0:ox1])) - rg_cnt)
            inner_ratio = rg_cnt / max(1.0, float(patch_rg.size))
            outer_ratio = outer_cnt / float(outer_area)
            if outer_ratio > 0.30 and inner_ratio < outer_ratio * 1.45:
                continue
        # 排除残血最后一点点血条被误判为米字星：若右侧紧连暗灰空血条槽，则它是残血血条而非锁定星
        if bh <= 26 and _has_empty_hp_trough_right(sub, bx, by, bw, min(bh, 14)) >= 32:
            continue
        fx = x0 + bx
        fy = y0 + by
        s_cx = x0 + cx
        s_cy = y0 + cy
        # 仅当固定位置的「[F] 失衡击破」实际亮起时，精确排除其横幅及底部小段发光区，平时零屏蔽、不误伤正常八角星
        if (fw * (1250.0 / 1920.0) <= s_cx <= fw * (1530.0 / 1920.0)
                and fh * (615.0 / 1080.0) <= s_cy <= fh * (695.0 / 1080.0)):
            if not f_break_checked:
                f_break_checked = True
                fb_ok, _, f_break_box = detect_f_break_prompt(frame)
                if not fb_ok:
                    f_break_box = None
            if f_break_box is not None:
                fbx, fby, fbw, fbh = f_break_box
                sx_f, sy_f = fw / 1920.0, fh / 1080.0
                if ((fbx - 8.0 * sx_f) <= s_cx <= (fbx + fbw + 8.0 * sx_f)
                        and (fby - 4.0 * sy_f) <= s_cy <= (fby + fbh + 22.0 * sy_f)):
                    continue
        if _in_minimap_box(s_cx, s_cy, fw, fh):
            continue
        d = float(max(bw, bh))
        hits.append(NameplateHit(
            cx=s_cx,
            cy=s_cy,
            diameter=d,
            score=round(min(1.0, rg_cnt / 180.0), 3),
            bbox=(int(fx - 6), int(fy - 6), int(bw + 12), int(bh + 12)),
        ))
    center_x = fw * 0.5
    center_y = fh * 0.5
    hits.sort(key=lambda h: (math.hypot(h.cx - center_x, h.cy - center_y), -h.score))
    return hits


@dataclass(frozen=True)
class SkillReadiness:
    """右下角技能槽实时冷却/充能观测（True=就绪，False=冷却/未充能，None=无法判定/保守放行）。"""
    q_ready: bool | None = None
    e_ready: bool | None = None
    r_ready: bool | None = None
    hud_visible: bool = True

    def is_blocked(self, key: str) -> bool:
        k = key.lower()
        if k == "q":
            return self.q_ready is False
        if k == "e":
            return self.e_ready is False
        if k == "r":
            return self.r_ready is False
        return False


def read_skill_readiness(frame: np.ndarray) -> SkillReadiness:
    """自研技能冷却/充能读取（零模板，按实机 16:9 截图精标）：
    - Q / R：未充满时外环为蓝色逆时针进度环，充满后整圈外环转为纯白光圈（16 扇区全亮）；
      以纯白光圈闭合度判定是否充满可按（w_secs >= 12/16 -> True，w_secs <= 4/16 -> False）；
    - E：检测按钮正中央白色冷却数字笔画 + 顺时针半透明黑色冷却遮罩低分位压暗（v_p25 <= 145）。
    """
    if frame is None or not isinstance(frame, np.ndarray) or frame.ndim != 3:
        return SkillReadiness()
    fh, fw = frame.shape[:2]
    if fw < 640 or fh < 360:
        return SkillReadiness()

    # 基于实机 16:9 截图精标的右下角 Q/E/R 按钮中心与半径
    slots = {
        "q": (0.8564, 0.9134, 0.0356),
        "e": (0.9070, 0.9134, 0.0356),
        "r": (0.9580, 0.9134, 0.0356),
    }
    ox_base, oy_base = int(fw * 0.80), int(fh * 0.83)
    hsv_br = cv2.cvtColor(frame[oy_base:, ox_base:], cv2.COLOR_BGR2HSV)
    sh, sw = hsv_br.shape[:2]
    res: dict[str, bool | None] = {"q": None, "e": None, "r": None}
    # 检查右下技能按键字母白标区（y≈0.955..0.985, x≈0.84..0.97）是否存在高亮按键字符，判断大招动画是否隐藏了全部 UI
    key_strip = hsv_br[int(fh * 0.945) - oy_base:int(fh * 0.985) - oy_base, int(fw * 0.84) - ox_base:int(fw * 0.97) - ox_base]
    key_white = int(np.count_nonzero((key_strip[:, :, 2] >= 200) & (key_strip[:, :, 1] <= 55))) if key_strip.size else 0
    hud_visible = key_white >= max(18, int(28 * (fh / 1080.0) ** 2))
    if not hud_visible:
        return SkillReadiness(q_ready=None, e_ready=None, r_ready=None, hud_visible=False)

    for k, (cx_r, cy_r, rad_r) in slots.items():
        cx = int(round(fw * cx_r)) - ox_base
        cy = int(round(fh * cy_r)) - oy_base
        rad = max(12, int(round(fh * rad_r)))
        pad = int(round(rad * 1.18)) + 2
        x0, y0 = max(0, cx - pad), max(0, cy - pad)
        x1, y1 = min(sw, cx + pad + 1), min(sh, cy + pad + 1)
        if x1 - x0 < rad or y1 - y0 < rad:
            continue
        patch = hsv_br[y0:y1, x0:x1]
        h_ch, s_ch, v_ch = patch[:, :, 0], patch[:, :, 1], patch[:, :, 2]
        yy, xx = np.ogrid[:patch.shape[0], :patch.shape[1]]
        dx = xx - (cx - x0)
        dy = yy - (cy - y0)
        dist2 = dx * dx + dy * dy
        inner_m = dist2 <= (rad * 0.65) ** 2
        if not np.any(inner_m):
            continue
        v_in = v_ch[inner_m]
        # 画面极暗或无技能图标（过场/飞行/纯暗背景）直接返回 None，绝不误拦截技能
        if float(v_ch.max()) < 120.0 or float(v_in.std()) < 22.0:
            continue

        if k in ("q", "r"):
            # Q/R：充能满后外环由蓝色进度环变为完整纯白光圈（V>=218, S<=48）；
            # 直接用整环纯白像素占比 + 上下左右四象限均衡校验（零循环、零固定采点）
            ring_m = (dist2 >= (rad * 0.84) ** 2) & (dist2 <= (rad * 1.08) ** 2)
            ring_tot = int(np.count_nonzero(ring_m))
            if ring_tot < 20:
                continue
            white_ring = (v_ch >= 218) & (s_ch <= 48) & ring_m
            w_ratio = float(np.count_nonzero(white_ring)) / float(ring_tot)
            # 四象限均衡校验：确保是完整闭合白光圈而非单侧高光反光
            q_masks = (
                ring_m & (dx >= 0) & (dy < 0),
                ring_m & (dx < 0) & (dy < 0),
                ring_m & (dx < 0) & (dy >= 0),
                ring_m & (dx >= 0) & (dy >= 0),
            )
            w_quads = sum(
                1 for qm in q_masks
                if int(np.count_nonzero(qm)) >= 4
                and (float(np.count_nonzero(white_ring & qm)) / float(np.count_nonzero(qm))) >= 0.20
            )
            if w_ratio >= 0.28 and w_quads == 4:
                res[k] = True
            elif w_ratio <= 0.08:
                res[k] = False
        else:
            # E 技能：正中央白色冷却数字（居中单/双位数字笔画）+ 顺时针黑罩导致的低分位变暗
            btn_m = dist2 <= (rad * 0.92) ** 2
            v_p25 = float(np.percentile(v_ch[btn_m], 25))
            c_rad = max(8, int(round(rad * 0.58)))
            cx_l, cy_l = cx - x0, cy - y0
            cx0, cy0 = max(0, cx_l - c_rad), max(0, cy_l - c_rad)
            cx1, cy1 = min(patch.shape[1], cx_l + c_rad + 1), min(patch.shape[0], cy_l + c_rad + 1)
            c_patch_v = v_ch[cy0:cy1, cx0:cx1]
            c_patch_s = s_ch[cy0:cy1, cx0:cx1]
            w_digit = ((c_patch_v >= 220) & (c_patch_s <= 45)).astype(np.uint8) * 255
            n_cc, _, st_cc, cen_cc = cv2.connectedComponentsWithStats(w_digit, 8)
            has_center_digit = False
            min_dh = max(7, int(round(rad * 0.28)))
            max_dh = max(12, int(round(rad * 0.55)))
            max_dw = max(6, int(round(rad * 0.42)))
            local_cx, local_cy = float(cx_l - cx0), float(cy_l - cy0)
            for idx in range(1, n_cc):
                bw_c = int(st_cc[idx, cv2.CC_STAT_WIDTH])
                bh_c = int(st_cc[idx, cv2.CC_STAT_HEIGHT])
                area_c = int(st_cc[idx, cv2.CC_STAT_AREA])
                ccx, ccy = float(cen_cc[idx][0]), float(cen_cc[idx][1])
                if (min_dh <= bh_c <= max_dh and 2 <= bw_c <= max_dw and area_c >= 18
                        and abs(ccx - local_cx) <= rad * 0.24 and abs(ccy - local_cy) <= rad * 0.24):
                    has_center_digit = True
                    break
            if has_center_digit and v_p25 <= 148.0:
                res[k] = False
            else:
                # 仅在明确出现“中央冷却倒计时数字 + 顺时针暗罩”时才判 E 冷却；其余视作就绪，避免深色/亮色技能图标长期返回 None 不放 E
                res[k] = True
    return SkillReadiness(q_ready=res["q"], e_ready=res["e"], r_ready=res["r"], hud_visible=hud_visible)


@dataclass(frozen=True)
class PartySlotStatus:
    """右侧队伍栏单个角色槽位实时状态（基于 16:9 实机纯客户区精标，后台角色同样可读）。"""
    slot: int
    hp_ratio: float      # 白色血条比例 [0.0, 1.0]
    r_charge: float      # 血条下方蓝色大招充能比例 [0.0, 1.0]
    q_charge: float      # 头像右下角红色 Q 充能环比例 [0.0, 1.0]

    @property
    def r_ready(self) -> bool:
        return self.r_charge >= 0.95

    @property
    def q_ready(self) -> bool:
        return self.q_charge >= 0.94


def read_party_status(frame: np.ndarray) -> list[PartySlotStatus]:
    """实时读取右侧 1/2/3 角色槽位的血量（白条）、大招 R 充能（蓝条）与 Q 充能（头像右下角红环），耗时 <0.3ms。"""
    if frame is None or not isinstance(frame, np.ndarray) or frame.ndim != 3:
        return []
    fh, fw = frame.shape[:2]
    if fw < 640 or fh < 360:
        return []

    rx0, ry0 = int(round(fw * 0.870)), int(round(fh * 0.220))
    rx1, ry1 = min(fw, int(round(fw * 0.980))), min(fh, int(round(fh * 0.440)))
    sub = frame[ry0:ry1, rx0:rx1]
    if sub.size == 0:
        return []
    hsv = cv2.cvtColor(sub, cv2.COLOR_BGR2HSV)
    sh, sw = hsv.shape[:2]

    # 16:9 纯客户区实机精标坐标（等距步进 Δy = 0.0787 * fh）
    hp_x0 = max(0, int(round(fw * 0.8778)) - rx0)
    hp_x1 = min(sw, int(round(fw * 0.9228)) - rx0)
    r_x0 = max(0, int(round(fw * 0.8971)) - rx0)
    r_x1 = min(sw, int(round(fw * 0.9228)) - rx0)
    q_cx = int(round(fw * 0.9577)) - rx0
    q_rad = max(6.0, fh * 0.0125)

    out: list[PartySlotStatus] = []
    for slot, hp_yr, r_yr, q_yr in (
        (1, 0.2436, 0.2498, 0.2467),
        (2, 0.3219, 0.3298, 0.3254),
        (3, 0.4011, 0.4081, 0.4041),
    ):
        # 1) 白色血条：统计垂直中心 5px 带内每列是否存在纯白血条像素
        hy0 = max(0, int(round(fh * hp_yr)) - ry0 - 1)
        hy1 = min(sh, hy0 + max(4, int(round(fh * 0.0055))))
        hp_strip = hsv[hy0:hy1, hp_x0:hp_x1]
        if hp_strip.size > 0 and hp_x1 > hp_x0:
            w_cols = np.any((hp_strip[:, :, 2] >= 220) & (hp_strip[:, :, 1] <= 35), axis=0)
            hp_ratio = float(np.count_nonzero(w_cols)) / float(hp_x1 - hp_x0)
        else:
            hp_ratio = 0.0

        # 2) 蓝色大招充能条：紧贴血条下方，统计每列是否存在高饱和青蓝像素
        by0 = max(0, int(round(fh * r_yr)) - ry0 - 1)
        by1 = min(sh, by0 + max(4, int(round(fh * 0.0055))))
        r_strip = hsv[by0:by1, r_x0:r_x1]
        if r_strip.size > 0 and r_x1 > r_x0:
            b_cols = np.any(
                (r_strip[:, :, 0] >= 88) & (r_strip[:, :, 0] <= 128)
                & (r_strip[:, :, 1] >= 80) & (r_strip[:, :, 2] >= 140),
                axis=0,
            )
            r_charge = float(np.count_nonzero(b_cols)) / float(r_x1 - r_x0)
        else:
            r_charge = 0.0

        # 3) 头像右下角红色 Q 充能环：按连续圆环掩膜统计红环覆盖率
        q_cy = int(round(fh * q_yr)) - ry0
        pad = int(round(q_rad)) + 3
        qy0, qy1 = max(0, q_cy - pad), min(sh, q_cy + pad + 1)
        qx0, qx1 = max(0, q_cx - pad), min(sw, q_cx + pad + 1)
        q_patch = hsv[qy0:qy1, qx0:qx1]
        if q_patch.size > 0:
            yy, xx = np.ogrid[:q_patch.shape[0], :q_patch.shape[1]]
            dist = np.sqrt((xx - (q_cx - qx0)) ** 2 + (yy - (q_cy - qy0)) ** 2)
            ring_m = (dist >= q_rad - 0.75) & (dist <= q_rad + 0.75)
            ring_tot = int(np.count_nonzero(ring_m))
            if ring_tot >= 12:
                red_m = (((q_patch[:, :, 0] <= 12) | (q_patch[:, :, 0] >= 168))
                         & (q_patch[:, :, 1] >= 110) & (q_patch[:, :, 2] >= 140) & ring_m)
                q_charge = float(np.count_nonzero(red_m)) / float(ring_tot)
            else:
                q_charge = 0.0
        else:
            q_charge = 0.0

        out.append(PartySlotStatus(
            slot=slot,
            hp_ratio=round(min(1.0, max(0.0, hp_ratio)), 3),
            r_charge=round(min(1.0, max(0.0, r_charge)), 3),
            q_charge=round(min(1.0, max(0.0, q_charge)), 3),
        ))
    return out


@dataclass(frozen=True)
class ComboObservation:
    """连击 UI 观测结果：combo_active 表示处于战斗连击态，hit_confirmed 表示连击数字刚跳变（技能/普攻命中）。"""
    combo_active: bool
    hit_confirmed: bool
    glyph_pixels: int
    diff_ratio: float


class ComboHitTracker:
    """自研连击 UI 战斗状态与「跳数字命中反馈」追踪器（零模板、零重 OCR、<0.4ms/帧）。

    原理：
    1. 在画面左侧中上部连击显示带提取「高亮白/金大字 + 暖色光晕描边」连通字块，判断 combo_active；
    2. 维护上一帧字块二值掩膜，计算帧间异或变化率 (XOR diff ratio)：当数字跳变（如 12->13）时，
       局部字块发生 4%~78% 像素翻转，即确认刚才的技能/普攻实打实命中了怪物！
    """

    def __init__(self, *, hold_seconds: float = 1.8):
        self._hold_seconds = max(0.5, float(hold_seconds))
        self._prev_mask: np.ndarray | None = None
        self._last_active_t: float = 0.0
        self._last_hit_t: float = 0.0

    def reset(self) -> None:
        self._prev_mask = None
        self._last_active_t = 0.0
        self._last_hit_t = 0.0

    @property
    def last_hit_time(self) -> float:
        return self._last_hit_t

    def observe(self, frame: np.ndarray, now: float | None = None) -> ComboObservation:
        # 连击 UI 尚未基于实机战斗连击截图完成位置/字形精标，暂搁置以避免把大世界背景/任务栏误判为常驻连击态
        return ComboObservation(False, False, 0, 0.0)


_F_BREAK_TPL_CACHE: dict[tuple[int, int], tuple[np.ndarray, np.ndarray]] = {}


def detect_f_break_prompt(frame: np.ndarray) -> tuple[bool, float, tuple[int, int, int, int] | None]:
    """检测右侧交互区「[F] 失衡击破」按钮（宽垂直 ROI 兼容多交互项上下位移 + 白字二值 + Sobel 边缘兜底抗亮背景特效）。"""
    if frame is None or not isinstance(frame, np.ndarray) or frame.ndim != 3:
        return False, 0.0, None
    fh, fw = frame.shape[:2]
    if fw < 640 or fh < 360:
        return False, 0.0, None
    sx, sy = fw / 1920.0, fh / 1080.0
    key = (fw, fh)
    tpl_pair = _F_BREAK_TPL_CACHE.get(key)
    if tpl_pair is None:
        from pathlib import Path
        import sys as _sys
        cands = [
            Path(__file__).resolve().parents[2] / "assets" / "map" / "f_break_1080p.png",
            Path.cwd() / "assets" / "map" / "f_break_1080p.png",
        ]
        mp = getattr(_sys, "_MEIPASS", None)
        if mp:
            cands.insert(0, Path(mp) / "assets" / "map" / "f_break_1080p.png")
        raw = None
        for p in cands:
            if p.is_file():
                raw = cv2.imdecode(np.fromfile(str(p), dtype=np.uint8), cv2.IMREAD_COLOR)
                if raw is not None:
                    break
        if raw is None:
            return False, 0.0, None
        tw = max(24, int(round(raw.shape[1] * sx)))
        th = max(10, int(round(raw.shape[0] * sy)))
        rs = cv2.resize(raw, (tw, th), interpolation=cv2.INTER_AREA if sx < 1.0 else cv2.INTER_LINEAR)
        t_gray = cv2.cvtColor(rs, cv2.COLOR_BGR2GRAY)
        tgx = cv2.Sobel(t_gray, cv2.CV_32F, 1, 0, ksize=3)
        tgy = cv2.Sobel(t_gray, cv2.CV_32F, 0, 1, ksize=3)
        t_edge = cv2.magnitude(tgx, tgy)
        t_hsv = cv2.cvtColor(rs, cv2.COLOR_BGR2HSV)
        t_bin = ((t_hsv[:, :, 2] >= 195) & (t_hsv[:, :, 1] <= 85)).astype(np.float32)
        tpl_pair = (t_edge, t_bin)
        _F_BREAK_TPL_CACHE[key] = tpl_pair
    t_edge, t_bin = tpl_pair
    th, tw = t_edge.shape[:2]
    # 固定死在「[F] 失衡击破」所在坐标（1080p: x=1266..1513, y=629..667，仅留 ±12px 缩放容差，<0.8ms）
    rx0 = max(0, int(round((1266.0 - 12.0) * sx)))
    ry0 = max(0, int(round((629.0 - 12.0) * sy)))
    rx1 = min(fw, int(round((1513.0 + 12.0) * sx)))
    ry1 = min(fh, int(round((667.0 + 12.0) * sy)))
    roi = frame[ry0:ry1, rx0:rx1]
    if roi.shape[0] < th + 1 or roi.shape[1] < tw + 1:
        return False, 0.0, None
    r_hsv = cv2.cvtColor(roi, cv2.COLOR_BGR2HSV)
    r_bin = ((r_hsv[:, :, 2] >= 195) & (r_hsv[:, :, 1] <= 85)).astype(np.float32)
    mx_b = 0.0
    if float(r_bin.sum()) >= 35.0 * sx * sy:
        res_b = cv2.matchTemplate(r_bin, t_bin, cv2.TM_CCOEFF_NORMED)
        res_b = np.where(np.isfinite(res_b), res_b, -1.0)
        _, mx_b, _, loc_b = cv2.minMaxLoc(res_b)
        if mx_b >= 0.42:
            return True, float(mx_b), (rx0 + int(loc_b[0]), ry0 + int(loc_b[1]), tw, th)
    # 亮特效/半透明背景淹没白字二值时，用 Sobel 梯度幅值匹配（正样本 ~0.99，负样本 <=0.15）
    r_gray = cv2.cvtColor(roi, cv2.COLOR_BGR2GRAY)
    rgx = cv2.Sobel(r_gray, cv2.CV_32F, 1, 0, ksize=3)
    rgy = cv2.Sobel(r_gray, cv2.CV_32F, 0, 1, ksize=3)
    r_edge = cv2.magnitude(rgx, rgy)
    res_e = cv2.matchTemplate(r_edge, t_edge, cv2.TM_CCOEFF_NORMED)
    res_e = np.where(np.isfinite(res_e), res_e, -1.0)
    _, mx_e, _, loc_e = cv2.minMaxLoc(res_e)
    if mx_e >= 0.36:
        return True, float(mx_e), (rx0 + int(loc_e[0]), ry0 + int(loc_e[1]), tw, th)
    return False, float(max(mx_b, mx_e)), None


def publish_combat_ui_overlay(
    frame: np.ndarray,
    *,
    party: list[PartySlotStatus] | None = None,
    skill_rd: SkillReadiness | None = None,
    combo_obs: ComboObservation | None = None,
    include_targets: bool = False,
) -> None:
    """将队伍 1/2/3 血条与大招蓝条、右下 Q/E/R 冷却状态、左侧连击 UI（及可选敌方血条/米字星）同步画到识别框叠加层。"""
    if frame is None or not isinstance(frame, np.ndarray) or frame.ndim != 3:
        return
    try:
        from src.perception.debug_overlay import (
            COLOR_CYAN,
            COLOR_GREEN,
            COLOR_ORANGE,
            COLOR_RED,
            COLOR_YELLOW,
            OverlayBox,
            get_debug_overlay,
        )
        ov = get_debug_overlay()
        if not ov.is_enabled():
            return
        fh, fw = frame.shape[:2]
        if fw < 640 or fh < 360:
            return

        # 1) 右侧队伍 1/2/3 血条 + 蓝色大招充能条
        p_list = party if party is not None else read_party_status(frame)
        p_boxes: list[OverlayBox] = []
        y_map = {1: 0.2436, 2: 0.3219, 3: 0.4011}
        for s in p_list:
            yr = y_map.get(s.slot)
            if yr is None:
                continue
            bx = fw * 0.8778
            by = fh * yr - 2.0
            bw = fw * (0.9228 - 0.8778)
            bh = fh * 0.015
            col = COLOR_RED if s.hp_ratio < 0.35 else (COLOR_YELLOW if s.r_ready else COLOR_GREEN)
            r_tag = "R满" if s.r_ready else f"R{int(round(s.r_charge * 100))}%"
            p_boxes.append(OverlayBox(bx, by, bw, bh, f"{s.slot}号 HP{int(round(s.hp_ratio * 100))}% {r_tag}", col))
        ov.update_layer("farm_party", p_boxes, frame_size=(fw, fh))

        # 2) 右下角 Q / E / R 技能槽实时状态
        rd = skill_rd if skill_rd is not None else read_skill_readiness(frame)
        s_boxes: list[OverlayBox] = []
        if rd.hud_visible:
            slot_defs = (
                ("Q", 0.8564, 0.9134, 0.0356, rd.q_ready),
                ("E", 0.9070, 0.9134, 0.0356, rd.e_ready),
                ("R", 0.9580, 0.9134, 0.0356, rd.r_ready),
            )
            for label_k, cx_r, cy_r, rad_r, state in slot_defs:
                rad = fh * rad_r
                bx = fw * cx_r - rad
                by = fh * cy_r - rad
                if state is True:
                    txt, col = f"{label_k} 就绪", COLOR_GREEN
                elif state is False:
                    txt, col = f"{label_k} {'冷却' if label_k == 'E' else '充能中'}", COLOR_ORANGE
                else:
                    txt, col = f"{label_k} --", COLOR_CYAN
                s_boxes.append(OverlayBox(bx, by, rad * 2.0, rad * 2.0, txt, col))
        ov.update_layer("farm_skills", s_boxes, frame_size=(fw, fh))

        # 3) 左侧连击 UI 框
        c_boxes: list[OverlayBox] = []
        if combo_obs is not None and combo_obs.combo_active:
            c_txt = "连击命中!" if combo_obs.hit_confirmed else "战斗连击中"
            c_col = COLOR_YELLOW if combo_obs.hit_confirmed else COLOR_CYAN
            c_boxes.append(OverlayBox(fw * 0.11, fh * 0.25, fw * 0.23, fh * 0.19, c_txt, c_col))
        ov.update_layer("farm_combo", c_boxes, frame_size=(fw, fh))

        # 4) 可选同步敌方血条 + 锁定米字星 + [F] 失衡击破按钮
        if include_targets:
            t_boxes: list[OverlayBox] = []
            for st in detect_lockon_star(frame)[:3]:
                bx, by, bw, bh = st.bbox
                t_boxes.append(OverlayBox(float(bx), float(by), float(bw), float(bh), "锁定米字星", COLOR_YELLOW))
            for hp in detect_enemy_hp_bars(frame)[:4]:
                bx, by, bw, bh = hp.bbox
                t_boxes.append(OverlayBox(float(bx), float(by), float(bw), float(bh), f"血条 {int(hp.hp_ratio * 100)}%·{hp.total_width}px", COLOR_RED))
            fb_ok, fb_sc, fb_box = detect_f_break_prompt(frame)
            if fb_ok and fb_box is not None:
                bx, by, bw, bh = fb_box
                t_boxes.append(OverlayBox(float(bx), float(by), float(bw), float(bh), f"F 失衡击破 {fb_sc:.2f}", COLOR_GREEN))
            ov.update_layer("combat_target", t_boxes, frame_size=(fw, fh))
    except Exception:
        pass
