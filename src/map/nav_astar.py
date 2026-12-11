"""基于自建脱敏导航网格、全高 3D 碰撞体、基础连续路网与记忆惩罚的 A* 地面寻路与低空避障航线规划。"""
from __future__ import annotations

import base64
import heapq
import json
import math
import time
from pathlib import Path

import cv2
import numpy as np

from src.map.terrain import _MAP_SCENE_IDS, _find_nav_dir, _load_transform, load_apnav_pack, load_nav_graph

# 与前端 elevation-utils.ts 一致的实机标定升降参数
TAKEOFF_BASE_AGL = 4.03
SMOOTH_ASCEND_MPS = 6.21
SMOOTH_ASCEND_DEADBAND_S = 0.28
SMOOTH_DESCEND_MPS = 6.06
SMOOTH_DESCEND_DEADBAND_S = 0.19

_NAV_CACHE: dict[str, 'NavAStarGraph | None'] = {}


def vertical_seconds_smooth(delta_m: float) -> float:
    if abs(delta_m) < 0.8:
        return 0.0
    if delta_m > 0:
        return round(delta_m / SMOOTH_ASCEND_MPS + SMOOTH_ASCEND_DEADBAND_S, 2)
    return round(-(abs(delta_m) / SMOOTH_DESCEND_MPS + SMOOTH_DESCEND_DEADBAND_S), 2)


class NavAStarGraph:
    """2m 精度导航网格（地面/道路/水域 + 墙距惩罚）与全量碰撞体顶高图。"""

    def __init__(self, root: Path, map_id: str, sid: int):
        self.root = root
        self.map_id = map_id
        self.sid = sid
        self.cell = 2.0
        self.xmin = -1100.0
        self.zmin = -1100.0
        self.gw = 1100  # 2200m / 2m

        tf = _load_transform(root, map_id)
        self.scale = float(tf.get('scale', 1.0) or 1.0)
        self.ox = float(tf.get('ox', 0.0))
        self.oz = float(tf.get('oz', 0.0))

        self.road_dist: np.ndarray | None = None
        self.air_wall_mask: np.ndarray | None = None
        self.micro_pen: np.ndarray | None = None
        self.stuck_pen: np.ndarray | None = None
        self._stuck_entries: list[dict] = []
        self._stuck_path: Path | None = None
        self._mesh3d: dict | bool | None = None

        pack = load_apnav_pack(root, sid)
        if pack is not None:
            self.cell = float(pack['cell'])
            self.xmin = float(pack['xmin'])
            self.zmin = float(pack['zmin'])
            self.gw = int(pack['gw'])
            self.tag_grid = pack['tag_grid']
            self.ground_h = pack['ground_h']
            self.land_passable = (self.tag_grid == 0) | (self.tag_grid == 4)
            self.passable = self.land_passable | (self.tag_grid == 1)
            self.obs_h = pack['obs_h']
            self._build_unified_layers(root, pack)
            self._init_stuck_memory(root)
            return

        nav_dir = _find_nav_dir(root, f'nav_mesh_{sid}.npz')
        if nav_dir is None:
            raise FileNotFoundError(f'nav_mesh_{sid}.npz not found')

        nm = np.load(nav_dir / f'nav_mesh_{sid}.npz')
        verts = nm['vertices'].astype(np.float32)
        tris = nm['triangles'].astype(np.int32)
        tags = nm['tags'].astype(np.int32)

        # 1) 光栅化导航网格：255=不可走, 1=水域, 0=普通地面, 4=道路
        tag_grid = np.full((self.gw, self.gw), 255, dtype=np.uint8)
        tri_v = verts[tris]
        tri_px = np.empty((len(tris), 3, 2), dtype=np.int32)
        tri_px[:, :, 0] = np.clip(np.round((tri_v[:, :, 0] - self.xmin) / self.cell).astype(np.int32), 0, self.gw - 1)
        tri_px[:, :, 1] = np.clip(np.round((tri_v[:, :, 2] - self.zmin) / self.cell).astype(np.int32), 0, self.gw - 1)
        for tg in (1, 0, 4):
            idxs = np.where(tags == tg)[0]
            if len(idxs):
                cv2.fillPoly(tag_grid, [tri_px[i] for i in idxs], int(tg))
        self.tag_grid = tag_grid

        # 2) 2m 真实地面高度图
        g_h = np.full((self.gw, self.gw), -1e9, dtype=np.float32)
        vgx = np.clip(np.round((verts[:, 0] - self.xmin) / self.cell).astype(np.int32), 0, self.gw - 1)
        vgz = np.clip(np.round((verts[:, 2] - self.zmin) / self.cell).astype(np.int32), 0, self.gw - 1)
        np.maximum.at(g_h, (vgz, vgx), verts[:, 1])
        tri_c = tri_v.mean(axis=1)
        cgx = np.clip(np.round((tri_c[:, 0] - self.xmin) / self.cell).astype(np.int32), 0, self.gw - 1)
        cgz = np.clip(np.round((tri_c[:, 2] - self.zmin) / self.cell).astype(np.int32), 0, self.gw - 1)
        np.maximum.at(g_h, (cgz, cgx), tri_c[:, 1])
        k3 = np.ones((3, 3), np.uint8)
        for _ in range(4):
            miss = (g_h < -1e8) & (tag_grid != 255)
            if not miss.any():
                break
            dil = cv2.dilate(g_h, k3)
            g_h[miss] = dil[miss]
        self.ground_h = g_h

        # 3) 可通行掩码 + 距墙/水域距离变换（让路径尽量走道路与桥中心，不贴墙蹭边）
        self.land_passable = (tag_grid == 0) | (tag_grid == 4)
        self.passable = self.land_passable | (tag_grid == 1)
        self.wall_dist = cv2.distanceTransform(self.land_passable.astype(np.uint8), cv2.DIST_L2, 3)

        # 4) 全量静态碰撞体顶高图（用于低空飞行翻越建筑/桥/山洞顶/树木）
        obs_h = np.full((self.gw, self.gw), -1e9, dtype=np.float32)
        col_path = nav_dir / f'colliders_{sid}.npz'
        if col_path.is_file():
            co = np.load(col_path)
            kind = co['kind']
            mat = co['matrix'].astype(np.float32)
            center = co['center'].astype(np.float32)
            size = co['size'].astype(np.float32)
            radius = co['radius'].astype(np.float32)
            height = co['height'].astype(np.float32)
            direction = co['direction']
            mi = co['mesh']
            mvs = co['mesh_vertex_starts']
            mv = co['mesh_vertices'].astype(np.float32)
            nm_cnt = len(mvs) - 1
            mmin = np.zeros((nm_cnt, 3), dtype=np.float32)
            mmax = np.zeros((nm_cnt, 3), dtype=np.float32)
            for m in range(nm_cnt):
                s0, s1 = int(mvs[m]), int(mvs[m + 1])
                if s1 > s0:
                    pts = mv[s0:s1]
                    mmin[m] = pts.min(axis=0)
                    mmax[m] = pts.max(axis=0)
            n = len(kind)
            lmin = np.zeros((n, 3), dtype=np.float32)
            lmax = np.zeros((n, 3), dtype=np.float32)
            mb, mm, mc = (kind == 0), (kind == 2), (kind == 3)
            if mb.any():
                lmin[mb] = center[mb] - 0.5 * np.abs(size[mb])
                lmax[mb] = center[mb] + 0.5 * np.abs(size[mb])
            if mc.any():
                r = radius[mc]
                h = np.maximum(height[mc], 2.0 * r)
                half = np.stack([r, 0.5 * h, r], axis=1)
                d = direction[mc]
                if (d == 0).any():
                    half[d == 0] = np.stack([0.5 * h[d == 0], r[d == 0], r[d == 0]], axis=1)
                if (d == 2).any():
                    half[d == 2] = np.stack([r[d == 2], r[d == 2], 0.5 * h[d == 2]], axis=1)
                lmin[mc] = center[mc] - half
                lmax[mc] = center[mc] + half
            if mm.any():
                m_i = mi[mm]
                vm = (m_i >= 0) & (m_i < nm_cnt)
                idx_m = np.where(mm)[0][vm]
                lmin[idx_m] = mmin[m_i[vm]]
                lmax[idx_m] = mmax[m_i[vm]]
            wc = np.einsum('nij,nj->ni', mat[:, :, :3], 0.5 * (lmin + lmax)) + mat[:, :, 3]
            wh = np.einsum('nij,nj->ni', np.abs(mat[:, :, :3]), 0.5 * (lmax - lmin))
            amin = wc - wh
            amax = wc + wh
            dims = amax - amin
            horiz = np.maximum(dims[:, 0], dims[:, 2])
            keep = (dims[:, 1] >= 1.5) & (horiz <= 120.0) & (dims[:, 1] <= 55.0)
            for i in np.where(keep)[0]:
                x0 = max(0, int((amin[i, 0] - self.xmin) / self.cell))
                x1 = min(self.gw - 1, int((amax[i, 0] - self.xmin) / self.cell))
                z0 = max(0, int((amin[i, 2] - self.zmin) / self.cell))
                z1 = min(self.gw - 1, int((amax[i, 2] - self.zmin) / self.cell))
                g_sub = self.ground_h[z0:z1 + 1, x0:x1 + 1]
                g_valid = g_sub[g_sub > -1e8]
                if g_valid.size > 0:
                    g_ref = float(np.median(g_valid))
                    # 忽略悬空过高的空气墙/天空盒/隐藏副本碰撞体
                    if float(amin[i, 1]) > g_ref + 22.0 or float(amax[i, 1]) > g_ref + 35.0:
                        continue
                else:
                    # 无导航网格地面参考的区域：过滤异常高空碰撞体
                    if float(amax[i, 1]) > 220.0:
                        continue
                obs_h[z0:z1 + 1, x0:x1 + 1] = np.maximum(obs_h[z0:z1 + 1, x0:x1 + 1], float(amax[i, 1]))
        # 逐格钳制：对有导航地面的格子，碰撞体顶高不超过地面+35m，防止异常尖峰拉爆巡航高度
        valid_g = self.ground_h > -1e8
        obs_h = np.where(valid_g & (obs_h > self.ground_h + 35.0), self.ground_h + 35.0, obs_h)
        self.obs_h = obs_h
        self._build_unified_layers(root, None)
        self._init_stuck_memory(root)

    def _build_unified_layers(self, root: Path, pack: dict | None) -> None:
        """融合全高树木、贴地石块/矿石微障碍、空气墙阻挡与基础连续路网距离场。"""
        gw = self.gw
        road_mask = (self.tag_grid == 4).astype(np.uint8)
        air_mask = np.zeros((gw, gw), dtype=np.uint8)
        micro_pen = np.zeros((gw, gw), dtype=np.float32)
        hard_block = np.zeros((gw, gw), dtype=bool)

        road_2d_line_mask = np.zeros((gw, gw), dtype=np.uint8)
        ng = load_nav_graph(root, self.map_id)
        if ng is not None:
            # 1) 基础连续路网（k=0/1）与手绘 2D 路网（k=2）分离光栅化，避免杂乱短线抢占 2D 路网优先级
            for rl in ng.get('road_lines') or []:
                pts = rl.get('pts') or []
                if len(pts) < 2:
                    continue
                rc_pts = np.array(
                    [[self.map_to_rc(float(p[0]), float(p[1]))[1], self.map_to_rc(float(p[0]), float(p[1]))[0]] for p in pts],
                    dtype=np.int32,
                )
                if int(rl.get('k', 0)) == 2:
                    cv2.polylines(road_2d_line_mask, [rc_pts], False, 1, thickness=2)
                else:
                    cv2.polylines(road_mask, [rc_pts], False, 1, thickness=1)

            # 2) 空气墙边界光栅化为硬阻挡（2 格厚度防对角穿透）
            for gl in ng.get('gate_lines') or []:
                pts = gl.get('pts') or []
                if len(pts) < 2:
                    continue
                rc_pts = np.array(
                    [[self.map_to_rc(float(p[0]), float(p[1]))[1], self.map_to_rc(float(p[0]), float(p[1]))[0]] for p in pts],
                    dtype=np.int32,
                )
                cv2.polylines(air_mask, [rc_pts], bool(gl.get('closed', False)), 1, thickness=2)

            # 3) 贴地微障碍（石头/矿石/矮树/灌木）写入惩罚场；大型路边石块写入硬阻挡
            b64 = ng.get('micro_obs_b64')
            if b64:
                arr = np.frombuffer(base64.b64decode(b64), dtype=np.float32)
                if arr.size >= 5:
                    obs = arr.reshape(-1, 5)  # [mx, my, alt, r_map, kind]
                    for row in obs:
                        mx, my, _alt, r_map, k_f = float(row[0]), float(row[1]), float(row[2]), float(row[3]), int(round(float(row[4])))
                        r_m = r_map / max(1e-6, self.scale)
                        rr, cc = self.map_to_rc(mx, my)
                        if not (0 <= rr < gw and 0 <= cc < gw):
                            continue
                        if k_f in (0, 1, 3):  # 0=stone, 1=ore, 3=small_tree
                            if r_m < 0.40:
                                continue
                            # 路中线上的微石只加中度惩罚，路外的大石块直接硬阻挡+外圈强惩罚
                            on_road = bool(road_mask[rr, cc] or road_2d_line_mask[rr, cc])
                            if r_m >= 1.15 and not on_road:
                                rad_c = max(1, int(round(min(3.0, r_m * 0.65) / self.cell)))
                                r0, r1 = max(0, rr - rad_c), min(gw - 1, rr + rad_c)
                                c0, c1 = max(0, cc - rad_c), min(gw - 1, cc + rad_c)
                                hard_block[r0:r1 + 1, c0:c1 + 1] = True
                            # 外围避让圈（中心 +5.0，1~2 格 +2.2）
                            pad_c = max(1, int(round((r_m + 1.6) / self.cell)))
                            r0, r1 = max(0, rr - pad_c), min(gw - 1, rr + pad_c)
                            c0, c1 = max(0, cc - pad_c), min(gw - 1, cc + pad_c)
                            micro_pen[r0:r1 + 1, c0:c1 + 1] = np.maximum(micro_pen[r0:r1 + 1, c0:c1 + 1], 2.2)
                            micro_pen[rr, cc] = max(float(micro_pen[rr, cc]), 5.5)
                        elif k_f in (2, 4):  # bush / fibre: 轻度偏好避开
                            micro_pen[rr, cc] = max(float(micro_pen[rr, cc]), 0.8)

        # 4) 全高树木树干切片阻挡 + 空中全高树冠顶高（来自 .apnav trees [mx, y0, my, r_map, y1]）
        air_obs_h = self.obs_h.copy()
        if pack is not None and pack.get('trees') is not None:
            trees = pack['trees']
            if len(trees) > 0:
                for row in trees:
                    mx, y0_t, my, r_map, y1_t = (
                        float(row[0]), float(row[1]), float(row[2]), float(row[3]), float(row[4])
                    )
                    r_m = r_map / max(1e-6, self.scale)
                    rr, cc = self.map_to_rc(mx, my)
                    if not (0 <= rr < gw and 0 <= cc < gw):
                        continue
                    on_road = bool(road_mask[rr, cc])
                    if not on_road:
                        core_c = max(0, int(round(min(2.8, r_m * 0.45) / self.cell)))
                        r0, r1 = max(0, rr - core_c), min(gw - 1, rr + core_c)
                        c0, c1 = max(0, cc - core_c), min(gw - 1, cc + core_c)
                        hard_block[r0:r1 + 1, c0:c1 + 1] = True
                    pad_c = max(1, int(round(min(4.0, r_m * 0.8 + 1.2) / self.cell)))
                    r0, r1 = max(0, rr - pad_c), min(gw - 1, rr + pad_c)
                    c0, c1 = max(0, cc - pad_c), min(gw - 1, cc + pad_c)
                    micro_pen[r0:r1 + 1, c0:c1 + 1] = np.maximum(micro_pen[r0:r1 + 1, c0:c1 + 1], 2.5)
                    # 空中全高碰撞：写入完整树冠高度（最高 75m），飞行前瞻与 3D 航路均据此防撞
                    top_z = min(y1_t, y0_t + 75.0)
                    if top_z > y0_t + 1.5:
                        canopy_c = max(1, int(round(min(9.0, max(2.4, r_m * 1.15)) / self.cell)))
                        cr0, cr1 = max(0, rr - canopy_c), min(gw - 1, rr + canopy_c)
                        cc0, cc1 = max(0, cc - canopy_c), min(gw - 1, cc + canopy_c)
                        air_obs_h[cr0:cr1 + 1, cc0:cc1 + 1] = np.maximum(
                            air_obs_h[cr0:cr1 + 1, cc0:cc1 + 1], top_z
                        )

        air_bool = air_mask > 0
        self.air_wall_mask = air_bool
        self.air_wall_dist = cv2.distanceTransform((~air_bool).astype(np.uint8), cv2.DIST_L2, 3)
        self.air_obs_h = air_obs_h
        # 空气墙与实体树干/巨石均从可通行掩码扣除
        self.land_passable = self.land_passable & (~air_bool) & (~hard_block)
        self.passable = self.passable & (~air_bool) & (~hard_block)
        self.wall_dist = cv2.distanceTransform(self.land_passable.astype(np.uint8), cv2.DIST_L2, 3)
        self.road_dist = cv2.distanceTransform((road_mask == 0).astype(np.uint8), cv2.DIST_L2, 3)
        # 5) 2D 地图修复路网主干优先层（合并掩码 + 折线中心，受 3D 碰撞/坡度/空气墙保护）
        self.road_2d_dist: np.ndarray | None = None
        r2d_mask = (road_2d_line_mask > 0) & self.passable
        r2d_dir = _find_nav_dir(root, f'road_2d_soft_{self.sid}.png')
        if r2d_dir is not None:
            r2d_img = cv2.imread(str(r2d_dir / f'road_2d_soft_{self.sid}.png'), cv2.IMREAD_GRAYSCALE)
            if r2d_img is not None and r2d_img.shape == (gw, gw):
                r2d_mask = r2d_mask | ((r2d_img > 127) & self.passable)
        if r2d_mask.any():
            self.road_2d_dist = cv2.distanceTransform((~r2d_mask).astype(np.uint8), cv2.DIST_L2, 3)
        self.micro_pen = micro_pen

    def _init_stuck_memory(self, root: Path) -> None:
        nav_dir = _find_nav_dir(root, f'nav_{self.sid}.apnav')
        if nav_dir is None:
            nav_dir = root / 'assets' / 'map' / 'nav_exp'
        self._stuck_path = nav_dir / f'stuck_memory_{self.map_id}.json'
        self._stuck_entries = []
        self.stuck_pen = np.zeros((self.gw, self.gw), dtype=np.float32)
        if self._stuck_path.is_file():
            try:
                raw = json.loads(self._stuck_path.read_text(encoding='utf-8'))
                if isinstance(raw, list):
                    self._stuck_entries = [e for e in raw if isinstance(e, dict) and 'mx' in e and 'my' in e]
            except Exception:
                self._stuck_entries = []
        self._rebuild_stuck_grid()

    def _rebuild_stuck_grid(self) -> None:
        gw = self.gw
        grid = np.zeros((gw, gw), dtype=np.float32)
        now = time.time()
        alive: list[dict] = []
        for e in self._stuck_entries:
            age_days = max(0.0, (now - float(e.get('last_ts', now))) / 86400.0)
            half_life = 3.0 if e.get('main_road') else 14.0
            eff_w = float(e.get('weight', 6.0)) * (0.5 ** (age_days / half_life))
            if eff_w < 0.45:
                continue
            alive.append(e)
            rr, cc = self.map_to_rc(float(e['mx']), float(e['my']))
            rad_c = max(1, int(round(float(e.get('radius_m', 4.0)) / self.cell)))
            r0, r1 = max(0, rr - rad_c), min(gw - 1, rr + rad_c)
            c0, c1 = max(0, cc - rad_c), min(gw - 1, cc + rad_c)
            yy, xx = np.ogrid[r0:r1 + 1, c0:c1 + 1]
            d = np.hypot(yy - rr, xx - cc)
            falloff = np.clip(1.0 - d / (rad_c + 0.6), 0.0, 1.0)
            grid[r0:r1 + 1, c0:c1 + 1] = np.maximum(grid[r0:r1 + 1, c0:c1 + 1], eff_w * falloff)
        self._stuck_entries = alive
        self.stuck_pen = grid

    def record_stuck_point(
        self,
        mx: float,
        my: float,
        *,
        ahead_xy: tuple[float, float] | None = None,
        weight: float = 7.5,
        radius_m: float = 4.2,
    ) -> dict:
        """记录实机卡点到持久化记忆惩罚表（带主干道误报保护）。"""
        pts_to_mark: list[tuple[float, float, float]] = [(float(mx), float(my), float(weight))]
        if ahead_xy is not None:
            dx = float(ahead_xy[0]) - float(mx)
            dy = float(ahead_xy[1]) - float(my)
            d_u = math.hypot(dx, dy)
            if d_u > 0.5:
                step_u = min(d_u * 0.5, 1.8 * self.scale)
                pts_to_mark.append((float(mx) + dx / d_u * step_u, float(my) + dy / d_u * step_u, float(weight) * 1.15))

        now = time.time()
        last_entry: dict = {}
        for px, py, base_w in pts_to_mark:
            rr, cc = self.map_to_rc(px, py)
            is_main_road = False
            if self.road_dist is not None and 0 <= rr < self.gw and 0 <= cc < self.gw:
                if float(self.road_dist[rr, cc]) <= 1.2 and float(self.wall_dist[rr, cc]) >= 2.2:
                    is_main_road = True
            cap_w = 2.2 if is_main_road else 18.0
            add_w = min(cap_w, base_w * (0.35 if is_main_road else 1.0))

            merged = False
            for e in self._stuck_entries:
                if math.hypot(float(e['mx']) - px, float(e['my']) - py) / max(1e-6, self.scale) <= 3.0:
                    e['hits'] = int(e.get('hits', 1)) + 1
                    e['weight'] = round(min(cap_w, float(e.get('weight', add_w)) + (0.6 if is_main_road else 3.5)), 2)
                    e['last_ts'] = now
                    e['main_road'] = bool(e.get('main_road', False) or is_main_road)
                    last_entry = e
                    merged = True
                    break
            if not merged:
                last_entry = {
                    'mx': round(px, 1),
                    'my': round(py, 1),
                    'radius_m': round(radius_m, 1),
                    'weight': round(add_w, 2),
                    'hits': 1,
                    'main_road': is_main_road,
                    'last_ts': now,
                }
                self._stuck_entries.append(last_entry)

        self._rebuild_stuck_grid()
        if self._stuck_path is not None:
            try:
                self._stuck_path.parent.mkdir(parents=True, exist_ok=True)
                tmp = self._stuck_path.with_suffix('.tmp')
                tmp.write_text(json.dumps(self._stuck_entries, ensure_ascii=False, indent=2), encoding='utf-8')
                tmp.replace(self._stuck_path)
            except Exception:
                pass
        return last_entry

    def clear_stuck_memory(self) -> int:
        n = len(self._stuck_entries)
        self._stuck_entries = []
        self.stuck_pen = np.zeros((self.gw, self.gw), dtype=np.float32)
        if self._stuck_path is not None and self._stuck_path.is_file():
            try:
                self._stuck_path.unlink()
            except Exception:
                pass
        return n

    def map_to_rc(self, mx: float, my: float) -> tuple[int, int]:
        wx = mx / self.scale + self.ox
        wz = my / self.scale + self.oz
        c = int(np.clip(round((wx - self.xmin) / self.cell), 0, self.gw - 1))
        r = int(np.clip(round((wz - self.zmin) / self.cell), 0, self.gw - 1))
        return r, c

    def rc_to_map(self, r: int, c: int) -> tuple[float, float]:
        wx = self.xmin + c * self.cell
        wz = self.zmin + r * self.cell
        return round((wx - self.ox) * self.scale, 1), round((wz - self.oz) * self.scale, 1)

    def _count_valid_neighbors(self, r: int, c: int) -> int:
        if not (0 <= r < self.gw and 0 <= c < self.gw and self.passable[r, c]):
            return 0
        h0 = float(self.ground_h[r, c])
        if h0 < -1e8:
            return 0
        cnt = 0
        for dr in (-1, 0, 1):
            for dc in (-1, 0, 1):
                if dr == 0 and dc == 0:
                    continue
                nr, nc = r + dr, c + dc
                if 0 <= nr < self.gw and 0 <= nc < self.gw and self.passable[nr, nc]:
                    if abs(float(self.ground_h[nr, nc]) - h0) <= 2.8:
                        cnt += 1
        return cnt

    def snap_walkable(self, r: int, c: int, max_rad: int = 25, *, min_nbrs: int = 2) -> tuple[int, int] | None:
        if 0 <= r < self.gw and 0 <= c < self.gw and self.passable[r, c]:
            if min_nbrs <= 0 or self._count_valid_neighbors(r, c) >= min_nbrs:
                return r, c
        fallback: tuple[int, int] | None = (r, c) if (0 <= r < self.gw and 0 <= c < self.gw and self.passable[r, c]) else None
        for rad in range(1, max_rad + 1):
            r0, r1 = max(0, r - rad), min(self.gw - 1, r + rad)
            c0, c1 = max(0, c - rad), min(self.gw - 1, c + rad)
            sub = self.passable[r0:r1 + 1, c0:c1 + 1]
            if sub.any():
                ys, xs = np.where(sub)
                d2 = (ys + r0 - r) ** 2 + (xs + c0 - c) ** 2
                order = np.argsort(d2)
                if fallback is None:
                    j0 = int(order[0])
                    fallback = (int(ys[j0] + r0), int(xs[j0] + c0))
                if min_nbrs <= 0:
                    return fallback
                for j in order:
                    cr, cc = int(ys[int(j)] + r0), int(xs[int(j)] + c0)
                    if self._count_valid_neighbors(cr, cc) >= min_nbrs:
                        return cr, cc
        return fallback

    def _los_clear(self, p0: tuple[int, int], p1: tuple[int, int]) -> bool:
        r0, c0 = p0
        r1, c1 = p1
        steps = max(abs(r1 - r0), abs(c1 - c0))
        if steps == 0:
            return True
        prev_h = float(self.ground_h[r0, c0])
        mp = self.micro_pen
        sp = self.stuck_pen
        r2d = getattr(self, 'road_2d_dist', None)
        stay_on_2d = (
            r2d is not None
            and float(r2d[r0, c0]) <= 1.5
            and float(r2d[r1, c1]) <= 1.5
        )
        for k in range(1, steps + 1):
            rr = int(round(r0 + (r1 - r0) * k / steps))
            cc = int(round(c0 + (c1 - c0) * k / steps))
            # 拉直仅限干燥陆地且远离崖边/石块/树干/卡点记忆区，绝不斜切障碍或水域
            if not self.land_passable[rr, cc] or self.wall_dist[rr, cc] < (1.2 if stay_on_2d else 2.0):
                return False
            # 若起终点均在 2D 路网上，禁止拉直弦线偏离弯曲路面切进野地
            if stay_on_2d and float(r2d[rr, cc]) > 2.2:
                return False
            if mp is not None and float(mp[rr, cc]) >= (4.0 if stay_on_2d else 1.5):
                return False
            if sp is not None and float(sp[rr, cc]) >= 1.5:
                return False
            h = float(self.ground_h[rr, cc])
            if abs(h - prev_h) > 1.1:
                return False
            prev_h = h
        return True

    def _get_mesh3d(self) -> dict | None:
        if self._mesh3d is False:
            return None
        if isinstance(self._mesh3d, dict):
            return self._mesh3d
        nav_dir = _find_nav_dir(self.root, f'nav_mesh_{self.sid}.npz')
        if nav_dir is None:
            self._mesh3d = False
            return None
        try:
            nm = np.load(nav_dir / f'nav_mesh_{self.sid}.npz')
            if 'link_starts' not in nm.files or 'links' not in nm.files:
                self._mesh3d = False
                return None
            verts = nm['vertices'].astype(np.float32)
            tris = nm['triangles'].astype(np.int32)
            tags = nm['tags'].astype(np.uint8)
            link_starts = nm['link_starts'].astype(np.int32)
            links = nm['links'].astype(np.int32)
            centroids = verts[tris].mean(axis=1)
            self._mesh3d = {
                'cx': centroids[:, 0].copy(),
                'cy': centroids[:, 1].copy(),
                'cz': centroids[:, 2].copy(),
                'tags': tags,
                'link_starts': link_starts,
                'links': links,
            }
            return self._mesh3d
        except Exception:
            self._mesh3d = False
            return None

    def _find_ground_path_3d_mesh(
        self,
        start_xy: tuple[float, float],
        goal_xy: tuple[float, float],
        *,
        max_seg_m: float = 24.0,
    ) -> list[tuple[float, float]]:
        """基于 3D 多层可行走导航网格（邻接图）的地面寻路，解决双层楼梯/立交/洞口遮挡断路。"""
        m = self._get_mesh3d()
        if m is None:
            return []
        cx, cy, cz = m['cx'], m['cy'], m['cz']
        tags, ls, lk = m['tags'], m['link_starts'], m['links']

        swx = start_xy[0] / self.scale + self.ox
        swz = start_xy[1] / self.scale + self.oz
        gwx = goal_xy[0] / self.scale + self.ox
        gwz = goal_xy[1] / self.scale + self.oz

        def _snap_tri(wx: float, wz: float, ref_h: float | None) -> int | None:
            d2 = (cx - wx) ** 2 + (cz - wz) ** 2
            near = np.where(d2 <= 36.0)[0]
            if len(near) == 0:
                best = int(np.argmin(d2))
                return best if float(d2[best]) <= 225.0 else None
            if ref_h is not None and ref_h > -1e8:
                # 优先选高程接近参考高度且水平最近的三角形
                score = d2[near] + np.minimum(np.abs(cy[near] - ref_h), 20.0) ** 2 * 0.5
                return int(near[int(np.argmin(score))])
            return int(near[int(np.argmin(d2[near]))])

        sr, sc = self.map_to_rc(*start_xy)
        gr, gc = self.map_to_rc(*goal_xy)
        sh = float(self.ground_h[sr, sc]) if (0 <= sr < self.gw and 0 <= sc < self.gw) else None
        gh_goal = float(self.ground_h[gr, gc]) if (0 <= gr < self.gw and 0 <= gc < self.gw) else None
        st = _snap_tri(swx, swz, sh)
        gt = _snap_tri(gwx, gwz, gh_goal)
        if st is None or gt is None:
            return []

        gx, gz = float(cx[gt]), float(cz[gt])
        r2d = getattr(self, 'road_2d_dist', None)
        gw = self.gw
        xmin, zmin, cell = self.xmin, self.zmin, self.cell

        pq: list[tuple[float, float, int]] = [(0.0, 0.0, st)]
        g_score: dict[int, float] = {st: 0.0}
        came: dict[int, int] = {}
        found = False
        expansions = 0
        while pq:
            _, g, u = heapq.heappop(pq)
            if u == gt:
                found = True
                break
            if g > g_score.get(u, 1e18):
                continue
            expansions += 1
            if expansions > 100000:
                break
            ux, uy, uz = float(cx[u]), float(cy[u]), float(cz[u])
            for idx in range(int(ls[u]), int(ls[u + 1])):
                v = int(lk[idx])
                vx, vy, vz = float(cx[v]), float(cy[v]), float(cz[v])
                dy = vy - uy
                if dy > 2.2 or dy < -18.0:
                    continue
                d3 = math.hypot(math.hypot(vx - ux, vz - uz), dy)
                tg = int(tags[v])
                if tg == 1:
                    mult = 3.2
                elif tg == 4:
                    mult = 0.65
                else:
                    mult = 1.0
                    if r2d is not None:
                        rc_c = int(round((vx - xmin) / cell))
                        rc_r = int(round((vz - zmin) / cell))
                        if 0 <= rc_r < gw and 0 <= rc_c < gw:
                            r2_d = float(r2d[rc_r, rc_c])
                            if r2_d <= 1.2:
                                mult = 0.60
                            elif r2_d <= 2.2:
                                mult = 0.75
                slope_pen = (dy * 0.35) if dy > 0.0 else (min(-dy, 15.0) * 0.20)
                ng = g + max(0.1, d3) * mult + slope_pen
                if ng < g_score.get(v, 1e18):
                    g_score[v] = ng
                    came[v] = u
                    heur = math.hypot(gx - vx, gz - vz) * 0.55
                    heapq.heappush(pq, (ng + heur, ng, v))

        if not found:
            return []

        tri_path = [gt]
        cur = gt
        while cur in came:
            cur = came[cur]
            tri_path.append(cur)
        tri_path.reverse()

        pts3d = [(float(cx[t]), float(cy[t]), float(cz[t])) for t in tri_path]

        # 3D 弦距抽稀（保留所有转角、折返平台与高程变化，绝不跨层拉直）
        def _dp3d(pts: list[tuple[float, float, float]], eps_xz: float = 0.8, eps_y: float = 0.45) -> list[tuple[float, float, float]]:
            if len(pts) <= 2:
                return pts
            a, b = pts[0], pts[-1]
            dx, dy_ab, dz = b[0] - a[0], b[1] - a[1], b[2] - a[2]
            seg_xz2 = dx * dx + dz * dz
            best_i = -1
            best_ratio = 1.0
            for k in range(1, len(pts) - 1):
                px, py, pz = pts[k]
                if seg_xz2 > 1e-6:
                    t = max(0.0, min(1.0, ((px - a[0]) * dx + (pz - a[2]) * dz) / seg_xz2))
                else:
                    t = 0.0
                qx, qy, qz = a[0] + dx * t, a[1] + dy_ab * t, a[2] + dz * t
                err_xz = math.hypot(px - qx, pz - qz)
                err_y = abs(py - qy)
                ratio = max(err_xz / eps_xz, err_y / eps_y)
                if ratio > best_ratio:
                    best_ratio = ratio
                    best_i = k
            if best_i > 0:
                left = _dp3d(pts[:best_i + 1], eps_xz, eps_y)
                right = _dp3d(pts[best_i:], eps_xz, eps_y)
                return left[:-1] + right
            return [a, b]

        simp = _dp3d(pts3d)
        # 按 max_seg_m 细分长直段
        dense_w: list[tuple[float, float]] = [(simp[0][0], simp[0][2])]
        for a, b in zip(simp, simp[1:]):
            dist_w = math.hypot(b[0] - a[0], b[2] - a[2])
            if dist_w > max_seg_m:
                n_sub = int(math.ceil(dist_w / max_seg_m))
                for k in range(1, n_sub + 1):
                    dense_w.append((a[0] + (b[0] - a[0]) * k / n_sub, a[2] + (b[2] - a[2]) * k / n_sub))
            else:
                dense_w.append((b[0], b[2]))
        return [
            (round((wx - self.ox) * self.scale, 1), round((wz - self.oz) * self.scale, 1))
            for wx, wz in dense_w
        ]

    def find_ground_path(self, start_xy: tuple[float, float], goal_xy: tuple[float, float], *, max_seg_m: float = 24.0) -> list[tuple[float, float]]:
        s0 = self.snap_walkable(*self.map_to_rc(*start_xy))
        g0 = self.snap_walkable(*self.map_to_rc(*goal_xy))
        if s0 is None or g0 is None:
            return []
        sr, sc = s0
        gr, gc = g0
        pq: list[tuple[float, float, int, int]] = [(0.0, 0.0, sr, sc)]
        g_score: dict[tuple[int, int], float] = {(sr, sc): 0.0}
        came: dict[tuple[int, int], tuple[int, int]] = {}
        nbrs = [
            (-1, 0, 1.0), (1, 0, 1.0), (0, -1, 1.0), (0, 1, 1.0),
            (-1, -1, 1.4142), (1, -1, 1.4142), (-1, 1, 1.4142), (1, 1, 1.4142),
        ]
        passable = self.passable
        gh = self.ground_h
        oh = self.obs_h
        tg = self.tag_grid
        wd = self.wall_dist
        rd = self.road_dist
        r2d = getattr(self, 'road_2d_dist', None)
        mp = self.micro_pen
        sp = self.stuck_pen
        gw = self.gw

        raw_path: list[tuple[int, int]] | None = None
        while pq:
            _, g, r, c = heapq.heappop(pq)
            if (r, c) == (gr, gc):
                p = [(r, c)]
                while (r, c) in came:
                    r, c = came[(r, c)]
                    p.append((r, c))
                p.reverse()
                raw_path = p
                break
            if g > g_score.get((r, c), 1e18):
                continue
            h_cur = float(gh[r, c])
            prev_rc = came.get((r, c))
            pdr = (r - prev_rc[0]) if prev_rc is not None else 0
            pdc = (c - prev_rc[1]) if prev_rc is not None else 0
            for dr, dc, base_cost in nbrs:
                nr, nc = r + dr, c + dc
                if 0 <= nr < gw and 0 <= nc < gw and passable[nr, nc]:
                    nh = float(gh[nr, nc])
                    dh_raw = nh - h_cur
                    # 上坡严格限制 <=1.8m/格；下坡因无坠落伤害，在无护栏/矮墙遮挡且落点为开阔陆地时允许高->低直接下落
                    if dh_raw > 1.8 or dh_raw < -18.0:
                        continue
                    if dh_raw < -2.2:
                        # 陡坡/低崖下落安全校验：起跳与落点均无 0.5m~4.5m 护栏/石头阻挡，且落点为开阔干燥陆地
                        oh_cur = float(oh[r, c])
                        oh_nxt = float(oh[nr, nc])
                        if (h_cur + 0.5 < oh_cur < h_cur + 4.5) or (h_cur + 0.5 < oh_nxt < h_cur + 4.5):
                            continue
                        if not self.land_passable[nr, nc] or float(wd[nr, nc]) < 1.5:
                            continue
                    if dh_raw > 1.2:
                        slope_pen = dh_raw * 2.8
                    elif dh_raw > 0.6:
                        slope_pen = dh_raw * 1.2
                    elif dh_raw > 0.0:
                        slope_pen = dh_raw * 0.45
                    elif dh_raw < -2.2:
                        slope_pen = 0.6 + min(-dh_raw, 15.0) * 0.25
                    elif dh_raw < -1.2:
                        slope_pen = (-dh_raw) * 0.65
                    else:
                        slope_pen = (-dh_raw) * 0.25

                    t_cell = int(tg[nr, nc])
                    r_d = float(rd[nr, nc]) if rd is not None else (0.0 if t_cell == 4 else 99.0)
                    r2_d = float(r2d[nr, nc]) if r2d is not None else 99.0
                    on_2d_road = (r2_d <= 1.2)
                    if t_cell == 1:
                        # 水面可游泳但优先走桥/陆地；若水中有石头/桥墩碰撞体(>0.8m)则重罚避开
                        obs_top = float(oh[nr, nc])
                        if obs_top > -1e8 and nh > -1e8 and obs_top > nh + 0.8:
                            mult = 8.0
                        else:
                            mult = 3.2
                    elif r2_d <= 1.0:
                        # 2D 修复路网核心走廊：最高优先级（强贴路，不再因路边矮墙/树影绕弯切野地）
                        mult = 0.56
                        d_wall = float(wd[nr, nc])
                        if d_wall < 1.2:
                            mult += 0.55
                    elif r2_d <= 2.2:
                        # 2D 修复路网路肩缓冲带
                        mult = 0.72
                        d_wall = float(wd[nr, nc])
                        if d_wall < 1.5:
                            mult += 1.0
                    elif t_cell == 4:
                        # 基础桥面
                        mult = 0.62
                        d_wall = float(wd[nr, nc])
                        if d_wall < 1.2:
                            mult += 0.6
                    elif r_d <= 1.0:
                        # 基础路网次级兜底（仅在 2D 路网未覆盖处温和引导）
                        mult = 0.84
                        d_wall = float(wd[nr, nc])
                        if d_wall < 1.5:
                            mult += 1.4
                    elif r_d <= 2.2:
                        mult = 0.90
                        d_wall = float(wd[nr, nc])
                        if d_wall < 1.8:
                            mult += 1.8
                    else:
                        mult = 1.00
                        d_wall = float(wd[nr, nc])
                        if d_wall < 1.8:
                            mult += 3.0
                        elif d_wall < 2.8:
                            mult += 1.1
                        elif d_wall < 4.0:
                            mult += 0.35

                    raw_mp = float(mp[nr, nc]) if mp is not None else 0.0
                    # 在已验证的 2D 路面上衰减路边微石/灌木外圈惩罚，避免无端把路径踢出道路绕弯
                    obs_pen = (raw_mp * 0.25 if on_2d_road else raw_mp) + (float(sp[nr, nc]) if sp is not None else 0.0)
                    # 转向平滑代价：减少锯齿和急转弯
                    turn_pen = 0.0
                    if prev_rc is not None and (dr != pdr or dc != pdc):
                        dot = dr * pdr + dc * pdc
                        if dot <= 0:
                            turn_pen = 0.55
                        else:
                            turn_pen = 0.14

                    ng = g + base_cost * mult + slope_pen + obs_pen + turn_pen
                    if ng < g_score.get((nr, nc), 1e18):
                        g_score[(nr, nc)] = ng
                        came[(nr, nc)] = (r, c)
                        heur = math.hypot(gr - nr, gc - nc) * 0.55
                        heapq.heappush(pq, (ng + heur, ng, nr, nc))

            # 单向高->低安全跳崖边：当处于无护栏崖边（距边界 <=2.2 格）时，允许跨过 1~2 格垂直崖面直接落向下方开阔陆地
            oh_cur = float(oh[r, c])
            if float(wd[r, c]) <= 2.2 and not (h_cur + 0.5 < oh_cur < h_cur + 4.5):
                for dr, dc, step_len in nbrs:
                    blocked = False
                    for k in (2, 3):
                        mr, mc = r + dr * (k - 1), c + dc * (k - 1)
                        nr, nc = r + dr * k, c + dc * k
                        if not (0 <= nr < gw and 0 <= nc < gw):
                            break
                        oh_mid = float(oh[mr, mc])
                        gh_mid = float(gh[mr, mc])
                        if (h_cur + 0.5 < oh_mid < h_cur + 4.5) or (gh_mid > -1e8 and gh_mid > h_cur + 0.6):
                            blocked = True
                            break
                        if blocked:
                            break
                        if self.land_passable[nr, nc] and float(wd[nr, nc]) >= 1.8:
                            nh = float(gh[nr, nc])
                            dh_drop = nh - h_cur
                            if -35.0 <= dh_drop <= -2.0:
                                oh_nxt = float(oh[nr, nc])
                                if not (h_cur + 0.5 < oh_nxt < h_cur + 4.5):
                                    jump_cost = step_len * k * 1.15 + 1.2 + (-dh_drop) * 0.15
                                    ng = g + jump_cost
                                    if ng < g_score.get((nr, nc), 1e18):
                                        g_score[(nr, nc)] = ng
                                        came[(nr, nc)] = (r, c)
                                        heur = math.hypot(gr - nr, gc - nc) * 0.55
                                        heapq.heappush(pq, (ng + heur, ng, nr, nc))
                            break

        if not raw_path:
            # 2D 单层高度图在多层楼梯/立交/涵洞处会被上层覆盖导致断路：优先切 3D 导航网格寻路
            mesh_pts = self._find_ground_path_3d_mesh(start_xy, goal_xy, max_seg_m=max_seg_m)
            if mesh_pts:
                return mesh_pts
            if g_score:
                best_rc = min(g_score.keys(), key=lambda rc: (rc[0] - gr) ** 2 + (rc[1] - gc) ** 2)
                if (
                    math.hypot(best_rc[0] - gr, best_rc[1] - gc) * self.cell <= 18.0
                    and abs(float(gh[best_rc[0], best_rc[1]]) - float(gh[gr, gc])) <= 3.2
                ):
                    r, c = best_rc
                    p = [(r, c)]
                    while (r, c) in came:
                        r, c = came[(r, c)]
                        p.append((r, c))
                    p.reverse()
                    raw_path = p

        if not raw_path:
            return []

        # Line-of-sight string-pulling (路径拉直，去掉锯齿；严禁跨楼梯折返/高差断崖偷懒拉直)
        pulled = [raw_path[0]]
        i = 0
        while i < len(raw_path) - 1:
            j = len(raw_path) - 1
            while j > i + 1:
                p_i, p_j = raw_path[i], raw_path[j]
                steps_ij = max(abs(p_j[0] - p_i[0]), abs(p_j[1] - p_i[1]))
                # 若 A* 绕行步数远超两点 2D 网格距（典型折返楼梯/栏杆隔离），禁止跨层短接
                if (
                    steps_ij <= 3
                    and (j - i) > max(steps_ij * 2, 4)
                    and abs(float(gh[p_j[0], p_j[1]]) - float(gh[p_i[0], p_i[1]])) > 0.8
                ):
                    j -= 1
                    continue
                if self._los_clear(p_i, p_j):
                    break
                j -= 1
            pulled.append(raw_path[j])
            i = j

        # Subdivide very long straight segments so in-game ground steering stays tight on roads
        max_cells = max(4.0, max_seg_m / self.cell)
        dense: list[tuple[int, int]] = [pulled[0]]
        for a, b in zip(pulled, pulled[1:]):
            dist_c = math.hypot(b[0] - a[0], b[1] - a[1])
            if dist_c > max_cells:
                n_sub = int(math.ceil(dist_c / max_cells))
                for k in range(1, n_sub + 1):
                    rr = int(round(a[0] + (b[0] - a[0]) * k / n_sub))
                    cc = int(round(a[1] + (b[1] - a[1]) * k / n_sub))
                    dense.append((rr, cc))
            else:
                dense.append(b)

        return [self.rc_to_map(r, c) for r, c in dense]

    def in_bounds_map(self, mx: float, my: float) -> bool:
        r, c = self.map_to_rc(mx, my)
        return 0 <= r < self.gw and 0 <= c < self.gw and bool(self.ground_h[r, c] > -1e8 or self.passable[r, c])

    def is_los_clear_map(self, a_xy: tuple[float, float], b_xy: tuple[float, float]) -> bool:
        s0 = self.snap_walkable(*self.map_to_rc(*a_xy))
        g0 = self.snap_walkable(*self.map_to_rc(*b_xy))
        if s0 is None or g0 is None:
            return False
        return self._los_clear(s0, g0)

    def ray_clear_distance_m(
        self,
        start_xy: tuple[float, float],
        heading_deg: float,
        *,
        max_m: float = 20.0,
        step_m: float = 1.5,
        min_wall_m: float = 1.4,
    ) -> tuple[float, tuple[float, float]]:
        """Cast a 2D ground navmesh ray from start_xy along math heading_deg (0=+x, 90=+y)."""
        s0 = self.snap_walkable(*self.map_to_rc(*start_xy), max_rad=8)
        if s0 is None:
            return 0.0, start_xy
        rad = math.radians(heading_deg)
        ux = math.cos(rad) * self.scale
        uy = math.sin(rad) * self.scale
        prev_h = float(self.ground_h[s0[0], s0[1]])
        last_d = 0.0
        last_xy = start_xy
        n_steps = max(1, int(math.ceil(max_m / max(0.5, step_m))))
        for k in range(1, n_steps + 1):
            d_m = min(max_m, k * step_m)
            px = start_xy[0] + ux * d_m
            py = start_xy[1] + uy * d_m
            r, c = self.map_to_rc(px, py)
            if not (0 <= r < self.gw and 0 <= c < self.gw):
                break
            if not self.passable[r, c]:
                break
            h = float(self.ground_h[r, c])
            if h < -1e8 or abs(h - prev_h) > 2.8:
                break
            if d_m >= 2.2 and (float(self.wall_dist[r, c]) * self.cell) < min_wall_m:
                break
            prev_h = h
            last_d = d_m
            last_xy = (px, py)
        return last_d, last_xy

    def nav_path_distance_m(
        self,
        a_xy: tuple[float, float],
        b_xy: tuple[float, float],
        *,
        max_m: float = 55.0,
    ) -> float | None:
        """Bounded A* returning walkable ground distance in meters, or None if unreachable within max_m."""
        s0 = self.snap_walkable(*self.map_to_rc(*a_xy), max_rad=10)
        g0 = self.snap_walkable(*self.map_to_rc(*b_xy), max_rad=10)
        if s0 is None or g0 is None:
            return None
        if s0 == g0:
            return 0.0
        max_cells = max_m / self.cell
        if math.hypot(g0[0] - s0[0], g0[1] - s0[1]) > max_cells:
            return None
        sr, sc = s0
        gr, gc = g0
        pq: list[tuple[float, float, int, int]] = [(0.0, 0.0, sr, sc)]
        g_score: dict[tuple[int, int], float] = {(sr, sc): 0.0}
        nbrs = (
            (-1, 0, 1.0), (1, 0, 1.0), (0, -1, 1.0), (0, 1, 1.0),
            (-1, -1, 1.4142), (1, -1, 1.4142), (-1, 1, 1.4142), (1, 1, 1.4142),
        )
        passable = self.passable
        gh = self.ground_h
        gw = self.gw
        while pq:
            f, g, r, c = heapq.heappop(pq)
            if f > max_cells:
                return None
            if (r, c) == (gr, gc):
                return g * self.cell
            if g > g_score.get((r, c), 1e18):
                continue
            h_cur = float(gh[r, c])
            for dr, dc, step_c in nbrs:
                nr, nc = r + dr, c + dc
                if 0 <= nr < gw and 0 <= nc < gw and passable[nr, nc]:
                    if abs(float(gh[nr, nc]) - h_cur) > 2.8:
                        continue
                    ng = g + step_c
                    if ng <= max_cells and ng < g_score.get((nr, nc), 1e18):
                        g_score[(nr, nc)] = ng
                        heapq.heappush(pq, (ng + math.hypot(gr - nr, gc - nc), ng, nr, nc))
        return None

    def check_target_ray_reachable(
        self,
        start_xy: tuple[float, float],
        heading_deg: float,
        fence_center_xy: tuple[float, float],
        fence_r_m: float,
        *,
        max_probe_m: float = 18.0,
        wall_block_m: float = 6.0,
    ) -> dict:
        """Check if a locked target along heading_deg is blocked by a building/wall or outside topological fence."""
        clear_m, probe_xy = self.ray_clear_distance_m(start_xy, heading_deg, max_m=max_probe_m)
        wall_blocked = clear_m < wall_block_m
        topo_dist_m = None
        cross_wall_fence = False
        if not wall_blocked:
            # Sample point 12m (or clear_m) along ray and verify topological reachability from fence center
            sample_m = min(clear_m, 12.0)
            rad = math.radians(heading_deg)
            s_xy = (
                start_xy[0] + math.cos(rad) * self.scale * sample_m,
                start_xy[1] + math.sin(rad) * self.scale * sample_m,
            )
            topo_limit = max(fence_r_m * 1.35, fence_r_m + 6.0)
            topo_dist_m = self.nav_path_distance_m(fence_center_xy, s_xy, max_m=topo_limit)
            if topo_dist_m is None:
                cross_wall_fence = True
        return {
            'clear_m': round(clear_m, 2),
            'wall_blocked': wall_blocked,
            'topo_dist_m': round(topo_dist_m, 2) if topo_dist_m is not None else None,
            'cross_wall_fence': cross_wall_fence,
            'probe_xy': probe_xy,
        }

    def sample_air_obstacle_top(
        self,
        mx: float,
        my: float,
        *,
        corridor_m: float = 6.0,
    ) -> tuple[float, float, bool]:
        """查询点周边走廊的 (3D建筑+全高树顶高, 地面高度, 是否贴近空气墙)。"""
        r, c = self.map_to_rc(mx, my)
        rad = max(1, int(round(corridor_m / self.cell)))
        r0, r1 = max(0, r - rad), min(self.gw - 1, r + rad)
        c0, c1 = max(0, c - rad), min(self.gw - 1, c + rad)
        sub_g = self.ground_h[r0:r1 + 1, c0:c1 + 1]
        sub_o = self.air_obs_h[r0:r1 + 1, c0:c1 + 1] if getattr(self, 'air_obs_h', None) is not None else self.obs_h[r0:r1 + 1, c0:c1 + 1]
        vg = sub_g[sub_g > -1e8]
        vo = sub_o[sub_o > -1e8]
        g_top = float(vg.max()) if len(vg) else 100.0
        o_top = float(vo.max()) if len(vo) else g_top
        near_aw = bool(self.air_wall_mask[r0:r1 + 1, c0:c1 + 1].any()) if getattr(self, 'air_wall_mask', None) is not None else False
        return max(g_top, o_top), g_top, near_aw

    def sample_safe_flight_alt(
        self,
        mx: float,
        my: float,
        *,
        base_agl_m: float = 10.0,
        clearance_m: float = 6.0,
        corridor_m: float = 8.0,
    ) -> float:
        o_top, g_top, _ = self.sample_air_obstacle_top(mx, my, corridor_m=corridor_m)
        return max(g_top + base_agl_m, o_top + clearance_m)

    def is_open_sky_pad(self, mx: float, my: float, *, pad_r_m: float = 4.0) -> bool:
        """判断 (mx, my) 是否为开阔可起降区（干燥陆地、无空气墙、头顶无洞顶/浓密树冠/建筑遮挡）。"""
        r, c = self.map_to_rc(mx, my)
        if not (0 <= r < self.gw and 0 <= c < self.gw and self.land_passable[r, c]):
            return False
        if float(self.wall_dist[r, c]) < 1.5:
            return False
        rad = max(1, int(round(pad_r_m / self.cell)))
        r0, r1 = max(0, r - rad), min(self.gw - 1, r + rad)
        c0, c1 = max(0, c - rad), min(self.gw - 1, c + rad)
        if getattr(self, 'air_wall_mask', None) is not None and bool(self.air_wall_mask[r0:r1 + 1, c0:c1 + 1].any()):
            return False
        g_here = float(self.ground_h[r, c])
        if g_here < -1e8:
            return False
        sub_o = self.air_obs_h[r0:r1 + 1, c0:c1 + 1] if getattr(self, 'air_obs_h', None) is not None else self.obs_h[r0:r1 + 1, c0:c1 + 1]
        vo = sub_o[sub_o > -1e8]
        if len(vo) and float(vo.max()) > g_here + 5.0:
            return False
        return True

    def find_nearest_open_sky(
        self,
        mx: float,
        my: float,
        *,
        max_search_m: float = 48.0,
    ) -> tuple[float, float] | None:
        """沿陆地连通域 BFS 搜索最近的开阔起降坪，用于洞穴/屋檐/密林下的地空衔接。"""
        if self.is_open_sky_pad(mx, my):
            return (float(mx), float(my))
        s0 = self.snap_walkable(*self.map_to_rc(mx, my), max_rad=15)
        if s0 is None:
            return None
        from collections import deque
        sr, sc = s0
        max_cells = max(4, int(round(max_search_m / self.cell)))
        q: deque[tuple[int, int, int]] = deque([(sr, sc, 0)])
        seen: set[tuple[int, int]] = {(sr, sc)}
        while q:
            r, c, d = q.popleft()
            if d > 0:
                px, py = self.rc_to_map(r, c)
                if self.is_open_sky_pad(px, py):
                    return (px, py)
            if d >= max_cells:
                continue
            h0 = float(self.ground_h[r, c])
            for dr, dc in ((-1, 0), (1, 0), (0, -1), (0, 1)):
                nr, nc = r + dr, c + dc
                if (nr, nc) in seen:
                    continue
                if 0 <= nr < self.gw and 0 <= nc < self.gw and self.land_passable[nr, nc]:
                    if abs(float(self.ground_h[nr, nc]) - h0) <= 2.4:
                        seen.add((nr, nc))
                        q.append((nr, nc, d + 1))
        return None

    def _air_los_clear(
        self,
        p0: tuple[int, int, float],
        p1: tuple[int, int, float],
        *,
        clearance_m: float = 6.0,
        cruise_agl_m: float = 12.0,
    ) -> bool:
        r0, c0, z0 = p0
        r1, c1, z1 = p1
        steps = max(abs(r1 - r0), abs(c1 - c0))
        if steps <= 2:
            return True
        aw = getattr(self, 'air_wall_mask', None)
        aoh = getattr(self, 'air_obs_h', None)
        if aoh is None:
            aoh = self.obs_h
        gh = self.ground_h
        for k in range(1, steps):
            t = k / steps
            rr = int(round(r0 + (r1 - r0) * t))
            cc = int(round(c0 + (c1 - c0) * t))
            if not (0 <= rr < self.gw and 0 <= cc < self.gw):
                return False
            if aw is not None and bool(aw[rr, cc]):
                return False
            zt = z0 + (z1 - z0) * t
            gv = float(gh[rr, cc])
            ov = float(aoh[rr, cc])
            req = max(
                (gv + cruise_agl_m - 2.0) if gv > -1e8 else -1e9,
                (ov + clearance_m - 1.0) if ov > -1e8 else -1e9,
            )
            if zt < req:
                return False
        return True

    def find_flight_path(
        self,
        start_xy: tuple[float, float],
        goal_xy: tuple[float, float],
        *,
        cruise_agl_m: float = 12.0,
        clearance_m: float = 6.0,
        max_seg_m: float = 36.0,
    ) -> list[dict]:
        """3D 低空防碰撞飞行 A*：硬避开空气墙，遇到高树/高塔/山峰优先横向绕行，矮障碍则平滑爬升越过。"""
        sr0, sc0 = self.map_to_rc(*start_xy)
        gr0, gc0 = self.map_to_rc(*goal_xy)
        stride = 2  # 4m 飞行网格步长，兼顾精度与跨图毫秒级响应
        sr, sc = (sr0 // stride) * stride, (sc0 // stride) * stride
        gr, gc = (gr0 // stride) * stride, (gc0 // stride) * stride
        gw = self.gw
        aw = getattr(self, 'air_wall_mask', None)
        awd = getattr(self, 'air_wall_dist', None)
        aoh = getattr(self, 'air_obs_h', None)
        if aoh is None:
            aoh = self.obs_h
        gh = self.ground_h

        def _req_alt(r: int, c: int) -> tuple[float, float, float]:
            r0, r1 = max(0, r - 2), min(gw - 1, r + 2)
            c0, c1 = max(0, c - 2), min(gw - 1, c + 2)
            sg = gh[r0:r1 + 1, c0:c1 + 1]
            so = aoh[r0:r1 + 1, c0:c1 + 1]
            vg = sg[sg > -1e8]
            vo = so[so > -1e8]
            gv = float(vg.max()) if len(vg) else 100.0
            ov = float(vo.max()) if len(vo) else gv
            return max(gv + cruise_agl_m, ov + clearance_m), gv, max(gv, ov)

        req_cache: dict[tuple[int, int], tuple[float, float, float]] = {}

        def _get_req(r: int, c: int) -> tuple[float, float, float]:
            v = req_cache.get((r, c))
            if v is None:
                v = _req_alt(r, c)
                req_cache[(r, c)] = v
            return v

        pq: list[tuple[float, float, int, int]] = [(0.0, 0.0, sr, sc)]
        g_score: dict[tuple[int, int], float] = {(sr, sc): 0.0}
        came: dict[tuple[int, int], tuple[int, int]] = {}
        nbrs = [
            (-stride, 0, 1.0), (stride, 0, 1.0), (0, -stride, 1.0), (0, stride, 1.0),
            (-stride, -stride, 1.4142), (stride, -stride, 1.4142),
            (-stride, stride, 1.4142), (stride, stride, 1.4142),
        ]
        step_m = self.cell * stride
        raw_rc: list[tuple[int, int]] | None = None
        expansions = 0
        while pq:
            _, g_val, r, c = heapq.heappop(pq)
            if abs(r - gr) <= stride and abs(c - gc) <= stride:
                p = [(gr, gc)] if (r, c) != (gr, gc) else []
                cur = (r, c)
                p.append(cur)
                while cur in came:
                    cur = came[cur]
                    p.append(cur)
                p.reverse()
                raw_rc = p
                break
            if g_val > g_score.get((r, c), 1e18):
                continue
            expansions += 1
            if expansions > 85000:
                break
            z_cur, _, _ = _get_req(r, c)
            prev_rc = came.get((r, c))
            pdr = (r - prev_rc[0]) if prev_rc is not None else 0
            pdc = (c - prev_rc[1]) if prev_rc is not None else 0
            for dr, dc, mult_d in nbrs:
                nr, nc = r + dr, c + dc
                if not (0 <= nr < gw and 0 <= nc < gw):
                    continue
                if aw is not None:
                    # 防止跨过空气墙（含中点检查）
                    mr, mc = (r + nr) // 2, (c + nc) // 2
                    if aw[nr, nc] or aw[mr, mc]:
                        continue
                z_nxt, g_nxt, o_nxt = _get_req(nr, nc)
                # 爬升代价（遇到 50~75m 巨树/高塔时，绕飞往往比硬爬升更划算）
                climb_m = max(0.0, z_nxt - z_cur)
                excess_obs_m = max(0.0, o_nxt - (g_nxt + cruise_agl_m))
                aw_pen = 0.0
                if awd is not None:
                    d_aw = float(awd[nr, nc])
                    if d_aw < 3.0:
                        aw_pen = (3.0 - d_aw) * 8.0
                turn_pen = 0.0
                if prev_rc is not None and (dr != pdr or dc != pdc):
                    turn_pen = 0.6
                ng = g_val + mult_d * step_m + climb_m * 2.4 + excess_obs_m * 0.55 + aw_pen + turn_pen
                if ng < g_score.get((nr, nc), 1e18):
                    g_score[(nr, nc)] = ng
                    came[(nr, nc)] = (r, c)
                    heur = math.hypot(gr - nr, gc - nc) * self.cell
                    heapq.heappush(pq, (ng + heur, ng, nr, nc))

        if not raw_rc:
            return []

        raw_3d = [(r, c, _get_req(r, c)[0]) for r, c in raw_rc]
        # 3D 碰撞感知拉直
        pulled = [raw_3d[0]]
        i = 0
        while i < len(raw_3d) - 1:
            j = len(raw_3d) - 1
            while j > i + 1:
                if self._air_los_clear(raw_3d[i], raw_3d[j], clearance_m=clearance_m, cruise_agl_m=cruise_agl_m):
                    break
                j -= 1
            pulled.append(raw_3d[j])
            i = j

        # 按 max_seg_m 补插中间点并计算每段净空与平滑升降秒数
        out: list[dict] = []
        prev_z: float | None = None
        for idx in range(len(pulled)):
            r0, c0, z0 = pulled[idx]
            if idx == 0:
                mx, my = float(start_xy[0]), float(start_xy[1])
                z_u, g_u, o_u = _get_req(r0, c0)
                out.append({
                    'x': round(mx, 1), 'y': round(my, 1),
                    'target_z': round(z_u, 1), 'ground_z': round(g_u, 1), 'obs_top_z': round(o_u, 1),
                    'climb_s': 0.0,
                })
                prev_z = z_u
                continue
            pr, pc, pz = pulled[idx - 1]
            seg_m = math.hypot(r0 - pr, c0 - pc) * self.cell
            n_sub = max(1, int(math.ceil(seg_m / max(12.0, max_seg_m))))
            for s in range(1, n_sub + 1):
                t = s / n_sub
                rr = int(round(pr + (r0 - pr) * t))
                cc = int(round(pc + (c0 - pc) * t))
                if idx == len(pulled) - 1 and s == n_sub:
                    mx, my = float(goal_xy[0]), float(goal_xy[1])
                else:
                    mx, my = self.rc_to_map(rr, cc)
                z_req, g_u, o_u = _get_req(rr, cc)
                z_line = pz + (z0 - pz) * t
                z_u = max(z_req, z_line)
                dz = (z_u - prev_z) if prev_z is not None else 0.0
                out.append({
                    'x': round(mx, 1), 'y': round(my, 1),
                    'target_z': round(z_u, 1), 'ground_z': round(g_u, 1), 'obs_top_z': round(o_u, 1),
                    'climb_s': round(vertical_seconds_smooth(dz), 2),
                })
                prev_z = z_u
        return out

    def plan_ground_air_transition(
        self,
        start_xy: tuple[float, float],
        goal_xy: tuple[float, float],
        *,
        min_flight_dist_m: float = 55.0,
        cruise_agl_m: float = 12.0,
        clearance_m: float = 6.0,
    ) -> dict:
        """地+空低空衔接联合规划：短距走地面；长距自动处理洞穴/屋檐/密林下的地面出洞起飞→3D防撞飞行→开阔坪降落→地面进点。"""
        dist_m = math.hypot(goal_xy[0] - start_xy[0], goal_xy[1] - start_xy[1]) / max(1e-6, self.scale)
        if dist_m < min_flight_dist_m:
            gpath = self.find_ground_path(start_xy, goal_xy)
            if gpath:
                return {
                    'mode': 'ground',
                    'distance_m': round(dist_m, 1),
                    'legs': [{'phase': 'ground', 'points': [{'x': x, 'y': y} for x, y in gpath]}],
                }

        takeoff_xy = start_xy
        exit_leg: list[tuple[float, float]] = []
        if not self.is_open_sky_pad(*start_xy):
            pad = self.find_nearest_open_sky(*start_xy)
            if pad is not None:
                exit_leg = self.find_ground_path(start_xy, pad)
                if exit_leg:
                    takeoff_xy = pad

        landing_xy = goal_xy
        approach_leg: list[tuple[float, float]] = []
        if not self.is_open_sky_pad(*goal_xy):
            pad = self.find_nearest_open_sky(*goal_xy)
            if pad is not None:
                approach_leg = self.find_ground_path(pad, goal_xy)
                if approach_leg:
                    landing_xy = pad

        flight_leg = self.find_flight_path(takeoff_xy, landing_xy, cruise_agl_m=cruise_agl_m, clearance_m=clearance_m)
        legs: list[dict] = []
        if exit_leg:
            legs.append({'phase': 'ground_exit', 'points': [{'x': x, 'y': y} for x, y in exit_leg]})
        if flight_leg:
            legs.append({'phase': 'flight', 'points': flight_leg})
        if approach_leg:
            legs.append({'phase': 'ground_approach', 'points': [{'x': x, 'y': y} for x, y in approach_leg]})
        return {
            'mode': 'hybrid' if (exit_leg or approach_leg) else 'flight',
            'distance_m': round(dist_m, 1),
            'takeoff_xy': [round(takeoff_xy[0], 1), round(takeoff_xy[1], 1)],
            'landing_xy': [round(landing_xy[0], 1), round(landing_xy[1], 1)],
            'legs': legs,
        }


def get_nav_astar(root: Path, map_id: str) -> NavAStarGraph | None:
    mid = str(map_id or '')
    if mid in _NAV_CACHE:
        return _NAV_CACHE[mid]
    sid = _MAP_SCENE_IDS.get(mid)
    if sid is None:
        _NAV_CACHE[mid] = None
        return None
    try:
        g = NavAStarGraph(root, mid, sid)
        _NAV_CACHE[mid] = g
        return g
    except Exception:
        _NAV_CACHE[mid] = None
        return None
