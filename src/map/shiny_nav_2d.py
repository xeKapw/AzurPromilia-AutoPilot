"""刷闪工坊无 Mesh 2D 多边形围栏几何与「2D路网 + 硬围栏」实时 A* 寻路引擎。

核心能力：
1. 软围栏（多边形）判定、最近安全内点投影、旧圆形围栏无损转正八边形。
2. 凹多边形安全 40% 内缩巡逻环线生成（距离变换 + 等值轮廓 + 硬围栏布尔避让），
   绝不发生凹多边形缩放越界或自交，并支持狭长区域退化为安全中轴往返线。
3. 有 Mesh 时一键生成可编辑硬围栏多边形（线路缓冲带裁剪 + 形态学去噪 + 道格拉斯-普克抽稀）。
4. 无 Mesh 实时 2D A* 寻路器：以轻量 2D 路网（k=2 优先、k=0/1 辅助）、空气墙边界与
   用户硬围栏多边形为约束，在局部/全局栅格上执行 <5ms 级 A* 规划并视线拉直，
   支持地面/飞行/地空混合三种智能补点与运行时局部实时绕障。
5. 无 Mesh 奇波物种搜索自动生线：基于地图栖息地目录聚类划区、自动生成多边形软围栏、
   40% 内缩巡逻环线与 A* 连接路径。
"""
from __future__ import annotations

from collections import deque
import heapq
import json
import math
import uuid
from pathlib import Path
from typing import Any, Sequence

import cv2
import numpy as np

from src.map.terrain import _MAP_SCENE_IDS, _find_nav_dir, load_nav_graph

Point2D = tuple[float, float]


# ---------------------------------------------------------------------------
# 0. 预烘焙 5 状态轻量 2D 导航位图（零 3D Mesh 依赖）
#    0=不可走/空气墙, 1=水域, 2=可攀爬高差台阶(climb_ledge), 3=可走平地, 4=道路
# ---------------------------------------------------------------------------

_OFFICIAL_NAV2D_CACHE: dict[tuple[str, str], 'OfficialNav2D | None'] = {}


def _find_nav2d_dir(root: Path) -> Path | None:
    root = Path(root)
    candidates = [
        root.parent / 'data' / 'assets' / 'map' / 'nav_2d',
        root / 'assets' / 'map' / 'nav_2d',
        root / 'data' / 'assets' / 'map' / 'nav_2d',
        root.parent / 'assets' / 'map' / 'nav_2d',
    ]
    for cand in candidates:
        if cand.is_dir():
            return cand
    return None


class OfficialNav2D:
    """预烘焙的轻量 5 状态 2D 导航位图。

    像素语义：
      0: unwalkable / air_wall
      1: water
      2: climb_ledge (需跳跃/攀爬的明显高低差台阶)
      3: ground (平坦/缓坡可走地面)
      4: road (主干道 + 2D 路网，A* 最低代价)
    """

    def __init__(self, png_path: Path, meta: dict[str, Any]):
        self.png_path = Path(png_path)
        self.map_id = str(meta.get('map_id') or '')
        self.gw = int(meta['gw'])
        self.gh = int(meta['gh'])
        self.cell_m = max(0.25, float(meta['cell_m']))
        self.xmin = float(meta['xmin'])
        self.zmin = float(meta['zmin'])
        self.scale = float(meta['scale'])
        self.ox = float(meta['ox'])
        self.oz = float(meta['oz'])
        img = cv2.imdecode(np.fromfile(str(self.png_path), dtype=np.uint8), cv2.IMREAD_GRAYSCALE)
        if img is None or img.shape[:2] != (self.gh, self.gw):
            raise ValueError(f'Invalid nav2d bitmap: {self.png_path}')
        self.grid: np.ndarray = img
        self._wall_dist_m: np.ndarray | None = None

    @property
    def wall_dist_m(self) -> np.ndarray:
        if self._wall_dist_m is None:
            walk = (self.grid >= 2).astype(np.uint8)
            self._wall_dist_m = cv2.distanceTransform(walk, cv2.DIST_L2, 5) * float(self.cell_m)
        return self._wall_dist_m

    def map_to_rc(self, mx: float, my: float) -> tuple[int, int]:
        wx = float(mx) / self.scale + self.ox
        wz = float(my) / self.scale + self.oz
        c = int(round((wx - self.xmin) / self.cell_m))
        r = int(round((wz - self.zmin) / self.cell_m))
        return r, c

    def rc_to_map(self, r: float, c: float) -> Point2D:
        wx = self.xmin + float(c) * self.cell_m
        wz = self.zmin + float(r) * self.cell_m
        mx = (wx - self.ox) * self.scale
        my = (wz - self.oz) * self.scale
        return (mx, my)

    def in_bounds_rc(self, r: int, c: int) -> bool:
        return 0 <= r < self.gh and 0 <= c < self.gw

    def in_bounds_map(self, mx: float, my: float) -> bool:
        r, c = self.map_to_rc(mx, my)
        return self.in_bounds_rc(r, c)

    def state_at_map(self, mx: float, my: float) -> int:
        r, c = self.map_to_rc(mx, my)
        if not self.in_bounds_rc(r, c):
            return 0
        return int(self.grid[r, c])

    def wall_dist_at_map(self, mx: float, my: float) -> float:
        r, c = self.map_to_rc(mx, my)
        if not self.in_bounds_rc(r, c):
            return 0.0
        return float(self.wall_dist_m[r, c])

    def snap_to_walkable_rc(
        self,
        r0: int,
        c0: int,
        *,
        max_rad_m: float = 28.0,
        min_state: int = 3,
        min_wall_m: float = 1.0,
    ) -> tuple[int, int] | None:
        r0 = max(0, min(self.gh - 1, int(r0)))
        c0 = max(0, min(self.gw - 1, int(c0)))
        wd = self.wall_dist_m
        if int(self.grid[r0, c0]) >= min_state and float(wd[r0, c0]) >= min_wall_m:
            return (r0, c0)
        max_rad = max(2, int(round(max_rad_m / self.cell_m)))
        for req_state, req_wd in ((min_state, min_wall_m), (min_state, 0.0), (2, 0.0)):
            for rad in range(1, max_rad + 1):
                r_lo = max(0, r0 - rad)
                r_hi = min(self.gh - 1, r0 + rad)
                c_lo = max(0, c0 - rad)
                c_hi = min(self.gw - 1, c0 + rad)
                # 仅扫描外圈
                for cc in range(c_lo, c_hi + 1):
                    for rr in (r_lo, r_hi):
                        if int(self.grid[rr, cc]) >= req_state and float(wd[rr, cc]) >= req_wd:
                            return (rr, cc)
                for rr in range(r_lo + 1, r_hi):
                    for cc in (c_lo, c_hi):
                        if int(self.grid[rr, cc]) >= req_state and float(wd[rr, cc]) >= req_wd:
                            return (rr, cc)
        return None

    def segment_is_clear(
        self,
        a: Point2D,
        b: Point2D,
        *,
        hard_polys: Sequence[Sequence[Sequence[float]]] = (),
        margin_u: float = 0.0,
        min_state: int = 2,
        min_wall_m: float = 1.1,
    ) -> bool:
        for hp in hard_polys:
            if segment_intersects_polygon(a, b, hp, margin_u=margin_u):
                return False
        ra, ca = self.map_to_rc(a[0], a[1])
        rb, cb = self.map_to_rc(b[0], b[1])
        steps = max(2, int(math.ceil(math.hypot(rb - ra, cb - ca) * 2.2)))
        wd = self.wall_dist_m
        prev_r, prev_c = ra, ca
        for i in range(steps + 1):
            t = i / steps
            rr = int(round(ra + (rb - ra) * t))
            cc = int(round(ca + (cb - ca) * t))
            if not self.in_bounds_rc(rr, cc):
                return False
            if int(self.grid[rr, cc]) < min_state:
                return False
            # 防止对角步进跳过 1px 宽的悬崖缝隙
            if rr != prev_r and cc != prev_c:
                if int(self.grid[rr, prev_c]) < min_state or int(self.grid[prev_r, cc]) < min_state:
                    return False
            if 0 < i < steps and float(wd[rr, cc]) < min_wall_m:
                return False
            prev_r, prev_c = rr, cc
        return True

    def find_path(
        self,
        start: Point2D,
        goal: Point2D,
        *,
        hard_fences: Any = None,
        max_seg_m: float = 16.0,
        clearance_m: float = 1.6,
        prefer_road: bool = True,
        avoid_ledge_weight: float = 3.2,
        units_per_meter: float = 3.2768,
    ) -> list[Point2D]:
        """基于 5 状态 2D 导航位图 + 用户硬围栏执行局部 ROI 8 邻域 A* 寻路。"""
        sx, sy = float(start[0]), float(start[1])
        gx, gy = float(goal[0]), float(goal[1])
        upm = max(0.5, float(units_per_meter or 3.2768))
        dist_m = math.hypot(gx - sx, gy - sy) / upm
        if dist_m < 1.5:
            return [(round(sx, 2), round(sy, 2)), (round(gx, 2), round(gy, 2))]

        hard_polys = extract_hard_fence_polygons(hard_fences)
        margin_u = max(0.5, float(clearance_m)) * upm

        if dist_m <= 14.0 and self.segment_is_clear(
            (sx, sy), (gx, gy),
            hard_polys=hard_polys, margin_u=margin_u,
            min_state=3, min_wall_m=max(1.2, clearance_m * 0.8),
        ):
            return [(round(sx, 2), round(sy, 2)), (round(gx, 2), round(gy, 2))]

        sr0, sc0 = self.map_to_rc(sx, sy)
        gr0, gc0 = self.map_to_rc(gx, gy)
        snapped_s = self.snap_to_walkable_rc(sr0, sc0, max_rad_m=30.0, min_state=3, min_wall_m=0.8)
        snapped_g = self.snap_to_walkable_rc(gr0, gc0, max_rad_m=30.0, min_state=3, min_wall_m=0.8)
        if snapped_s is None or snapped_g is None:
            return [(round(sx, 2), round(sy, 2)), (round(gx, 2), round(gy, 2))]
        sr_g, sc_g = snapped_s
        gr_g, gc_g = snapped_g

        pad_cells = max(35, min(180, int(round(max(55.0, dist_m * 0.45) / self.cell_m))))
        r_min = max(0, min(sr_g, gr_g) - pad_cells)
        r_max = min(self.gh - 1, max(sr_g, gr_g) + pad_cells)
        c_min = max(0, min(sc_g, gc_g) - pad_cells)
        c_max = min(self.gw - 1, max(sc_g, gc_g) + pad_cells)

        sub = self.grid[r_min:r_max + 1, c_min:c_max + 1].copy()
        h, w = sub.shape

        # 叠加用户手动硬围栏（作为最高优先级禁行覆盖层）
        if hard_polys:
            hf_mask = np.zeros((h, w), dtype=np.uint8)
            for hp in hard_polys:
                pts_rc = []
                for p in hp:
                    pr, pc = self.map_to_rc(float(p[0]), float(p[1]))
                    pts_rc.append([pc - c_min, pr - r_min])
                cv2.fillPoly(hf_mask, [np.array(pts_rc, dtype=np.int32)], 1)
            inf_px = max(1, int(round(clearance_m / self.cell_m)))
            k = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (inf_px * 2 + 1, inf_px * 2 + 1))
            hf_mask = cv2.dilate(hf_mask, k)
            sub[hf_mask > 0] = 0

        # 构造局部代价栅格
        blocked = (sub < 2).astype(np.uint8)
        local_wd = cv2.distanceTransform((blocked == 0).astype(np.uint8), cv2.DIST_L2, 3) * float(self.cell_m)
        cost_grid = np.ones((h, w), dtype=np.float32)
        if prefer_road:
            cost_grid[sub == 4] = 0.62
        cost_grid[sub == 2] = max(1.5, float(avoid_ledge_weight))
        near_m = max(1.8, float(clearance_m) + 1.2)
        near_wall = (local_wd > 0.0) & (local_wd < near_m)
        cost_grid[near_wall] += (near_m - local_wd[near_wall]) * 0.75

        sr, sc = sr_g - r_min, sc_g - c_min
        gr, gc = gr_g - r_min, gc_g - c_min
        # 若起/终点被硬围栏微膨胀压住，优先吸附到局部最近未封锁格，避免形成 1px 孤岛导致 A* 失败退化为穿墙直线
        def _snap_local_open(r0: int, c0: int, max_rad: int = 12) -> tuple[int, int]:
            if not blocked[r0, c0]:
                return (r0, c0)
            for rad in range(1, max_rad + 1):
                r_lo = max(0, r0 - rad)
                r_hi = min(h - 1, r0 + rad)
                c_lo = max(0, c0 - rad)
                c_hi = min(w - 1, c0 + rad)
                for cc in range(c_lo, c_hi + 1):
                    for rr in (r_lo, r_hi):
                        if not blocked[rr, cc]:
                            return (rr, cc)
                for rr in range(r_lo + 1, r_hi):
                    for cc in (c_lo, c_hi):
                        if not blocked[rr, cc]:
                            return (rr, cc)
            blocked[r0, c0] = 0
            return (r0, c0)

        sr, sc = _snap_local_open(sr, sc)
        gr, gc = _snap_local_open(gr, gc)

        nbrs = (
            (-1, 0, 1.0), (1, 0, 1.0), (0, -1, 1.0), (0, 1, 1.0),
            (-1, -1, 1.4142), (-1, 1, 1.4142), (1, -1, 1.4142), (1, 1, 1.4142),
        )
        g_score = np.full((h, w), np.inf, dtype=np.float32)
        g_score[sr, sc] = 0.0
        parent_r = np.full((h, w), -1, dtype=np.int16)
        parent_c = np.full((h, w), -1, dtype=np.int16)
        closed = np.zeros((h, w), dtype=np.uint8)

        h_scale = 0.62 if prefer_road else 1.0

        def _heur(r: int, c: int) -> float:
            dr = abs(r - gr)
            dc = abs(c - gc)
            return (max(dr, dc) + 0.4142 * min(dr, dc)) * h_scale

        pq: list[tuple[float, int, int]] = [(_heur(sr, sc), sr, sc)]
        found = False
        while pq:
            _f, r, c = heapq.heappop(pq)
            if closed[r, c]:
                continue
            closed[r, c] = 1
            if r == gr and c == gc:
                found = True
                break
            base_g = float(g_score[r, c])
            for dr, dc, step in nbrs:
                rr, cc = r + dr, c + dc
                if not (0 <= rr < h and 0 <= cc < w) or closed[rr, cc] or blocked[rr, cc]:
                    continue
                if dr != 0 and dc != 0 and (blocked[r + dr, c] or blocked[r, c + dc]):
                    continue
                ng_val = base_g + step * float(cost_grid[rr, cc])
                if ng_val < g_score[rr, cc]:
                    g_score[rr, cc] = ng_val
                    parent_r[rr, cc] = r
                    parent_c[rr, cc] = c
                    heapq.heappush(pq, (ng_val + _heur(rr, cc), rr, cc))

        if not found:
            return [(round(sx, 2), round(sy, 2)), (round(gx, 2), round(gy, 2))]

        raw_rc: list[tuple[int, int]] = []
        cr, cc = gr, gc
        while cr >= 0 and cc >= 0:
            raw_rc.append((cr + r_min, cc + c_min))
            if cr == sr and cc == sc:
                break
            pr, pc = int(parent_r[cr, cc]), int(parent_c[cr, cc])
            cr, cc = pr, pc
        raw_rc.reverse()

        pts: list[Point2D] = [(sx, sy)]
        for r, c in raw_rc[1:-1]:
            pts.append(self.rc_to_map(r, c))
        pts.append((gx, gy))

        # 视线拉直（要求不穿过不可走区、水域或硬围栏，且保持安全贴墙距）
        max_seg_u = max(6.0, float(max_seg_m)) * upm
        pulled: list[Point2D] = [pts[0]]
        i = 0
        n_pts = len(pts)
        while i < n_pts - 1:
            best_j = i + 1
            for j in range(n_pts - 1, i + 1, -1):
                if math.hypot(pts[j][0] - pts[i][0], pts[j][1] - pts[i][1]) > max_seg_u * 1.4:
                    continue
                if self.segment_is_clear(
                    pts[i], pts[j],
                    hard_polys=hard_polys, margin_u=margin_u * 0.85,
                    min_state=2, min_wall_m=max(1.0, clearance_m * 0.72),
                ):
                    best_j = j
                    break
            pulled.append(pts[best_j])
            i = best_j

        final: list[Point2D] = [(round(pulled[0][0], 2), round(pulled[0][1], 2))]
        for a, b in zip(pulled, pulled[1:]):
            d = math.hypot(b[0] - a[0], b[1] - a[1])
            if d > max_seg_u:
                steps = max(2, int(math.ceil(d / max_seg_u)))
                for k in range(1, steps):
                    t = k / steps
                    final.append((round(a[0] + (b[0] - a[0]) * t, 2), round(a[1] + (b[1] - a[1]) * t, 2)))
            final.append((round(b[0], 2), round(b[1], 2)))
        return final


def get_official_nav2d(root: Path | None, map_id: str | None) -> OfficialNav2D | None:
    if root is None or not map_id:
        return None
    key = (str(Path(root).resolve()), str(map_id))
    if key in _OFFICIAL_NAV2D_CACHE:
        return _OFFICIAL_NAV2D_CACHE[key]
    nav2d_dir = _find_nav2d_dir(Path(root))
    if nav2d_dir is None:
        _OFFICIAL_NAV2D_CACHE[key] = None
        return None
    png_p = nav2d_dir / f'nav2d_{map_id}.png'
    json_p = nav2d_dir / f'nav2d_{map_id}.json'
    if not (png_p.is_file() and json_p.is_file()):
        _OFFICIAL_NAV2D_CACHE[key] = None
        return None
    try:
        meta = json.loads(json_p.read_text(encoding='utf-8'))
        inst = OfficialNav2D(png_p, meta)
    except Exception:
        inst = None
    _OFFICIAL_NAV2D_CACHE[key] = inst
    return inst


def build_terrain_soft_fence(
    root: Path | None,
    map_id: str | None,
    seed_points: Sequence[Sequence[float]],
    *,
    radius_m: float = 24.0,
    hard_fences: Any = None,
    units_per_meter: float = 3.2768,
) -> tuple[list[list[float]], Point2D]:
    """基于 2D 导航位图做地形贴合洪水填充，生成贴合可走区域的不规则软围栏及安全锚点。

    遇崖壁、水域、空气墙、陡峭台阶与用户硬围栏自动收边；无位图时自动退化为正多边形/凸包。
    """
    upm = max(0.5, float(units_per_meter or 3.2768))
    pts_xy = [(float(p[0]), float(p[1])) for p in seed_points if len(p) >= 2]
    if not pts_xy:
        return [], (0.0, 0.0)
    cx = sum(p[0] for p in pts_xy) / len(pts_xy)
    cy = sum(p[1] for p in pts_xy) / len(pts_xy)
    max_r = max((math.hypot(p[0] - cx, p[1] - cy) for p in pts_xy), default=0.0)
    eff_r_m = max(14.0, min(65.0, max(float(radius_m), max_r / upm + 12.0)))

    nav2d = get_official_nav2d(root, map_id)
    if nav2d is None:
        if len(pts_xy) >= 3:
            sample_pts = []
            for px, py in pts_xy:
                for k in range(6):
                    ang = (2.0 * math.pi * k) / 6.0
                    sample_pts.append([px + 14.0 * upm * math.cos(ang), py + 14.0 * upm * math.sin(ang)])
            hull = cv2.convexHull(np.array(sample_pts, dtype=np.float32))
            peri = cv2.arcLength(hull, True)
            approx = cv2.approxPolyDP(hull, max(2.0, peri * 0.03), True)
            poly = sanitize_polygon([[float(p[0][0]), float(p[0][1])] for p in approx], max_points=16)
            if len(poly) >= 4:
                return poly, (round(cx, 2), round(cy, 2))
        return make_regular_polygon(cx, cy, eff_r_m * upm, sides=8), (round(cx, 2), round(cy, 2))

    # 1) 定位局部 ROI 与合法种子格
    seed_rcs: list[tuple[int, int]] = []
    for px, py in pts_xy:
        r0, c0 = nav2d.map_to_rc(px, py)
        sn = nav2d.snap_to_walkable_rc(r0, c0, max_rad_m=20.0, min_state=3, min_wall_m=1.0)
        if sn is not None:
            seed_rcs.append(sn)
    if not seed_rcs:
        return make_regular_polygon(cx, cy, eff_r_m * upm, sides=8), (round(cx, 2), round(cy, 2))

    pad_cells = max(20, int(round((eff_r_m + 18.0) / nav2d.cell_m)))
    r_min = max(0, min(r for r, _ in seed_rcs) - pad_cells)
    r_max = min(nav2d.gh - 1, max(r for r, _ in seed_rcs) + pad_cells)
    c_min = max(0, min(c for _, c in seed_rcs) - pad_cells)
    c_max = min(nav2d.gw - 1, max(c for _, c in seed_rcs) + pad_cells)

    sub = nav2d.grid[r_min:r_max + 1, c_min:c_max + 1].copy()
    h, w = sub.shape
    hard_polys = extract_hard_fence_polygons(hard_fences)
    if hard_polys:
        hf_mask = np.zeros((h, w), dtype=np.uint8)
        for hp in hard_polys:
            pts_rc = []
            for p in hp:
                pr, pc = nav2d.map_to_rc(float(p[0]), float(p[1]))
                pts_rc.append([pc - c_min, pr - r_min])
            cv2.fillPoly(hf_mask, [np.array(pts_rc, dtype=np.int32)], 1)
        sub[hf_mask > 0] = 0

    # 2) 在所有可走地面 (state >= 2：道路/平地/可走缓坡) 上以每个刷新点为种子做 8 邻域欧氏测地距离洪水填充：
    #    只遇真实障碍(0)、水域(1)与硬围栏才收边，不再被 1~2 格宽的缓坡/路沿(state=2)切出细长豁口；
    #    缓坡(state=2)给予 1.35x 略高步进代价，既能顺畅跨过小土坡包住整片空地，又不会顺着陡坡无限漫出去
    max_walk_m = max(14.0, min(22.0, float(radius_m) * 0.78))
    max_dist_cells = max(8.0, float(max_walk_m) / nav2d.cell_m)

    def _flood(min_st: int) -> np.ndarray:
        dist_g = np.full((h, w), np.inf, dtype=np.float32)
        pq_f: list[tuple[float, int, int]] = []
        for gr, gc in seed_rcs:
            lr, lc = gr - r_min, gc - c_min
            if 0 <= lr < h and 0 <= lc < w and int(sub[lr, lc]) >= min_st and dist_g[lr, lc] > 0.0:
                dist_g[lr, lc] = 0.0
                heapq.heappush(pq_f, (0.0, lr, lc))
        nbrs8 = (
            (-1, 0, 1.0), (1, 0, 1.0), (0, -1, 1.0), (0, 1, 1.0),
            (-1, -1, 1.4142), (-1, 1, 1.4142), (1, -1, 1.4142), (1, 1, 1.4142),
        )
        while pq_f:
            d, r, c = heapq.heappop(pq_f)
            if d > dist_g[r, c] or d >= max_dist_cells:
                continue
            for dr, dc, step in nbrs8:
                rr, cc = r + dr, c + dc
                if not (0 <= rr < h and 0 <= cc < w):
                    continue
                st_n = int(sub[rr, cc])
                if st_n < min_st:
                    continue
                if dr != 0 and dc != 0 and (int(sub[r + dr, c]) < min_st or int(sub[r, c + dc]) < min_st):
                    continue
                nd = d + step * (1.35 if st_n == 2 else 1.0)
                if nd <= max_dist_cells and nd < dist_g[rr, cc]:
                    dist_g[rr, cc] = nd
                    heapq.heappush(pq_f, (nd, rr, cc))
        return (dist_g <= max_dist_cells).astype(np.uint8)

    zone_mask = _flood(2)
    area_m2 = float(np.count_nonzero(zone_mask)) * (nav2d.cell_m ** 2)
    min_st_used = 2

    if not np.any(zone_mask):
        mx0, my0 = nav2d.rc_to_map(seed_rcs[0][0], seed_rcs[0][1])
        return make_regular_polygon(mx0, my0, eff_r_m * upm, sides=8), (round(mx0, 2), round(my0, 2))

    # 仅在靠近真实障碍/崖壁/水域/硬围栏的一侧轻微退让 ~1.5m（开阔一侧保持完整漫水范围不内缩），
    # 让软围栏既尽可能包裹可达区，又离障碍略留一点安全余量
    obs_free = (sub >= min_st_used).astype(np.uint8)
    obs_dist_m = cv2.distanceTransform(obs_free, cv2.DIST_L2, 5) * float(nav2d.cell_m)
    pulled_mask = zone_mask.copy()
    for clear_m in (1.5, 0.8):
        cand = ((zone_mask > 0) & (obs_dist_m >= clear_m)).astype(np.uint8)
        if float(np.count_nonzero(cand)) * (nav2d.cell_m ** 2) >= max(90.0, area_m2 * 0.55):
            pulled_mask = cand
            break

    # 轻微开运算削掉沿窄缝伸出去的细长“触角”，再闭运算抹平小凹坑
    k_open = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (5, 5))
    opened = cv2.morphologyEx(pulled_mask, cv2.MORPH_OPEN, k_open)
    if float(np.count_nonzero(opened)) * (nav2d.cell_m ** 2) >= max(80.0, area_m2 * 0.45):
        pulled_mask = opened

    # 严格确保簇内每一个选中刷新点都被包进软围栏：先为每个刷新点补一个 3.5m 安全保护核，再将分裂的种子连通块连成一体
    seed_rad_px = max(2, int(round(3.5 / nav2d.cell_m)))
    for gr, gc in seed_rcs:
        lr, lc = gr - r_min, gc - c_min
        if 0 <= lr < h and 0 <= lc < w:
            cv2.circle(pulled_mask, (lc, lr), seed_rad_px, 1, -1)
    pulled_mask[sub < 2] = 0
    for gr, gc in seed_rcs:
        lr, lc = gr - r_min, gc - c_min
        if 0 <= lr < h and 0 <= lc < w:
            pulled_mask[lr, lc] = 1

    # 若有多个刷新点，用细桥连结其相邻种子点，防止外轮廓只包住其中一部分刷新点
    if len(seed_rcs) >= 2:
        pts_local = [(gc - c_min, gr - r_min) for gr, gc in seed_rcs]
        for i in range(len(pts_local) - 1):
            cv2.line(pulled_mask, pts_local[i], pts_local[i + 1], 1, max(2, int(round(2.5 / nav2d.cell_m))))

    # 仅保留包含刷新点种子的连通块
    num_l, lbl_m, st_m, _ = cv2.connectedComponentsWithStats(pulled_mask, connectivity=4)
    if num_l > 2:
        seed_lbls: set[int] = set()
        for gr, gc in seed_rcs:
            lr, lc = gr - r_min, gc - c_min
            if 0 <= lr < h and 0 <= lc < w and lbl_m[lr, lc] > 0:
                seed_lbls.add(int(lbl_m[lr, lc]))
        if seed_lbls:
            keep = np.zeros_like(pulled_mask)
            for lb in seed_lbls:
                keep[lbl_m == lb] = 1
            pulled_mask = keep

    k3 = np.ones((3, 3), dtype=np.uint8)
    smooth = cv2.morphologyEx(pulled_mask, cv2.MORPH_CLOSE, k3)
    smooth[sub < 2] = 0
    for gr, gc in seed_rcs:
        lr, lc = gr - r_min, gc - c_min
        if 0 <= lr < h and 0 <= lc < w:
            smooth[lr, lc] = 1

    contours, _ = cv2.findContours(smooth, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_NONE)
    if not contours:
        mx0, my0 = nav2d.rc_to_map(seed_rcs[0][0], seed_rcs[0][1])
        return make_regular_polygon(mx0, my0, eff_r_m * upm, sides=8), (round(mx0, 2), round(my0, 2))

    best_cnt = max(contours, key=cv2.contourArea)
    peri = cv2.arcLength(best_cnt, True)
    eps = max(1.2, peri * 0.018)
    approx = cv2.approxPolyDP(best_cnt, eps, True)
    if len(approx) > 22:
        approx = cv2.approxPolyDP(best_cnt, peri * 0.032, True)
    elif len(approx) < 5:
        approx = cv2.approxPolyDP(best_cnt, max(0.6, peri * 0.009), True)

    soft_poly: list[list[float]] = []
    for p in approx:
        mx, my = nav2d.rc_to_map(int(p[0][1]) + r_min, int(p[0][0]) + c_min)
        soft_poly.append([round(mx, 2), round(my, 2)])
    soft_poly = sanitize_polygon(soft_poly, max_points=24)
    if len(soft_poly) < 3:
        soft_poly = make_regular_polygon(cx, cy, eff_r_m * upm, sides=8)

    # 锚点优先紧贴实际奇波刷新点质心，只要距围栏/障碍边界 >= 2.5m 就不把航点拉偏到空地远处
    dist_in = cv2.distanceTransform(smooth, cv2.DIST_L2, 5)
    max_d = float(dist_in.max())
    if max_d >= 1.0:
        safe_d = min(2.5 / nav2d.cell_m, max_d * 0.55)
        ys_s, xs_s = np.where(dist_in >= safe_d)
        if len(ys_s) == 0:
            ys_s, xs_s = np.where(dist_in >= max_d * 0.5)
        ar_c = sum(r - r_min for r, _ in seed_rcs) / len(seed_rcs)
        ac_c = sum(c - c_min for _, c in seed_rcs) / len(seed_rcs)
        best_k = int(np.argmin((ys_s - ar_c) ** 2 + (xs_s - ac_c) ** 2))
        ax, ay = nav2d.rc_to_map(int(ys_s[best_k]) + r_min, int(xs_s[best_k]) + c_min)
        anchor_xy = (round(ax, 2), round(ay, 2))
    else:
        ax, ay = nav2d.rc_to_map(seed_rcs[0][0], seed_rcs[0][1])
        anchor_xy = (round(ax, 2), round(ay, 2))

    return soft_poly, anchor_xy


# ---------------------------------------------------------------------------
# 1. 多边形基础几何
# ---------------------------------------------------------------------------

def sanitize_polygon(raw: Any, *, max_points: int = 96) -> list[list[float]]:
    """清洗多边形顶点列表为 [[x, y], ...]，剔除无效点与连续重复点。"""
    if not isinstance(raw, (list, tuple)):
        return []
    out: list[list[float]] = []
    for item in raw:
        if isinstance(item, dict):
            x, y = item.get('x'), item.get('y')
        elif isinstance(item, (list, tuple)) and len(item) >= 2:
            x, y = item[0], item[1]
        else:
            continue
        if isinstance(x, bool) or isinstance(y, bool):
            continue
        try:
            fx, fy = float(x), float(y)
        except (TypeError, ValueError):
            continue
        if not (math.isfinite(fx) and math.isfinite(fy)):
            continue
        if out and math.hypot(fx - out[-1][0], fy - out[-1][1]) < 0.25:
            continue
        out.append([round(fx, 2), round(fy, 2)])
        if len(out) >= max_points:
            break
    if len(out) >= 2 and math.hypot(out[0][0] - out[-1][0], out[0][1] - out[-1][1]) < 0.25:
        out.pop()
    return out


def make_regular_polygon(cx: float, cy: float, radius_u: float, sides: int = 8) -> list[list[float]]:
    """围绕中心生成正多边形（用于旧圆形围栏无损升级与新建默认软围栏）。"""
    n = max(4, min(24, int(sides)))
    r = max(4.0, float(radius_u))
    pts: list[list[float]] = []
    for i in range(n):
        ang = (2.0 * math.pi * i) / n - math.pi / 2.0
        pts.append([round(cx + r * math.cos(ang), 2), round(cy + r * math.sin(ang), 2)])
    return pts


def ensure_soft_polygon(
    cx: float,
    cy: float,
    radius_m: float,
    units_per_meter: float = 3.2768,
    soft_fence: Sequence[Sequence[float]] | None = None,
) -> list[list[float]]:
    """优先使用已有多边形软围栏；缺失时按圆形半径无损转为正 8 边形。"""
    cleaned = sanitize_polygon(soft_fence)
    if len(cleaned) >= 3:
        return cleaned
    r_m = max(8.0, float(radius_m or 22.0))
    return make_regular_polygon(float(cx), float(cy), r_m * float(units_per_meter or 3.2768), sides=8)


def point_in_polygon(x: float, y: float, poly: Sequence[Sequence[float]]) -> bool:
    """射线法判断点是否在多边形内部（含边界容差）。"""
    n = len(poly)
    if n < 3:
        return False
    inside = False
    x0, y0 = float(poly[-1][0]), float(poly[-1][1])
    for i in range(n):
        x1, y1 = float(poly[i][0]), float(poly[i][1])
        if ((y1 > y) != (y0 > y)):
            denom = (y0 - y1) if abs(y0 - y1) > 1e-12 else 1e-12
            x_int = x1 + (y - y1) * (x0 - x1) / denom
            if x < x_int:
                inside = not inside
        x0, y0 = x1, y1
    return inside


def _dist_point_to_segment(px: float, py: float, ax: float, ay: float, bx: float, by: float) -> tuple[float, float, float]:
    dx, dy = bx - ax, by - ay
    l2 = dx * dx + dy * dy
    if l2 <= 1e-9:
        return ax, ay, math.hypot(px - ax, py - ay)
    t = max(0.0, min(1.0, ((px - ax) * dx + (py - ay) * dy) / l2))
    qx, qy = ax + t * dx, ay + t * dy
    return qx, qy, math.hypot(px - qx, py - qy)


def nearest_point_on_polygon(px: float, py: float, poly: Sequence[Sequence[float]]) -> tuple[float, float, float]:
    """返回多边形边界上距点 (px, py) 最近的 (nx, ny, dist)。"""
    n = len(poly)
    if n == 0:
        return px, py, 0.0
    if n == 1:
        ax, ay = float(poly[0][0]), float(poly[0][1])
        return ax, ay, math.hypot(px - ax, py - ay)
    best_x, best_y, best_d = float(poly[0][0]), float(poly[0][1]), float('inf')
    for i in range(n):
        ax, ay = float(poly[i][0]), float(poly[i][1])
        bx, by = float(poly[(i + 1) % n][0]), float(poly[(i + 1) % n][1])
        qx, qy, d = _dist_point_to_segment(px, py, ax, ay, bx, by)
        if d < best_d:
            best_x, best_y, best_d = qx, qy, d
    return best_x, best_y, best_d


def polygon_centroid(poly: Sequence[Sequence[float]]) -> Point2D:
    """多边形面积质心（退化时回退顶点均值）。"""
    n = len(poly)
    if n == 0:
        return (0.0, 0.0)
    if n < 3:
        return (sum(float(p[0]) for p in poly) / n, sum(float(p[1]) for p in poly) / n)
    area2 = 0.0
    cx = 0.0
    cy = 0.0
    for i in range(n):
        x0, y0 = float(poly[i][0]), float(poly[i][1])
        x1, y1 = float(poly[(i + 1) % n][0]), float(poly[(i + 1) % n][1])
        cross = x0 * y1 - x1 * y0
        area2 += cross
        cx += (x0 + x1) * cross
        cy += (y0 + y1) * cross
    if abs(area2) < 1e-6:
        return (sum(float(p[0]) for p in poly) / n, sum(float(p[1]) for p in poly) / n)
    return (cx / (3.0 * area2), cy / (3.0 * area2))


def _ccw(ax: float, ay: float, bx: float, by: float, cx: float, cy: float) -> float:
    return (bx - ax) * (cy - ay) - (by - ay) * (cx - ax)


def _segments_intersect(a: Point2D, b: Point2D, c: Point2D, d: Point2D) -> bool:
    ax, ay = a
    bx, by = b
    cx, cy = c
    dx, dy = d
    if max(ax, bx) < min(cx, dx) - 1e-6 or max(cx, dx) < min(ax, bx) - 1e-6:
        return False
    if max(ay, by) < min(cy, dy) - 1e-6 or max(cy, dy) < min(ay, by) - 1e-6:
        return False
    d1 = _ccw(ax, ay, bx, by, cx, cy)
    d2 = _ccw(ax, ay, bx, by, dx, dy)
    d3 = _ccw(cx, cy, dx, dy, ax, ay)
    d4 = _ccw(cx, cy, dx, dy, bx, by)
    if ((d1 > 0 and d2 < 0) or (d1 < 0 and d2 > 0)) and ((d3 > 0 and d4 < 0) or (d3 < 0 and d4 > 0)):
        return True
    return False


def segment_intersects_polygon(a: Point2D, b: Point2D, poly: Sequence[Sequence[float]], *, margin_u: float = 0.0) -> bool:
    """检查线段 ab 是否穿过或侵入障碍多边形（可选安全膨胀距离 margin_u）。"""
    n = len(poly)
    if n < 3:
        return False
    if point_in_polygon(a[0], a[1], poly) or point_in_polygon(b[0], b[1], poly):
        return True
    mx, my = (a[0] + b[0]) * 0.5, (a[1] + b[1]) * 0.5
    if point_in_polygon(mx, my, poly):
        return True
    for i in range(n):
        c = (float(poly[i][0]), float(poly[i][1]))
        d = (float(poly[(i + 1) % n][0]), float(poly[(i + 1) % n][1]))
        if _segments_intersect(a, b, c, d):
            return True
    if margin_u > 0.0:
        seg_len = math.hypot(b[0] - a[0], b[1] - a[1])
        steps = max(2, min(24, int(math.ceil(seg_len / max(margin_u, 1.0)))))
        for s in range(steps + 1):
            t = s / steps
            px = a[0] + (b[0] - a[0]) * t
            py = a[1] + (b[1] - a[1]) * t
            _, _, dist = nearest_point_on_polygon(px, py, poly)
            if dist < margin_u:
                return True
    return False


def extract_hard_fence_polygons(hard_fences: Any) -> list[list[list[float]]]:
    """从 farm_profile.hard_fences 或裸多边形列表提取所有有效硬围栏多边形。"""
    if not isinstance(hard_fences, (list, tuple)):
        return []
    polys: list[list[list[float]]] = []
    for item in hard_fences:
        if isinstance(item, dict):
            pts = sanitize_polygon(item.get('points') or item.get('polygon'))
        else:
            pts = sanitize_polygon(item)
        if len(pts) >= 3:
            polys.append(pts)
    return polys


# ---------------------------------------------------------------------------
# 2. 软围栏安全 40% 内缩巡逻环线（支持凹多边形 + 硬围栏避让）
# ---------------------------------------------------------------------------

def generate_inset_patrol_loop(
    soft_fence: Sequence[Sequence[float]],
    *,
    inset_ratio: float = 0.40,
    hard_fences: Any = None,
    units_per_meter: float = 3.2768,
    root: Path | None = None,
    map_id: str | None = None,
) -> list[list[float]]:
    """基于距离变换生成安全内缩巡逻环线（默认往内缩 40%）。

    相比简单按中心缩放，该方法对 L 形 / U 形 / 月牙形等凹多边形绝对安全：
    - 环线始终位于软围栏内部，绝不越界或自交；
    - 当存在 2D 导航位图时，自动剔除障碍、水域与陡峭攀爬坎，强制保持距墙 >= 2.0m 安全核心；
    - 自动扣除与硬围栏重叠的禁行区（含 1.5m 安全边距）；
    - 若软围栏过窄，自动降级收缩比例或退化为内部安全往返中轴线，并对相邻线段做防穿障校验。
    """
    poly = sanitize_polygon(soft_fence)
    if len(poly) < 3:
        return []
    upm = max(0.5, float(units_per_meter or 3.2768))
    ratio = max(0.05, min(0.85, float(inset_ratio)))
    hard_polys = extract_hard_fence_polygons(hard_fences)

    xs = [p[0] for p in poly]
    ys = [p[1] for p in poly]
    min_x, max_x = min(xs), max(xs)
    min_y, max_y = min(ys), max(ys)
    span_x = max(1.0, max_x - min_x)
    span_y = max(1.0, max_y - min_y)

    # 局部高精度栅格（约 0.5m/px，限制最大 320px 保证 <3ms）
    cell = max(0.5 * upm, max(span_x, span_y) / 280.0)
    cell_m = cell / upm
    pad = 4
    w = int(math.ceil(span_x / cell)) + pad * 2 + 2
    h = int(math.ceil(span_y / cell)) + pad * 2 + 2
    x0 = min_x - pad * cell
    y0 = min_y - pad * cell

    def _to_px(pts: Sequence[Sequence[float]]) -> np.ndarray:
        arr = np.empty((len(pts), 2), dtype=np.int32)
        for i, p in enumerate(pts):
            arr[i, 0] = int(round((float(p[0]) - x0) / cell))
            arr[i, 1] = int(round((float(p[1]) - y0) / cell))
        return arr

    mask = np.zeros((h, w), dtype=np.uint8)
    cv2.fillPoly(mask, [_to_px(poly)], 1)

    # 叠加 2D 导航位图：裁剪掉真实不可走区、水域与陡峭台阶
    nav2d = get_official_nav2d(root, map_id)
    if nav2d is not None:
        ys_g, xs_g = np.where(mask > 0)
        if len(xs_g) > 0:
            mx_arr = x0 + xs_g.astype(np.float64) * cell
            my_arr = y0 + ys_g.astype(np.float64) * cell
            wx_arr = mx_arr / nav2d.scale + nav2d.ox
            wz_arr = my_arr / nav2d.scale + nav2d.oz
            cc_arr = np.rint((wx_arr - nav2d.xmin) / nav2d.cell_m).astype(np.int32)
            rr_arr = np.rint((wz_arr - nav2d.zmin) / nav2d.cell_m).astype(np.int32)
            inb = (rr_arr >= 0) & (rr_arr < nav2d.gh) & (cc_arr >= 0) & (cc_arr < nav2d.gw)
            states = np.zeros(len(xs_g), dtype=np.uint8)
            states[inb] = nav2d.grid[rr_arr[inb], cc_arr[inb]]
            # 仅剔除真实不可走障碍(0)与水域(1)，保留可走缓坡/小坎(2)避免把完整空地切裂导致巡逻环绕不过去
            bad = states < 2
            mask[ys_g[bad], xs_g[bad]] = 0

    # 扣除硬围栏（带 1.5m 安全缓冲）
    if hard_polys:
        hard_mask = np.zeros((h, w), dtype=np.uint8)
        for hp in hard_polys:
            cv2.fillPoly(hard_mask, [_to_px(hp)], 1)
        inflate_px = max(1, int(round((1.5 * upm) / cell)))
        k = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (inflate_px * 2 + 1, inflate_px * 2 + 1))
        hard_mask = cv2.dilate(hard_mask, k)
        mask[hard_mask > 0] = 0

    if not np.any(mask):
        cx, cy = polygon_centroid(poly)
        if nav2d is not None:
            r0, c0 = nav2d.map_to_rc(cx, cy)
            sn = nav2d.snap_to_walkable_rc(r0, c0, max_rad_m=24.0, min_state=3, min_wall_m=1.2)
            if sn is not None:
                cx, cy = nav2d.rc_to_map(sn[0], sn[1])
        return [[round(cx, 2), round(cy, 2)]]

    # 仅保留面积最大的连通可走片，避免巡逻环线在两个隔海相望的碎片间跳来跳去
    num_lbl, lbl_img, stats, _ = cv2.connectedComponentsWithStats(mask, connectivity=4)
    if num_lbl > 2:
        areas = stats[1:, cv2.CC_STAT_AREA]
        best_lbl = 1 + int(np.argmax(areas))
        mask = (lbl_img == best_lbl).astype(np.uint8)

    dist = cv2.distanceTransform(mask, cv2.DIST_L2, 5)
    dist_m = dist * cell_m
    max_d_m = float(dist_m.max())
    if max_d_m < 0.8:
        ys_nz, xs_nz = np.where(mask > 0)
        cx = x0 + float(xs_nz.mean()) * cell
        cy = y0 + float(ys_nz.mean()) * cell
        return [[round(cx, 2), round(cy, 2)]]

    # 按期望内缩比例提取最大连通内缩轮廓（有位图时优先保底 >= 2.0m 贴墙距），过窄时逐级放宽
    best_contour = None
    min_safe_m = 2.0 if (nav2d is not None and max_d_m >= 2.6) else 0.8
    for try_ratio in (ratio, ratio * 0.70, ratio * 0.45, 0.20):
        thresh_m = max(min_safe_m, max_d_m * try_ratio)
        if thresh_m >= max_d_m * 0.95:
            thresh_m = max(0.6, max_d_m * 0.55)
        inner = (dist_m >= thresh_m).astype(np.uint8)
        contours, _ = cv2.findContours(inner, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_NONE)
        if not contours:
            continue
        c = max(contours, key=cv2.contourArea)
        area_m2 = float(cv2.contourArea(c)) * (cell_m ** 2)
        if area_m2 >= 18.0 and len(c) >= 8:
            best_contour = c
            break

    if best_contour is None:
        # 狭长走廊自动退化为安全中轴往返线（沿主轴取 2~3 个最安全内点）
        ys_nz, xs_nz = np.where(dist_m >= max(0.8, max_d_m * 0.55))
        if len(xs_nz) == 0:
            cx, cy = polygon_centroid(poly)
            return [[round(cx, 2), round(cy, 2)]]
        pts_rc = np.column_stack([xs_nz, ys_nz]).astype(np.float32)
        mean = pts_rc.mean(axis=0)
        centered = pts_rc - mean
        cov = np.cov(centered.T) if len(pts_rc) >= 2 else np.eye(2)
        eigvals, eigvecs = np.linalg.eigh(cov)
        axis = eigvecs[:, int(np.argmax(eigvals))]
        proj = centered @ axis
        i_min = int(np.argmin(proj))
        i_max = int(np.argmax(proj))
        p_a = (round(x0 + float(xs_nz[i_min]) * cell, 2), round(y0 + float(ys_nz[i_min]) * cell, 2))
        p_b = (round(x0 + float(xs_nz[i_max]) * cell, 2), round(y0 + float(ys_nz[i_max]) * cell, 2))
        if math.hypot(p_b[0] - p_a[0], p_b[1] - p_a[1]) / upm < 4.0:
            return [[p_a[0], p_a[1]]]
        spine: list[list[float]] = [[p_a[0], p_a[1]], [p_b[0], p_b[1]]]
        if nav2d is not None and not nav2d.segment_is_clear(
            p_a, p_b, hard_polys=hard_polys, margin_u=1.2 * upm, min_state=2, min_wall_m=1.0
        ):
            mid_path = nav2d.find_path(
                p_a, p_b, hard_fences=hard_fences, max_seg_m=10.0, clearance_m=1.4, units_per_meter=upm
            )
            if len(mid_path) >= 2:
                spine = [[round(pt[0], 2), round(pt[1], 2)] for pt in mid_path]
        return sanitize_polygon(spine, max_points=12)

    peri = cv2.arcLength(best_contour, True)
    eps = max(1.0, peri * 0.025)
    approx = cv2.approxPolyDP(best_contour, eps, True)
    # 保证顶点数落在 5~16 之间，既顺滑又方便拖拽
    if len(approx) < 5:
        approx = cv2.approxPolyDP(best_contour, max(0.5, peri * 0.01), True)
    elif len(approx) > 16:
        approx = cv2.approxPolyDP(best_contour, peri * 0.045, True)

    pts: list[list[float]] = []
    for p in approx:
        px = x0 + float(p[0][0]) * cell
        py = y0 + float(p[0][1]) * cell
        pts.append([round(px, 2), round(py, 2)])
    pts = sanitize_polygon(pts, max_points=20)

    # 校验巡逻环线相邻边是否切过凹障碍；若切过则用 2D A* 自动补中间安全拐点
    if nav2d is not None and len(pts) >= 3:
        safe_pts: list[list[float]] = []
        n_loop = len(pts)
        for i in range(n_loop):
            a = (pts[i][0], pts[i][1])
            b = (pts[(i + 1) % n_loop][0], pts[(i + 1) % n_loop][1])
            safe_pts.append([a[0], a[1]])
            if not nav2d.segment_is_clear(
                a, b, hard_polys=hard_polys, margin_u=1.1 * upm, min_state=2, min_wall_m=1.0
            ):
                detour = nav2d.find_path(
                    a, b, hard_fences=hard_fences, max_seg_m=10.0, clearance_m=1.4, units_per_meter=upm
                )
                for mid in detour[1:-1]:
                    safe_pts.append([round(mid[0], 2), round(mid[1], 2)])
        pts = sanitize_polygon(safe_pts, max_points=28)
    return pts


# ---------------------------------------------------------------------------
# 3. 基于 2D 5状态导航图（或可选 3D Mesh）一键生成可编辑硬围栏（裁剪 + 抽稀 + 去噪）
# ---------------------------------------------------------------------------

def generate_hard_fences_from_mesh(
    root: Path,
    map_id: str,
    focus_points: Sequence[Sequence[float]],
    *,
    buffer_m: float = 140.0,
    min_area_m2: float = 22.0,
    max_polygons: int = 36,
) -> dict[str, Any]:
    """优先从 2D 5状态导航位图提取线路周边障碍物并抽稀为可编辑硬围栏多边形（无 2D 位图时可选回退 3D Mesh）。"""
    nav2d = get_official_nav2d(root, map_id)
    mesh_nav = None
    if nav2d is None:
        try:
            from src.map.shiny_plus import _load_nav
            mesh_nav = _load_nav(root, map_id)
        except Exception:
            mesh_nav = None

    if nav2d is None and mesh_nav is None:
        return {
            'ok': False,
            'nav2d_available': False,
            'mesh_available': False,
            'error': '当前地图未检测到 2D 导航位图或本地 Mesh 模型，可直接在地图上手动绘制硬围栏多边形',
            'hard_fences': [],
        }

    if not focus_points:
        return {
            'ok': False,
            'nav2d_available': nav2d is not None,
            'mesh_available': mesh_nav is not None,
            'error': '请先在地图上放置至少 1 个航点或软围栏，再按周边范围一键生成硬围栏',
            'hard_fences': [],
        }

    if nav2d is not None:
        gh, gw = nav2d.gh, nav2d.gw
        cell_m = max(0.25, float(nav2d.cell_m))
        buf_cells = max(10, int(round(max(40.0, min(300.0, float(buffer_m))) / cell_m)))
        roi = np.zeros((gh, gw), dtype=np.uint8)
        for pt in focus_points:
            if len(pt) < 2:
                continue
            r, c = nav2d.map_to_rc(float(pt[0]), float(pt[1]))
            if 0 <= r < gh and 0 <= c < gw:
                cv2.circle(roi, (c, r), buf_cells, 1, -1)
        if not np.any(roi):
            return {
                'ok': False,
                'nav2d_available': True,
                'mesh_available': False,
                'error': '航点超出地图有效范围',
                'hard_fences': [],
            }
        # 2D 5状态位图：0=不可走/空气墙，1=水域
        blocked = ((nav2d.grid == 0) | (nav2d.grid == 1)).astype(np.uint8)
        blocked &= roi
        rc_to_map = nav2d.rc_to_map
        src_tag = 'nav2d'
        name_prefix = '地形障碍'
    else:
        assert mesh_nav is not None
        gw = mesh_nav.gw
        cell_m = max(0.5, float(mesh_nav.cell))
        buf_cells = max(10, int(round(max(40.0, min(300.0, float(buffer_m))) / cell_m)))
        roi = np.zeros((gw, gw), dtype=np.uint8)
        for pt in focus_points:
            if len(pt) < 2:
                continue
            r, c = mesh_nav.map_to_rc(float(pt[0]), float(pt[1]))
            if 0 <= r < gw and 0 <= c < gw:
                cv2.circle(roi, (c, r), buf_cells, 1, -1)
        if not np.any(roi):
            return {
                'ok': False,
                'nav2d_available': False,
                'mesh_available': True,
                'error': '航点超出地图有效范围',
                'hard_fences': [],
            }
        blocked = ((mesh_nav.tag_grid == 255) | (mesh_nav.tag_grid == 1)).astype(np.uint8)
        air_wall = getattr(mesh_nav, 'air_wall_mask', None)
        if air_wall is not None:
            blocked[air_wall > 0] = 1
        blocked &= roi
        rc_to_map = mesh_nav.rc_to_map
        src_tag = 'mesh'
        name_prefix = 'Mesh障碍'

    # 形态学开闭去噪：滤掉 1 格锯齿噪点、合并紧邻小缝
    k3 = np.ones((3, 3), np.uint8)
    blocked = cv2.morphologyEx(blocked, cv2.MORPH_CLOSE, k3)
    blocked = cv2.morphologyEx(blocked, cv2.MORPH_OPEN, k3)

    contours, _ = cv2.findContours(blocked, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
    min_area_cells = max(4.0, float(min_area_m2) / (cell_m * cell_m))
    roi_area = float(np.count_nonzero(roi))

    scored: list[tuple[float, list[list[float]]]] = []
    for cnt in contours:
        area = float(cv2.contourArea(cnt))
        if area < min_area_cells:
            continue
        if area > roi_area * 0.72:
            continue
        peri = cv2.arcLength(cnt, True)
        eps = max(1.2, min(4.0, peri * 0.018))
        approx = cv2.approxPolyDP(cnt, eps, True)
        if len(approx) > 22:
            approx = cv2.approxPolyDP(cnt, peri * 0.032, True)
        if len(approx) < 3:
            continue
        pts: list[list[float]] = []
        for p in approx:
            mx, my = rc_to_map(int(p[0][1]), int(p[0][0]))
            pts.append([round(mx, 2), round(my, 2)])
        pts = sanitize_polygon(pts, max_points=24)
        if len(pts) < 3:
            continue
        scored.append((area, pts))

    scored.sort(key=lambda item: item[0], reverse=True)
    hard_fences = []
    for idx, (_area, pts) in enumerate(scored[:max(1, int(max_polygons))], start=1):
        hard_fences.append({
            'id': f'hf-{src_tag}-{idx}-{uuid.uuid4().hex[:6]}',
            'name': f'{name_prefix} {idx}',
            'source': src_tag,
            'points': pts,
        })

    return {
        'ok': True,
        'nav2d_available': nav2d is not None,
        'mesh_available': mesh_nav is not None,
        'source': src_tag,
        'count': len(hard_fences),
        'hard_fences': hard_fences,
    }


# ---------------------------------------------------------------------------
# 4. 无 Mesh「2D 路网 + 硬围栏」实时 A* 寻路器
# ---------------------------------------------------------------------------

_ROAD_NAV_CACHE: dict[tuple[str, str], 'RoadHardFenceAStar'] = {}


class RoadHardFenceAStar:
    """无 Mesh 轻量 2D A* 寻路器（融合 2D 路网、空气墙、区域分层与用户硬围栏）。"""

    def __init__(self, root: Path, map_id: str, units_per_meter: float = 3.2768):
        self.root = Path(root)
        self.map_id = map_id
        self.units_per_meter = max(0.5, float(units_per_meter or 3.2768))
        self.sid = _MAP_SCENE_IDS.get(map_id, 0)
        self.road_lines_2d: list[list[tuple[float, float, float]]] = []
        self.road_lines_official: list[list[tuple[float, float, float]]] = []
        self.gate_lines: list[tuple[list[Point2D], bool]] = []
        self._load_lightweight_assets()

    def _load_lightweight_assets(self) -> None:
        ng = load_nav_graph(self.root, self.map_id)
        if not ng:
            return
        for rl in ng.get('road_lines') or []:
            pts = rl.get('pts') or []
            if len(pts) < 2:
                continue
            parsed = [
                (float(p[0]), float(p[1]), float(p[2]) if len(p) >= 3 else 0.0)
                for p in pts
            ]
            if int(rl.get('k', 0)) == 2:
                self.road_lines_2d.append(parsed)
            else:
                self.road_lines_official.append(parsed)
        for gl in ng.get('gate_lines') or []:
            pts = gl.get('pts') or []
            if len(pts) < 2:
                continue
            self.gate_lines.append(
                ([(float(p[0]), float(p[1])) for p in pts], bool(gl.get('closed', False)))
            )

    def _line_clear_of_obstacles(
        self,
        a: Point2D,
        b: Point2D,
        hard_polys: Sequence[Sequence[Sequence[float]]],
        margin_u: float,
    ) -> bool:
        for hp in hard_polys:
            if segment_intersects_polygon(a, b, hp, margin_u=margin_u):
                return False
        for gpts, closed in self.gate_lines:
            n = len(gpts)
            lim = n if closed else n - 1
            for i in range(lim):
                if _segments_intersect(a, b, gpts[i], gpts[(i + 1) % n]):
                    return False
        return True

    def find_path(
        self,
        start: Point2D,
        goal: Point2D,
        *,
        hard_fences: Any = None,
        max_seg_m: float = 16.0,
        clearance_m: float = 1.6,
        prefer_road: bool = True,
        avoid_ledge_weight: float = 3.2,
    ) -> list[Point2D]:
        """优先基于 5 状态 2D 导航位图 + 用户硬围栏执行 A* 寻路，无位图时回退轻量 2D 路网栅格。"""
        nav2d = get_official_nav2d(self.root, self.map_id)
        if nav2d is not None:
            return nav2d.find_path(
                start,
                goal,
                hard_fences=hard_fences,
                max_seg_m=max_seg_m,
                clearance_m=clearance_m,
                prefer_road=prefer_road,
                avoid_ledge_weight=avoid_ledge_weight,
                units_per_meter=self.units_per_meter,
            )

        sx, sy = float(start[0]), float(start[1])
        gx, gy = float(goal[0]), float(goal[1])
        upm = self.units_per_meter
        dist_m = math.hypot(gx - sx, gy - sy) / upm
        if dist_m < 1.5:
            return [(round(sx, 2), round(sy, 2)), (round(gx, 2), round(gy, 2))]

        hard_polys = extract_hard_fence_polygons(hard_fences)
        margin_u = max(0.5, float(clearance_m)) * upm

        # 极短且完全无障碍遮挡且不强制走大路时，直接直连
        if dist_m <= 14.0 and self._line_clear_of_obstacles((sx, sy), (gx, gy), hard_polys, margin_u):
            return [(round(sx, 2), round(sy, 2)), (round(gx, 2), round(gy, 2))]

        # 构造自适应局部边界框（控制栅格 <= 220x220，保证单次重规划 <5ms）
        pad_m = min(140.0, max(45.0, dist_m * 0.45))
        pad_u = pad_m * upm
        xs_all = [sx, gx]
        ys_all = [sy, gy]
        for hp in hard_polys:
            # 仅纳入与起终点外框相交的硬围栏
            hxs = [p[0] for p in hp]
            hys = [p[1] for p in hp]
            if max(hxs) >= min(sx, gx) - pad_u and min(hxs) <= max(sx, gx) + pad_u and max(hys) >= min(sy, gy) - pad_u and min(hys) <= max(sy, gy) + pad_u:
                xs_all.extend(hxs)
                ys_all.extend(hys)

        min_x = min(xs_all) - pad_u
        max_x = max(xs_all) + pad_u
        min_y = min(ys_all) - pad_u
        max_y = max(ys_all) + pad_u
        span = max(max_x - min_x, max_y - min_y, 20.0 * upm)

        cell_m = max(2.0, (span / upm) / 200.0)
        cell_u = cell_m * upm
        w = max(12, min(220, int(math.ceil((max_x - min_x) / cell_u)) + 2))
        h = max(12, min(220, int(math.ceil((max_y - min_y) / cell_u)) + 2))

        def _to_rc(x: float, y: float) -> tuple[int, int]:
            c = int(round((x - min_x) / cell_u))
            r = int(round((y - min_y) / cell_u))
            return max(0, min(h - 1, r)), max(0, min(w - 1, c))

        def _to_xy(r: int, c: int) -> Point2D:
            return (min_x + c * cell_u, min_y + r * cell_u)

        # 1) 光栅化硬围栏 + 空气墙为不可通行掩码
        blocked = np.zeros((h, w), dtype=np.uint8)
        for hp in hard_polys:
            pts = np.array([[_to_rc(p[0], p[1])[1], _to_rc(p[0], p[1])[0]] for p in hp], dtype=np.int32)
            cv2.fillPoly(blocked, [pts], 1)
        for gpts, closed in self.gate_lines:
            pts = np.array([[_to_rc(p[0], p[1])[1], _to_rc(p[0], p[1])[0]] for p in gpts], dtype=np.int32)
            cv2.polylines(blocked, [pts], closed, 1, thickness=1)

        inflate_px = max(1, int(round(clearance_m / cell_m)))
        if np.any(blocked):
            k = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (inflate_px * 2 + 1, inflate_px * 2 + 1))
            blocked_inf = cv2.dilate(blocked, k)
        else:
            blocked_inf = blocked

        # 2) 光栅化 2D 路网代价优惠层（优先贴合 2D 路网走，空地正常代价，近障碍软排斥）
        cost_grid = np.ones((h, w), dtype=np.float32)
        if prefer_road and (self.road_lines_2d or self.road_lines_official):
            road_mask = np.zeros((h, w), dtype=np.uint8)
            for line in self.road_lines_official:
                pts = np.array([[_to_rc(p[0], p[1])[1], _to_rc(p[0], p[1])[0]] for p in line], dtype=np.int32)
                cv2.polylines(road_mask, [pts], False, 1, thickness=2)
            road_2d_mask = np.zeros((h, w), dtype=np.uint8)
            for line in self.road_lines_2d:
                pts = np.array([[_to_rc(p[0], p[1])[1], _to_rc(p[0], p[1])[0]] for p in line], dtype=np.int32)
                cv2.polylines(road_2d_mask, [pts], False, 1, thickness=3)
            cost_grid[road_mask > 0] = 0.72
            cost_grid[road_2d_mask > 0] = 0.55

        if np.any(blocked_inf):
            wall_d = cv2.distanceTransform((blocked_inf == 0).astype(np.uint8), cv2.DIST_L2, 3)
            near_wall = (wall_d > 0) & (wall_d < 3.0)
            cost_grid[near_wall] += (3.0 - wall_d[near_wall]) * 0.45

        sr, sc = _to_rc(sx, sy)
        gr, gc = _to_rc(gx, gy)

        # 若起/终点落在膨胀安全边内，自动解锁最近的可通行格避免规划失败
        def _snap_free(r0: int, c0: int) -> tuple[int, int]:
            if blocked_inf[r0, c0] == 0:
                return r0, c0
            for rad in range(1, 14):
                for dr in range(-rad, rad + 1):
                    for dc in (-rad, rad):
                        rr, cc = r0 + dr, c0 + dc
                        if 0 <= rr < h and 0 <= cc < w and blocked_inf[rr, cc] == 0:
                            return rr, cc
                for dc in range(-rad + 1, rad):
                    for dr in (-rad, rad):
                        rr, cc = r0 + dr, c0 + dc
                        if 0 <= rr < h and 0 <= cc < w and blocked_inf[rr, cc] == 0:
                            return rr, cc
            blocked_inf[r0, c0] = 0
            return r0, c0

        sr, sc = _snap_free(sr, sc)
        gr, gc = _snap_free(gr, gc)

        # 3) 8 邻域 A* 搜索
        nbrs = (
            (-1, 0, 1.0), (1, 0, 1.0), (0, -1, 1.0), (0, 1, 1.0),
            (-1, -1, 1.4142), (-1, 1, 1.4142), (1, -1, 1.4142), (1, 1, 1.4142),
        )
        g_score = np.full((h, w), np.inf, dtype=np.float32)
        g_score[sr, sc] = 0.0
        parent_r = np.full((h, w), -1, dtype=np.int16)
        parent_c = np.full((h, w), -1, dtype=np.int16)
        closed = np.zeros((h, w), dtype=np.uint8)

        def _heur(r: int, c: int) -> float:
            dr = abs(r - gr)
            dc = abs(c - gc)
            return (max(dr, dc) + 0.4142 * min(dr, dc)) * 0.55

        pq: list[tuple[float, int, int]] = [(_heur(sr, sc), sr, sc)]
        found = False
        while pq:
            _f, r, c = heapq.heappop(pq)
            if closed[r, c]:
                continue
            closed[r, c] = 1
            if r == gr and c == gc:
                found = True
                break
            base_g = float(g_score[r, c])
            for dr, dc, step in nbrs:
                rr, cc = r + dr, c + dc
                if not (0 <= rr < h and 0 <= cc < w) or closed[rr, cc]:
                    continue
                if blocked_inf[rr, cc]:
                    continue
                ng_val = base_g + step * float(cost_grid[rr, cc])
                if ng_val < g_score[rr, cc]:
                    g_score[rr, cc] = ng_val
                    parent_r[rr, cc] = r
                    parent_c[rr, cc] = c
                    heapq.heappush(pq, (ng_val + _heur(rr, cc), rr, cc))

        if not found:
            return [(round(sx, 2), round(sy, 2)), (round(gx, 2), round(gy, 2))]

        raw_rc: list[tuple[int, int]] = []
        cr, cc = gr, gc
        while cr >= 0 and cc >= 0:
            raw_rc.append((cr, cc))
            if cr == sr and cc == sc:
                break
            pr, pc = int(parent_r[cr, cc]), int(parent_c[cr, cc])
            cr, cc = pr, pc
        raw_rc.reverse()

        pts: list[Point2D] = [(sx, sy)]
        for r, c in raw_rc[1:-1]:
            pts.append(_to_xy(r, c))
        pts.append((gx, gy))

        # 4) 视线拉直（保证拉直后不碰任何硬围栏、不超 max_seg_m）
        max_seg_u = max(6.0, float(max_seg_m)) * upm
        pulled: list[Point2D] = [pts[0]]
        i = 0
        n_pts = len(pts)
        while i < n_pts - 1:
            best_j = i + 1
            for j in range(n_pts - 1, i + 1, -1):
                if math.hypot(pts[j][0] - pts[i][0], pts[j][1] - pts[i][1]) > max_seg_u * 1.4:
                    continue
                if self._line_clear_of_obstacles(pts[i], pts[j], hard_polys, margin_u * 0.85):
                    best_j = j
                    break
            pulled.append(pts[best_j])
            i = best_j

        # 按 max_seg_u 细分长直段
        final: list[Point2D] = [(round(pulled[0][0], 2), round(pulled[0][1], 2))]
        for a, b in zip(pulled, pulled[1:]):
            d = math.hypot(b[0] - a[0], b[1] - a[1])
            if d > max_seg_u:
                steps = max(2, int(math.ceil(d / max_seg_u)))
                for k in range(1, steps):
                    t = k / steps
                    final.append((round(a[0] + (b[0] - a[0]) * t, 2), round(a[1] + (b[1] - a[1]) * t, 2)))
            final.append((round(b[0], 2), round(b[1], 2)))
        return final


def get_road_astar(root: Path, map_id: str, units_per_meter: float = 3.2768) -> RoadHardFenceAStar:
    key = (str(Path(root).resolve()), str(map_id))
    inst = _ROAD_NAV_CACHE.get(key)
    if inst is None:
        inst = RoadHardFenceAStar(Path(root), map_id, units_per_meter=units_per_meter)
        _ROAD_NAV_CACHE[key] = inst
    return inst


# ---------------------------------------------------------------------------
# 5. 无 Mesh 奇波物种搜索自动生线（兼容有/无 Mesh）
# ---------------------------------------------------------------------------

def build_workshop_catalog(root: Path, world_map: Any, map_id: str, map_payload_obj: dict[str, Any] | None = None) -> dict[str, Any]:
    """返回可搜索的奇波物种目录（默认基于 2D 5状态导航图，不依赖 3D Mesh；有 Mesh 时标注 mesh_available=True）。"""
    mesh_available = False
    try:
        from src.map.shiny_plus import list_navmesh_maps
        mesh_maps = list_navmesh_maps(root)
        mesh_available = map_id in mesh_maps
    except Exception:
        mesh_available = False
    nav2d_available = get_official_nav2d(root, map_id) is not None

    species_map: dict[str, dict[str, Any]] = {}

    # 1) 优先从 viewer map_payload 的富集 spawns[*].habitat.species 读取真实奇波名
    payload_spawns = (map_payload_obj.get('spawns') or []) if isinstance(map_payload_obj, dict) else []
    for sp in payload_spawns:
        if not isinstance(sp, dict):
            continue
        x, y = sp.get('x'), sp.get('y')
        if not isinstance(x, (int, float)) or not isinstance(y, (int, float)):
            continue
        hab = sp.get('habitat') if isinstance(sp.get('habitat'), dict) else None
        hab_species = [s for s in (hab.get('species') or []) if isinstance(s, dict)] if hab else []
        for s in hab_species:
            name = str(s.get('name') or '').strip()
            sid = str(s.get('species_id') or name).strip()
            if not name:
                continue
            entry = species_map.setdefault(name, {
                'species_id': sid or name,
                'name': name,
                'portrait_key': str(s.get('portrait_key') or ''),
                'count': 0,
                'points': [],
            })
            entry['count'] += 1
            entry['points'].append([round(float(x), 2), round(float(y), 2)])

    # 2) 兜底：habitat_catalog.habitats
    if not species_map:
        hc = (map_payload_obj.get('habitat_catalog') if isinstance(map_payload_obj, dict) else None) or getattr(world_map, 'habitat_catalog', None) or {}
        if isinstance(hc, dict) and hc.get('habitats'):
            for hab in hc.get('habitats') or []:
                pos = hab.get('position') or []
                if len(pos) < 2:
                    continue
                for sp in hab.get('species') or []:
                    sid = str(sp.get('species_id') or sp.get('name') or '').strip()
                    name = str(sp.get('name') or sid).strip()
                    if not name:
                        continue
                    entry = species_map.setdefault(name, {
                        'species_id': sid or name,
                        'name': name,
                        'portrait_key': str(sp.get('portrait_key') or ''),
                        'count': 0,
                        'points': [],
                    })
                    entry['count'] += 1
                    entry['points'].append([round(float(pos[0]), 2), round(float(pos[1]), 2)])

    # 3) 最终兜底：world_map.spawns
    if not species_map:
        spawns = getattr(world_map, 'spawns', None) or []
        for sp in spawns:
            name = str(sp.get('name') or '').strip()
            if not name or name.startswith('未知刷新'):
                continue
            entry = species_map.setdefault(name, {
                'species_id': name,
                'name': name,
                'portrait_key': '',
                'count': 0,
                'points': [],
            })
            entry['count'] += 1
            entry['points'].append([round(float(sp.get('x', 0.0)), 2), round(float(sp.get('y', 0.0)), 2)])

    items = sorted(species_map.values(), key=lambda x: (-x['count'], x['name']))
    return {
        'ok': True,
        'map_id': map_id,
        'nav2d_available': nav2d_available,
        'mesh_available': mesh_available,
        'species': items,
    }


_TP_TABLE_CACHE: dict[tuple[str, str], list[dict[str, Any]]] = {}


def resolve_tp_landing_xy(
    root: Path,
    map_id: str,
    tp_x: float,
    tp_y: float,
    *,
    kind: str | None = None,
    name: str | None = None,
    max_match_u: float = 24.0,
) -> Point2D:
    """将传送点图标坐标解析为传送后的实际落点坐标（找不到时回退到原坐标）。"""
    key = (str(Path(root).resolve()), str(map_id))
    tps = _TP_TABLE_CACHE.get(key)
    if tps is None:
        try:
            from src.map.egg_thief_plan import load_teleports
            tps = list(load_teleports(Path(root), str(map_id)) or [])
        except Exception:
            tps = []
        _TP_TABLE_CACHE[key] = tps
    best: dict[str, Any] | None = None
    best_d = float('inf')
    want_kind = str(kind or '').strip().lower()
    want_name = str(name or '').strip()
    for tp in tps:
        pos = tp.get('position')
        land = tp.get('landing_position')
        if not (isinstance(pos, (list, tuple)) and len(pos) >= 2 and isinstance(land, (list, tuple)) and len(land) >= 2):
            continue
        d = math.hypot(float(pos[0]) - float(tp_x), float(pos[1]) - float(tp_y))
        if d > max_match_u:
            continue
        if want_kind and str(tp.get('kind') or '').strip().lower() != want_kind:
            d += 4.0
        if want_name and str(tp.get('label') or '').strip() == want_name:
            d -= 1.0
        if d < best_d:
            best_d = d
            best = tp
    if best is not None:
        land = best['landing_position']
        return (round(float(land[0]), 2), round(float(land[1]), 2))
    return (round(float(tp_x), 2), round(float(tp_y), 2))


def plan_workshop_route_for_species(
    root: Path,
    world_map: Any,
    map_id: str,
    selected_species: Sequence[str],
    *,
    selected_points: Sequence[dict[str, Any]] | None = None,
    map_payload_obj: dict[str, Any] | None = None,
    hard_fences: Any = None,
    zone_radius_m: float = 24.0,
    patrol_loop_repeats: int = 1,
    realtime_astar: bool = True,
    max_zones: int = 16,
    anchor_tp: dict[str, Any] | None = None,
    max_dist_from_anchor_m: float | None = None,
) -> dict[str, Any]:
    """根据用户搜索选中的奇波或地图上点选的刷新点，自动聚类生成多边形软围栏 + 40% 内缩巡逻环线 + A* 连接航线。

    默认基于 2D 5状态导航位图直接运行，零 3D Mesh 依赖；无 2D 位图时可选使用 3D Mesh / 2D 路网。
    以传送点为起点时，始终以该传送点的实际落点作为距离测算、据点排序与首段 A* 寻路的起点。
    """
    names = {str(s).strip() for s in (selected_species or []) if str(s).strip()}
    custom_pts_in = [p for p in (selected_points or []) if isinstance(p, dict) and isinstance(p.get('x'), (int, float)) and isinstance(p.get('y'), (int, float))]
    if not names and not custom_pts_in:
        return {'ok': False, 'error': '请至少选择 1 种奇波或在地图上点选至少 1 个刷新点'}

    upm = max(0.5, float(getattr(world_map, 'units_per_meter', 3.2768) or 3.2768))
    anchor_land_xy: Point2D | None = None
    if anchor_tp is not None:
        anchor_land_xy = resolve_tp_landing_xy(
            root,
            map_id,
            float(anchor_tp['x']),
            float(anchor_tp['y']),
            kind=str(anchor_tp.get('kind') or ''),
            name=str(anchor_tp.get('name') or ''),
        )

    pts_raw: list[tuple[float, float, str]] = []
    custom_label_names: list[str] = []
    if custom_pts_in:
        for p in custom_pts_in:
            px, py = float(p['x']), float(p['y'])
            sp_list = p.get('species') if isinstance(p.get('species'), list) else []
            sp_clean = [str(s).strip() for s in sp_list if str(s).strip()]
            label = '、'.join(sp_clean[:2]) if sp_clean else str(p.get('name') or '自选刷新点').strip()
            for s in sp_clean:
                if s not in custom_label_names:
                    custom_label_names.append(s)
            pts_raw.append((px, py, label))
    else:
        catalog = build_workshop_catalog(root, world_map, map_id, map_payload_obj=map_payload_obj)
        for sp in catalog['species']:
            if sp['name'] in names or sp['species_id'] in names:
                for pt in sp['points']:
                    px, py = float(pt[0]), float(pt[1])
                    if anchor_land_xy is not None and max_dist_from_anchor_m is not None:
                        d_m = math.hypot(px - anchor_land_xy[0], py - anchor_land_xy[1]) / upm
                        if d_m > max_dist_from_anchor_m:
                            continue
                    pts_raw.append((px, py, sp['name']))

    if not pts_raw:
        return {'ok': False, 'error': '当前地图未找到所选奇波的刷新点'}

    # 1) 空间聚类：将半径 1.4*zone_radius_m 内的刷新点合并为同一个刷闪据点
    cluster_u = max(14.0, float(zone_radius_m)) * 1.45 * upm
    clusters: list[list[tuple[float, float, str]]] = []
    for px, py, sp_name in pts_raw:
        placed = False
        for cl in clusters:
            cx = sum(p[0] for p in cl) / len(cl)
            cy = sum(p[1] for p in cl) / len(cl)
            if math.hypot(px - cx, py - cy) <= cluster_u:
                cl.append((px, py, sp_name))
                placed = True
                break
        if not placed:
            clusters.append([(px, py, sp_name)])

    # 按据点奇波数量排序并限制上限
    clusters.sort(key=lambda c: len(c), reverse=True)
    clusters = clusters[:max(1, min(32, int(max_zones)))]

    # 2) 为每个据点生成贴合真实可走地形的不规则软围栏 + 距离场安全巡逻环线
    zone_defs: list[dict[str, Any]] = []
    pad_u = max(14.0, float(zone_radius_m)) * upm
    for idx, cl in enumerate(clusters, start=1):
        cx = sum(p[0] for p in cl) / len(cl)
        cy = sum(p[1] for p in cl) / len(cl)
        max_r = max((math.hypot(p[0] - cx, p[1] - cy) for p in cl), default=0.0)
        eff_r_u = max(pad_u, min(65.0 * upm, max_r + 12.0 * upm))
        soft_poly, anchor_xy = build_terrain_soft_fence(
            root,
            map_id,
            [(p[0], p[1]) for p in cl],
            radius_m=float(zone_radius_m),
            hard_fences=hard_fences,
            units_per_meter=upm,
        )
        patrol_loop = generate_inset_patrol_loop(
            soft_poly,
            inset_ratio=0.40,
            hard_fences=hard_fences,
            units_per_meter=upm,
            root=root,
            map_id=map_id,
        )
        zone_defs.append({
            'cx': round(anchor_xy[0], 2),
            'cy': round(anchor_xy[1], 2),
            'radius_m': round(eff_r_u / upm, 1),
            'count': len(cl),
            'soft_fence': soft_poly,
            'patrol_loop': patrol_loop,
            'label': f'刷闪区 {idx}',
        })

    # 3) 选择指定出发点或离首个据点最近的传送锚点（兼容 Boss 传送点与普通锚点；均按实际落点测距与发车），再最近邻串联所有据点
    best_tp = anchor_tp
    best_tp_kind = str(anchor_tp.get('kind') or 'teleport') if isinstance(anchor_tp, dict) else 'teleport'
    best_tp_land_xy: Point2D | None = anchor_land_xy
    if best_tp is None:
        tp_candidates: list[tuple[dict[str, Any], str]] = [
            (tp, 'teleport') for tp in (getattr(world_map, 'teleports', None) or [])
        ] + [
            (tp, 'boss') for tp in (getattr(world_map, 'bosses', None) or [])
        ]
        best_tp_d = float('inf')
        for tp, tp_kind in tp_candidates:
            tx, ty = float(tp.get('x', 0.0)), float(tp.get('y', 0.0))
            lx, ly = resolve_tp_landing_xy(root, map_id, tx, ty, kind=tp_kind, name=str(tp.get('name') or ''))
            d = min(math.hypot(z['cx'] - lx, z['cy'] - ly) for z in zone_defs)
            if d < best_tp_d:
                best_tp_d = d
                best_tp = tp
                best_tp_kind = tp_kind
                best_tp_land_xy = (lx, ly)
    elif best_tp_land_xy is None:
        best_tp_land_xy = resolve_tp_landing_xy(
            root,
            map_id,
            float(best_tp['x']),
            float(best_tp['y']),
            kind=best_tp_kind,
            name=str(best_tp.get('name') or ''),
        )

    ordered: list[dict[str, Any]] = []
    remaining = list(zone_defs)
    cur_x = best_tp_land_xy[0] if best_tp_land_xy else zone_defs[0]['cx']
    cur_y = best_tp_land_xy[1] if best_tp_land_xy else zone_defs[0]['cy']
    while remaining:
        ni = min(range(len(remaining)), key=lambda i: math.hypot(remaining[i]['cx'] - cur_x, remaining[i]['cy'] - cur_y))
        nxt = remaining.pop(ni)
        ordered.append(nxt)
        cur_x, cur_y = nxt['cx'], nxt['cy']

    # 4) 用 A* 连接各据点（优先轻量 2D 5状态导航位图 + 硬围栏；无位图时再可选回退 3D 网格 / 2D 路网）
    road_astar = get_road_astar(root, map_id, units_per_meter=upm)
    has_nav2d = get_official_nav2d(root, map_id) is not None
    mesh_nav = None
    if not has_nav2d and not extract_hard_fence_polygons(hard_fences):
        try:
            from src.map.shiny_plus import _load_nav
            mesh_nav = _load_nav(root, map_id)
        except Exception:
            mesh_nav = None

    waypoints: list[dict[str, Any]] = []
    wp_seq = 0
    if best_tp is not None:
        wp_seq += 1
        tp_x = round(float(best_tp['x']), 2)
        tp_y = round(float(best_tp['y']), 2)
        tp_name = str(best_tp.get('name') or '传送点')
        waypoints.append({
            'id': f'wp-tp-{wp_seq}',
            'x': tp_x,
            'y': tp_y,
            'name': tp_name,
            'must_reach': False,
            'altitude_seconds': 0.0,
            'ground_arrival': False,
            'departure_ref': {
                'map_id': map_id,
                'kind': best_tp_kind,
                'x': tp_x,
                'y': tp_y,
            },
        })
        if best_tp_land_xy is not None and math.hypot(best_tp_land_xy[0] - tp_x, best_tp_land_xy[1] - tp_y) >= 1.0:
            wp_seq += 1
            waypoints.append({
                'id': f'wp-land-{wp_seq}',
                'x': round(float(best_tp_land_xy[0]), 2),
                'y': round(float(best_tp_land_xy[1]), 2),
                'name': f'{tp_name} · 实际落点',
                'must_reach': False,
                'altitude_seconds': 0.0,
                'ground_arrival': True,
            })

    # 以传送点起手时，首段 A* 必须从传送后的实际落点发车，绝不从传送图标坐标起算
    prev_xy: Point2D | None = best_tp_land_xy if best_tp is not None else None
    repeats = max(0, min(10, int(patrol_loop_repeats)))

    for z_idx, z in enumerate(ordered, start=1):
        target_xy = (z['cx'], z['cy'])
        if prev_xy is not None:
            path_pts: list[Point2D] | None = None
            if mesh_nav is not None:
                try:
                    path_pts = mesh_nav.find_ground_path(prev_xy, target_xy, max_seg_m=18.0)
                except Exception:
                    path_pts = None
            if not path_pts or len(path_pts) < 2:
                path_pts = road_astar.find_path(prev_xy, target_xy, hard_fences=hard_fences, max_seg_m=18.0)
            for px, py in path_pts[1:-1]:
                if math.hypot(px - target_xy[0], py - target_xy[1]) < 6.0 * upm:
                    continue
                wp_seq += 1
                waypoints.append({
                    'id': f'wp-nav-{wp_seq}',
                    'x': round(float(px), 2),
                    'y': round(float(py), 2),
                    'name': f'A*路点 {wp_seq}',
                    'must_reach': False,
                    'altitude_seconds': 0.0,
                    'ground_arrival': True,
                    'realtime_astar': bool(realtime_astar),
                })

        wp_seq += 1
        waypoints.append({
            'id': f'wp-zone-{z_idx}',
            'x': z['cx'],
            'y': z['cy'],
            'name': f'刷闪区 {z_idx}（{z["count"]}点）',
            'must_reach': True,
            'altitude_seconds': 0.0,
            'ground_arrival': True,
            'farm_seconds': 35.0,
            'farm_fence_radius_m': z['radius_m'],
            'farm_idle_leave_s': 6.0,
            'soft_fence': z['soft_fence'],
            'patrol_loop': z['patrol_loop'],
            'patrol_loop_repeats': repeats,
            'realtime_astar': bool(realtime_astar),
        })
        prev_xy = target_xy

    title_pool = sorted(names) if names else custom_label_names
    if title_pool:
        species_title = '、'.join(title_pool[:2]) + (f'等{len(title_pool)}种' if len(title_pool) > 2 else '')
    else:
        species_title = f'自选{len(pts_raw)}点'
    route_id = f'shiny-{uuid.uuid4().hex[:10]}'
    return {
        'ok': True,
        'nav2d_used': has_nav2d,
        'mesh_used': mesh_nav is not None,
        'route': {
            'id': route_id,
            'name': f'刷闪 · {species_title}',
            'actions_version': 1,
            'waypoints': waypoints,
            'farm_profile': {
                'purpose': 'shiny',
                'loop_mode': 'once',
                'loop_value': 1,
                'roam_shape': 'zone',
                'fence_radius_m': round(float(zone_radius_m), 1),
                'actions': ['e', 'r', 'lmb', 'lmb', 'lmb'],
                'target_name': species_title,
                'target_species': title_pool,
                'refresh_interval_s': 15.0,
                'refresh_keys': ['1', '2', '3'],
                'suspected_action': 'pause',
                'hard_fences': list(hard_fences) if isinstance(hard_fences, list) else [],
                'patrol_loop_inset': 0.40,
                'patrol_loop_repeats': repeats,
                'realtime_astar': bool(realtime_astar),
            },
        },
        'zone_count': len(ordered),
        'waypoint_count': len(waypoints),
    }
