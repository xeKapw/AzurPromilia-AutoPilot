"""从 2D 地图底图提取浅色土路/石板路掩码，作为地面 A* 的软偏好引导层（绝不覆盖 3D 碰撞与坡度限制）。"""
from __future__ import annotations

import json
import shutil
from pathlib import Path
import cv2
import numpy as np

from src.map.nav_astar import get_nav_astar

SCENES = [('sprout_valley', 100), ('felis', 101)]


def _thin_mask(bin_img: np.ndarray, max_iter: int = 32) -> np.ndarray:
    """Zhang-Suen 细化，将 2D 路面掩码抽取为 1px 中心骨架。"""
    img = (bin_img > 0).astype(np.uint8)
    for _ in range(max_iter):
        changed = False
        for step in (0, 1):
            p2 = img[:-2, 1:-1]
            p3 = img[:-2, 2:]
            p4 = img[1:-1, 2:]
            p5 = img[2:, 2:]
            p6 = img[2:, 1:-1]
            p7 = img[2:, :-2]
            p8 = img[1:-1, :-2]
            p9 = img[:-2, :-2]
            n = p2 + p3 + p4 + p5 + p6 + p7 + p8 + p9
            s = (
                ((p2 == 0) & (p3 == 1)).astype(np.uint8)
                + ((p3 == 0) & (p4 == 1)).astype(np.uint8)
                + ((p4 == 0) & (p5 == 1)).astype(np.uint8)
                + ((p5 == 0) & (p6 == 1)).astype(np.uint8)
                + ((p6 == 0) & (p7 == 1)).astype(np.uint8)
                + ((p7 == 0) & (p8 == 1)).astype(np.uint8)
                + ((p8 == 0) & (p9 == 1)).astype(np.uint8)
                + ((p9 == 0) & (p2 == 1)).astype(np.uint8)
            )
            if step == 0:
                c1 = (p2 * p4 * p6) == 0
                c2 = (p4 * p6 * p8) == 0
            else:
                c1 = (p2 * p4 * p8) == 0
                c2 = (p2 * p6 * p8) == 0
            m = (img[1:-1, 1:-1] == 1) & (n >= 2) & (n <= 6) & (s == 1) & c1 & c2
            if m.any():
                img[1:-1, 1:-1][m] = 0
                changed = True
        if not changed:
            break
    return img


def _rdp(pts: list[tuple[float, float]], eps: float) -> list[tuple[float, float]]:
    if len(pts) <= 2:
        return pts
    ax, ay = pts[0]
    bx, by = pts[-1]
    dx, dy = bx - ax, by - ay
    denom = dx * dx + dy * dy
    max_d2 = -1.0
    idx = 0
    for i in range(1, len(pts) - 1):
        px, py = pts[i]
        if denom < 1e-9:
            d2 = (px - ax) ** 2 + (py - ay) ** 2
        else:
            t = max(0.0, min(1.0, ((px - ax) * dx + (py - ay) * dy) / denom))
            d2 = (px - (ax + t * dx)) ** 2 + (py - (ay + t * dy)) ** 2
        if d2 > max_d2:
            max_d2 = d2
            idx = i
    if max_d2 > eps * eps:
        left = _rdp(pts[: idx + 1], eps)
        right = _rdp(pts[idx:], eps)
        return left[:-1] + right
    return [pts[0], pts[-1]]


def _extract_skeleton_polylines(mask_u8: np.ndarray, g) -> list[list[list[float]]]:
    skel = _thin_mask(mask_u8)
    ys, xs = np.nonzero(skel)
    if len(ys) == 0:
        return []
    pts_set = set(zip(ys.tolist(), xs.tolist()))
    nbrs: dict[tuple[int, int], list[tuple[int, int]]] = {}
    for r, c in pts_set:
        nb = []
        for dr in (-1, 0, 1):
            for dc in (-1, 0, 1):
                if dr == 0 and dc == 0:
                    continue
                q = (r + dr, c + dc)
                if q in pts_set:
                    nb.append(q)
        nbrs[(r, c)] = nb

    visited_edges: set[tuple[tuple[int, int], tuple[int, int]]] = set()
    polylines: list[list[list[float]]] = []

    def _edge_key(a, b):
        return (a, b) if a < b else (b, a)

    def _emit_chain(chain: list[tuple[int, int]]) -> None:
        if len(chain) < 3:
            return
        simp = _rdp([(float(c), float(r)) for r, c in chain], eps=1.2)
        if len(simp) < 2:
            return
        mpts: list[list[float]] = []
        total_len = 0.0
        for cx, ry in simp:
            mx = (g.xmin + cx * g.cell - g.ox) * g.scale
            my = (g.zmin + ry * g.cell - g.oz) * g.scale
            if mpts:
                total_len += float(np.hypot(mx - mpts[-1][0], my - mpts[-1][1]))
            mpts.append([round(float(mx), 1), round(float(my), 1)])
        if total_len >= 8.0 * g.scale:
            polylines.append(mpts)

    specials = [p for p, nb in nbrs.items() if len(nb) != 2]
    for start in specials:
        for nxt in nbrs[start]:
            ek = _edge_key(start, nxt)
            if ek in visited_edges:
                continue
            visited_edges.add(ek)
            chain = [start, nxt]
            prev, cur = start, nxt
            while len(nbrs[cur]) == 2:
                n0, n1 = nbrs[cur]
                cand = n1 if n0 == prev else n0
                ek2 = _edge_key(cur, cand)
                if ek2 in visited_edges:
                    break
                visited_edges.add(ek2)
                chain.append(cand)
                prev, cur = cur, cand
            _emit_chain(chain)

    for start, nb in nbrs.items():
        if len(nb) != 2:
            continue
        for nxt in nb:
            ek = _edge_key(start, nxt)
            if ek in visited_edges:
                continue
            visited_edges.add(ek)
            chain = [start, nxt]
            prev, cur = start, nxt
            while len(nbrs[cur]) == 2:
                n0, n1 = nbrs[cur]
                cand = n1 if n0 == prev else n0
                ek2 = _edge_key(cur, cand)
                if ek2 in visited_edges:
                    break
                visited_edges.add(ek2)
                chain.append(cand)
                prev, cur = cur, cand
            _emit_chain(chain)

    return polylines


def _thin_mask(bin_img: np.ndarray, max_iter: int = 32) -> np.ndarray:
    """Zhang-Suen 细化，将 2D 路面掩码抽取为 1px 中心骨架。"""
    img = (bin_img > 0).astype(np.uint8)
    for _ in range(max_iter):
        changed = False
        for step in (0, 1):
            p2 = img[:-2, 1:-1]
            p3 = img[:-2, 2:]
            p4 = img[1:-1, 2:]
            p5 = img[2:, 2:]
            p6 = img[2:, 1:-1]
            p7 = img[2:, :-2]
            p8 = img[1:-1, :-2]
            p9 = img[:-2, :-2]
            n = p2 + p3 + p4 + p5 + p6 + p7 + p8 + p9
            s = (
                ((p2 == 0) & (p3 == 1)).astype(np.uint8)
                + ((p3 == 0) & (p4 == 1)).astype(np.uint8)
                + ((p4 == 0) & (p5 == 1)).astype(np.uint8)
                + ((p5 == 0) & (p6 == 1)).astype(np.uint8)
                + ((p6 == 0) & (p7 == 1)).astype(np.uint8)
                + ((p7 == 0) & (p8 == 1)).astype(np.uint8)
                + ((p8 == 0) & (p9 == 1)).astype(np.uint8)
                + ((p9 == 0) & (p2 == 1)).astype(np.uint8)
            )
            if step == 0:
                c1 = (p2 * p4 * p6) == 0
                c2 = (p4 * p6 * p8) == 0
            else:
                c1 = (p2 * p4 * p8) == 0
                c2 = (p2 * p6 * p8) == 0
            m = (img[1:-1, 1:-1] == 1) & (n >= 2) & (n <= 6) & (s == 1) & c1 & c2
            if m.any():
                img[1:-1, 1:-1][m] = 0
                changed = True
        if not changed:
            break
    return img


def _rdp(pts: list[tuple[float, float]], eps: float) -> list[tuple[float, float]]:
    if len(pts) <= 2:
        return pts
    ax, ay = pts[0]
    bx, by = pts[-1]
    dx, dy = bx - ax, by - ay
    denom = dx * dx + dy * dy
    max_d2 = -1.0
    idx = 0
    for i in range(1, len(pts) - 1):
        px, py = pts[i]
        if denom < 1e-9:
            d2 = (px - ax) ** 2 + (py - ay) ** 2
        else:
            t = max(0.0, min(1.0, ((px - ax) * dx + (py - ay) * dy) / denom))
            d2 = (px - (ax + t * dx)) ** 2 + (py - (ay + t * dy)) ** 2
        if d2 > max_d2:
            max_d2 = d2
            idx = i
    if max_d2 > eps * eps:
        left = _rdp(pts[: idx + 1], eps)
        right = _rdp(pts[idx:], eps)
        return left[:-1] + right
    return [pts[0], pts[-1]]


def _extract_skeleton_polylines(mask_u8: np.ndarray, g) -> list[list[list[float]]]:
    skel = _thin_mask(mask_u8)
    ys, xs = np.nonzero(skel)
    if len(ys) == 0:
        return []
    pts_set = set(zip(ys.tolist(), xs.tolist()))
    nbrs: dict[tuple[int, int], list[tuple[int, int]]] = {}
    for r, c in pts_set:
        nb = []
        for dr in (-1, 0, 1):
            for dc in (-1, 0, 1):
                if dr == 0 and dc == 0:
                    continue
                q = (r + dr, c + dc)
                if q in pts_set:
                    nb.append(q)
        nbrs[(r, c)] = nb

    visited_edges: set[tuple[tuple[int, int], tuple[int, int]]] = set()
    polylines: list[list[list[float]]] = []

    def _edge_key(a, b):
        return (a, b) if a < b else (b, a)

    def _emit_chain(chain: list[tuple[int, int]]) -> None:
        if len(chain) < 3:
            return
        simp = _rdp([(float(c), float(r)) for r, c in chain], eps=1.2)
        if len(simp) < 2:
            return
        mpts: list[list[float]] = []
        total_len = 0.0
        for cx, ry in simp:
            mx = (g.xmin + cx * g.cell - g.ox) * g.scale
            my = (g.zmin + ry * g.cell - g.oz) * g.scale
            if mpts:
                total_len += float(np.hypot(mx - mpts[-1][0], my - mpts[-1][1]))
            mpts.append([round(float(mx), 1), round(float(my), 1)])
        if total_len >= 8.0 * g.scale:
            polylines.append(mpts)

    # 先从端点和分叉点出发追踪所有分支
    specials = [p for p, nb in nbrs.items() if len(nb) != 2]
    for start in specials:
        for nxt in nbrs[start]:
            ek = _edge_key(start, nxt)
            if ek in visited_edges:
                continue
            visited_edges.add(ek)
            chain = [start, nxt]
            prev, cur = start, nxt
            while len(nbrs[cur]) == 2:
                n0, n1 = nbrs[cur]
                cand = n1 if n0 == prev else n0
                ek2 = _edge_key(cur, cand)
                if ek2 in visited_edges:
                    break
                visited_edges.add(ek2)
                chain.append(cand)
                prev, cur = cur, cand
            _emit_chain(chain)

    # 再处理纯闭合环
    for start, nb in nbrs.items():
        if len(nb) != 2:
            continue
        for nxt in nb:
            ek = _edge_key(start, nxt)
            if ek in visited_edges:
                continue
            visited_edges.add(ek)
            chain = [start, nxt]
            prev, cur = start, nxt
            while len(nbrs[cur]) == 2:
                n0, n1 = nbrs[cur]
                cand = n1 if n0 == prev else n0
                ek2 = _edge_key(cur, cand)
                if ek2 in visited_edges:
                    break
                visited_edges.add(ek2)
                chain.append(cand)
                prev, cur = cur, cand
            _emit_chain(chain)

    return polylines


def bake_one(root: Path, map_img_dir: Path, out_dir: Path, mirror_dir: Path, map_id: str, sid: int) -> dict:
    g = get_nav_astar(root, map_id)
    if g is None:
        raise RuntimeError(f'NavAStarGraph not loaded for {map_id}')
    img_p = map_img_dir / f'{map_id}_display.png'
    if not img_p.is_file():
        img_p = map_img_dir / f'{map_id}.png'
    img = cv2.imread(str(img_p))
    if img is None:
        raise FileNotFoundError(img_p)
    H, W = img.shape[:2]

    rr, cc = np.meshgrid(
        np.arange(g.gw, dtype=np.float32),
        np.arange(g.gw, dtype=np.float32),
        indexing='ij',
    )
    mx = (g.xmin + cc * g.cell - g.ox) * g.scale
    my = (g.zmin + rr * g.cell - g.oz) * g.scale
    ix = np.clip(np.round((mx + 4096.0) / 8192.0 * W).astype(np.int32), 0, W - 1)
    iy = np.clip(np.round((4096.0 - my) / 8192.0 * H).astype(np.int32), 0, H - 1)

    bgr = img[iy, ix]
    hsv = cv2.cvtColor(bgr, cv2.COLOR_BGR2HSV)
    b, gr, r = bgr[:, :, 0].astype(np.int16), bgr[:, :, 1].astype(np.int16), bgr[:, :, 2].astype(np.int16)
    h, s, v = hsv[:, :, 0], hsv[:, :, 1], hsv[:, :, 2]

    # 2D 地图浅土路/石板路色域，严格限定在 3D 可通行陆地、远离崖壁/树干，并剔除水域边缘沙滩(距水 <=7m，基准桥面除外)
    tan_road = (h >= 12) & (h <= 33) & (s >= 20) & (s <= 140) & (v >= 120) & (v <= 245) & (r >= b + 12)
    stone_road = (s <= 30) & (v >= 158) & (v <= 242) & (r >= b - 4) & (np.abs(r - gr) <= 20)
    water_dist = cv2.distanceTransform((g.tag_grid != 1).astype(np.uint8), cv2.DIST_L2, 3)
    not_shore = (water_dist > 3.5) | (g.tag_grid == 4)
    raw = (tan_road | stone_road) & g.land_passable & (g.wall_dist >= 1.4) & not_shore

    u8 = raw.astype(np.uint8) * 255
    u8 = cv2.morphologyEx(u8, cv2.MORPH_OPEN, np.ones((2, 2), np.uint8))
    u8 = cv2.morphologyEx(u8, cv2.MORPH_CLOSE, np.ones((3, 3), np.uint8))

    # 路宽过滤：剔除大片开阔沙地/荒原（内切半径 > 7 格 = 宽 > 28m 的大块区域），只保留带状道路
    dist_in = cv2.distanceTransform((u8 > 0).astype(np.uint8), cv2.DIST_L2, 3)
    wide_core = (dist_in > 7.5).astype(np.uint8)
    if wide_core.any():
        wide_dil = cv2.dilate(wide_core, cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (17, 17)))
        u8[wide_dil > 0] = 0

    # 去除孤立小噪点 (< 16 格)
    n_cc, labels, stats, _ = cv2.connectedComponentsWithStats(u8, connectivity=8)
    clean = np.zeros_like(u8)
    kept_cc = 0
    for i in range(1, n_cc):
        if stats[i, cv2.CC_STAT_AREA] >= 16:
            clean[labels == i] = 255
            kept_cc += 1

    out_dir.mkdir(parents=True, exist_ok=True)
    out_p = out_dir / f'road_2d_soft_{sid}.png'
    cv2.imwrite(str(out_p), clean, [cv2.IMWRITE_PNG_COMPRESSION, 9])

    # 同步抽取 2D 路面中心骨架折线，供 3D 地形以青色独立预览
    lines_2d = _extract_skeleton_polylines(clean, g)
    lines_p = out_dir / f'road_2d_lines_{sid}.json'
    lines_p.write_text(json.dumps(lines_2d, separators=(',', ':')), encoding='utf-8')

    if mirror_dir is not None:
        mirror_dir.mkdir(parents=True, exist_ok=True)
        shutil.copy2(out_p, mirror_dir / out_p.name)
        shutil.copy2(lines_p, mirror_dir / lines_p.name)

    m_2d = clean > 0
    extra = m_2d & (g.road_dist > 1.5)
    return {
        'map_id': map_id,
        'sid': sid,
        'cells': int(m_2d.sum()),
        'land_pct': round(float(m_2d.sum()) / max(1, int(g.land_passable.sum())) * 100.0, 1),
        'extra_cells': int(extra.sum()),
        'comps': kept_cc,
        'lines': len(lines_2d),
        'size_kb': round(out_p.stat().st_size / 1024.0, 1),
        'lines_kb': round(lines_p.stat().st_size / 1024.0, 1),
    }


if __name__ == '__main__':
    root = Path(__file__).resolve().parents[1]
    data_root = root.parent / 'data'
    map_img_dir = data_root / 'assets' / 'map'
    out_dir = data_root / 'assets' / 'map' / 'nav_exp'
    mirror_dir = root / 'assets/map/nav_exp'
    for mid, sid in SCENES:
        print('BAKED_2D_ROAD:', bake_one(root, map_img_dir, out_dir, mirror_dir, mid, sid))
