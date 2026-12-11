"""离线烘焙 APAP 自研紧凑二进制导航包 (.apnav)。

输入：原始 nav_mesh_<sid>.npz 与 colliders_<sid>.npz（及可选名称表仅用于离线过滤杂草装饰）。
输出：nav_<sid>.apnav（魔数 APNV + zlib 压缩块），仅保留去名化、减面后的轻量导航与预览数据：
  1) 2m 精度 A* 栅格（tag_grid uint8, 量化地面高 uint16, 量化全量障碍顶高 uint16）
  2) 4m 精度 512x512 精细地形高度图（uint16）
  3) 去名化、减面后的 3D 障碍简化包围盒与树木柱体表（供 3D 地形界面预览）
"""
from __future__ import annotations

import argparse
import base64
import json
import re
import struct
import sys
import zlib
from pathlib import Path

import cv2
import numpy as np

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from src.map.terrain import _MAP_SCENE_IDS, _decimate_mesh_grid, _load_transform, load_terrain_heightmap

APNV_MAGIC = b'APNV'
APNV_VERSION = 1

_EXCL_CLUTTER = re.compile(
    r'grass|bush|flower|shrub|weed|ground|terrain|water|dirt|sand|mud|leaf|vine|'
    r'barrel|crate|pot|vase|chair|table|lamp|torch|gravel|pebble|nest|feather',
    re.I,
)
_IS_ARCH = re.compile(
    r'house|build|bridge|tower|wall|gate|arch|ruin|village|town|mill|roof|tent|'
    r'pavilion|camp|dock|pier|stair|barn|shed|hut|castle|pillar|column|temple|'
    r'shrine|gazebo|cabin|inn|shop|forge|home_build|fort|keep|hall|plaza|altar|totem|fence',
    re.I,
)


def _quantize_u16_with_invalid(arr: np.ndarray, invalid_thresh: float = -1e8) -> tuple[float, float, np.ndarray]:
    valid = arr > invalid_thresh
    if not valid.any():
        return 0.0, 0.02, np.full(arr.shape, 65535, dtype=np.uint16)
    vmin = float(arr[valid].min())
    vmax = float(arr[valid].max())
    step = max(0.02, (vmax - vmin) / 65534.0)
    out = np.full(arr.shape, 65535, dtype=np.uint16)
    q = np.clip(np.round((arr[valid] - vmin) / step), 0, 65534).astype(np.uint16)
    out[valid] = q
    return vmin, step, out


def bake_scene(
    root: Path,
    map_id: str,
    sid: int,
    nav_mesh_path: Path,
    colliders_path: Path | None,
    names_path: Path | None,
    out_path: Path,
    *,
    ground_band_m: float = 0.0,
) -> dict:
    gw = 1100
    cell = 2.0
    xmin = zmin = -1100.0

    nm = np.load(nav_mesh_path)
    verts_nm = nm['vertices'].astype(np.float32)
    tris_nm = nm['triangles'].astype(np.int32)
    tags_nm = nm['tags'].astype(np.int32)

    # 1) 2m tag_grid (255=blocked, 1=water, 0=ground, 4=road)
    tag_grid = np.full((gw, gw), 255, dtype=np.uint8)
    tri_v = verts_nm[tris_nm]
    tri_px = np.empty((len(tris_nm), 3, 2), dtype=np.int32)
    tri_px[:, :, 0] = np.clip(np.round((tri_v[:, :, 0] - xmin) / cell).astype(np.int32), 0, gw - 1)
    tri_px[:, :, 1] = np.clip(np.round((tri_v[:, :, 2] - zmin) / cell).astype(np.int32), 0, gw - 1)
    for tg in (1, 0, 4):
        idxs = np.where(tags_nm == tg)[0]
        if len(idxs):
            cv2.fillPoly(tag_grid, [tri_px[i] for i in idxs], int(tg))

    # 2) 2m ground_h
    g_h = np.full((gw, gw), -1e9, dtype=np.float32)
    vgx = np.clip(np.round((verts_nm[:, 0] - xmin) / cell).astype(np.int32), 0, gw - 1)
    vgz = np.clip(np.round((verts_nm[:, 2] - zmin) / cell).astype(np.int32), 0, gw - 1)
    np.maximum.at(g_h, (vgz, vgx), verts_nm[:, 1])
    tri_c = tri_v.mean(axis=1)
    cgx = np.clip(np.round((tri_c[:, 0] - xmin) / cell).astype(np.int32), 0, gw - 1)
    cgz = np.clip(np.round((tri_c[:, 2] - zmin) / cell).astype(np.int32), 0, gw - 1)
    np.maximum.at(g_h, (cgz, cgx), tri_c[:, 1])
    k3 = np.ones((3, 3), np.uint8)
    for _ in range(4):
        miss = (g_h < -1e8) & (tag_grid != 255)
        if not miss.any():
            break
        dil = cv2.dilate(g_h, k3)
        fill = miss & (dil > -1e8)
        if not fill.any():
            break
        g_h[fill] = dil[fill]

    # 3) 4m 512x512 fine terrain heightmap
    fw = fh = 512
    fcell = 4.0
    fx0 = fz0 = -1024.0
    fg = np.full((fw, fh), -1e9, dtype=np.float32)
    fvx = np.clip(np.round((verts_nm[:, 0] - fx0) / fcell).astype(np.int32), 0, fw - 1)
    fvz = np.clip(np.round((verts_nm[:, 2] - fz0) / fcell).astype(np.int32), 0, fh - 1)
    np.maximum.at(fg, (fvx, fvz), verts_nm[:, 1])
    fcx = np.clip(np.round((tri_c[:, 0] - fx0) / fcell).astype(np.int32), 0, fw - 1)
    fcz = np.clip(np.round((tri_c[:, 2] - fz0) / fcell).astype(np.int32), 0, fh - 1)
    np.maximum.at(fg, (fcx, fcz), tri_c[:, 1])
    for _ in range(4):
        miss = fg < -1e8
        if not miss.any():
            break
        dil = cv2.dilate(fg, k3)
        fill = miss & (dil > -1e8)
        if not fill.any():
            break
        fg[fill] = dil[fill]
    miss = fg < -1e8
    if miss.any():
        coarse = load_terrain_heightmap(root, map_id)
        if coarse:
            cw, ch = int(coarse['w']), int(coarse['h'])
            raw_c = base64.b64decode(coarse['d'])
            c_arr = np.frombuffer(raw_c[:cw * ch], dtype=np.uint8).reshape(cw, ch).astype(np.float32)
            c_arr = float(coarse['min']) + c_arr * float(coarse['step'])
            up_c = cv2.resize(c_arr, (fh, fw), interpolation=cv2.INTER_LINEAR)
            fg[miss] = up_c[miss]
        else:
            valid = fg > -1e8
            fg[miss] = float(fg[valid].min()) if valid.any() else 50.0
    fh_min = float(fg.min())
    fh_max = float(fg.max())
    fh_step = max(0.01, (fh_max - fh_min) / 65535.0)
    fine_q16 = np.clip(np.round((fg - fh_min) / fh_step), 0, 65535).astype(np.uint16)

    def _sample_fg(wx: float, wz: float) -> float:
        fx = (wx - fx0) / fcell
        fz = (wz - fz0) / fcell
        ix0 = max(0, min(fw - 1, int(np.floor(fx))))
        iz0 = max(0, min(fh - 1, int(np.floor(fz))))
        ix1 = min(fw - 1, ix0 + 1)
        iz1 = min(fh - 1, iz0 + 1)
        tx = max(0.0, min(1.0, fx - ix0))
        tz = max(0.0, min(1.0, fz - iz0))
        h00 = float(fg[ix0, iz0])
        h10 = float(fg[ix1, iz0])
        h01 = float(fg[ix0, iz1])
        h11 = float(fg[ix1, iz1])
        return (h00 * (1.0 - tx) + h10 * tx) * (1.0 - tz) + (h01 * (1.0 - tx) + h11 * tx) * tz

    band_m = float(ground_band_m or 0.0)

    # 4) 2m obstacle top heightmap + de-named decimated 3D preview geometry
    obs_h = np.full((gw, gw), -1e9, dtype=np.float32)
    verts_all = np.zeros((0, 3), dtype=np.float32)
    tris_all = np.zeros((0,), dtype=np.uint32)
    v_starts = np.zeros((1,), dtype=np.int32)
    t_starts = np.zeros((1,), dtype=np.int32)
    inst_arr = np.zeros((0, 17), dtype=np.float32)
    tree_arr = np.zeros((0, 5), dtype=np.float32)
    raw_total = 0
    total_tris = 0

    if colliders_path is not None and colliders_path.is_file():
        co = np.load(colliders_path)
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
        mts = co['mesh_triangle_starts']
        mt = co['mesh_triangles'].astype(np.uint32)
        raw_total = int(len(kind))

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
            x0 = max(0, int((amin[i, 0] - xmin) / cell))
            x1 = min(gw - 1, int((amax[i, 0] - xmin) / cell))
            z0 = max(0, int((amin[i, 2] - zmin) / cell))
            z1 = min(gw - 1, int((amax[i, 2] - zmin) / cell))
            g_sub = g_h[z0:z1 + 1, x0:x1 + 1]
            g_valid = g_sub[g_sub > -1e8]
            if g_valid.size > 0:
                g_ref = float(np.median(g_valid))
            else:
                g_ref = _sample_fg(float(wc[i, 0]), float(wc[i, 2]))
            if band_m > 0.0:
                if float(amin[i, 1]) > g_ref + band_m or float(amax[i, 1]) < g_ref + 0.3:
                    continue
                top_y = min(float(amax[i, 1]), g_ref + band_m)
            else:
                if g_valid.size > 0:
                    if float(amin[i, 1]) > g_ref + 22.0 or float(amax[i, 1]) > g_ref + 35.0:
                        continue
                else:
                    if float(amax[i, 1]) > 220.0:
                        continue
                top_y = float(amax[i, 1])
            obs_h[z0:z1 + 1, x0:x1 + 1] = np.maximum(obs_h[z0:z1 + 1, x0:x1 + 1], top_y)

        valid_g = g_h > -1e8
        cap_h = band_m if band_m > 0.0 else 35.0
        obs_h = np.where(valid_g & (obs_h > g_h + cap_h), g_h + cap_h, obs_h)

        # Decimated, de-named 3D preview geometry
        names = json.loads(names_path.read_text(encoding='utf-8')) if (names_path and names_path.is_file()) else []
        old_to_new: dict[int, int] = {}
        is_arch_mesh: dict[int, bool] = {}
        v_chunks = []
        t_chunks = []
        vs_list = [0]
        ts_list = [0]
        m_lmin = {}
        m_lmax = {}
        v_off = 0
        t_off = 0

        for old_m in range(nm_cnt):
            nm_str = names[old_m] if old_m < len(names) else ''
            if nm_str and _EXCL_CLUTTER.search(nm_str):
                continue
            vs0, vs1 = int(mvs[old_m]), int(mvs[old_m + 1])
            ts0, ts1 = int(mts[old_m]), int(mts[old_m + 1])
            if vs1 <= vs0 or ts1 <= ts0:
                continue
            pts = mv[vs0:vs1]
            tris_2d = mt[ts0:ts1]
            arch = bool(nm_str and _IS_ARCH.search(nm_str))
            if band_m > 0.0:
                max_t = 96 if arch else 24
            else:
                max_t = 500 if arch else 120
            pts_d, tris_d = _decimate_mesh_grid(pts, tris_2d, max_t)
            if len(tris_d) == 0:
                continue
            tris_flat = tris_d.reshape(-1)
            old_to_new[old_m] = len(vs_list) - 1
            is_arch_mesh[old_m] = arch
            v_chunks.append(pts_d)
            t_chunks.append(tris_flat)
            v_off += len(pts_d)
            t_off += len(tris_flat)
            vs_list.append(v_off)
            ts_list.append(t_off)
            m_lmin[old_m] = pts_d.min(axis=0)
            m_lmax[old_m] = pts_d.max(axis=0)

        tf = _load_transform(root, map_id)
        sc = float(tf.get('scale', 1.0) or 1.0)
        ox = float(tf.get('ox', 0.0))
        oz = float(tf.get('oz', 0.0))

        inst_rows = []
        for i in np.where(kind == 2)[0]:
            om = int(mi[i])
            nm_id = old_to_new.get(om)
            if nm_id is None:
                continue
            m = mat[i].copy()
            lc = 0.5 * (m_lmin[om] + m_lmax[om])
            lh = 0.5 * (m_lmax[om] - m_lmin[om])
            wc_i = m[:, :3] @ lc + m[:, 3]
            wh_i = np.abs(m[:, :3]) @ lh
            dy = float(2.0 * wh_i[1])
            horiz_i = float(2.0 * max(wh_i[0], wh_i[2]))
            if horiz_i > 220.0 or dy > 180.0:
                continue
            if not is_arch_mesh.get(om, False) and (dy < 1.8 and horiz_i < 2.5):
                continue
            if band_m > 0.0:
                g_base = _sample_fg(float(wc_i[0]), float(wc_i[2]))
                y_min_w = float(wc_i[1] - wh_i[1])
                y_max_w = float(wc_i[1] + wh_i[1])
                if y_min_w > g_base + band_m - 0.3 or y_max_w < g_base + 0.35:
                    continue
                if y_max_w > g_base + band_m:
                    # 将高大建筑/山岩平滑压限到基础地形以上 band_m 层内，保留贴地真实轮廓
                    y_anchor = min(y_min_w, g_base)
                    span_old = max(0.5, y_max_w - y_anchor)
                    span_new = max(0.5, (g_base + band_m) - y_anchor)
                    k_y = span_new / span_old
                    m[1, :3] *= k_y
                    m[1, 3] = y_anchor + (m[1, 3] - y_anchor) * k_y
            mx0 = (float(wc_i[0] - wh_i[0]) - ox) * sc
            mx1 = (float(wc_i[0] + wh_i[0]) - ox) * sc
            my0 = (float(wc_i[2] - wh_i[2]) - oz) * sc
            my1 = (float(wc_i[2] + wh_i[2]) - oz) * sc
            inst_rows.append([
                float(nm_id),
                float(m[0, 0]), float(m[0, 1]), float(m[0, 2]), float(m[0, 3]),
                float(m[1, 0]), float(m[1, 1]), float(m[1, 2]), float(m[1, 3]),
                float(m[2, 0]), float(m[2, 1]), float(m[2, 2]), float(m[2, 3]),
                mx0, my0, mx1, my1,
            ])
            total_tris += (ts_list[nm_id + 1] - ts_list[nm_id]) // 3

        # 附加单位立方体网格，将实体盒状碰撞体 (kind==0，过滤纯悬空空气墙) 一并纳入 3D 预览
        if (kind == 0).any():
            box_verts = np.array([
                [-0.5, -0.5, -0.5], [0.5, -0.5, -0.5], [0.5, 0.5, -0.5], [-0.5, 0.5, -0.5],
                [-0.5, -0.5,  0.5], [0.5, -0.5,  0.5], [0.5, 0.5,  0.5], [-0.5, 0.5,  0.5],
            ], dtype=np.float32)
            box_tris = np.array([
                0, 2, 1, 0, 3, 2,
                4, 5, 6, 4, 6, 7,
                0, 1, 5, 0, 5, 4,
                2, 3, 7, 2, 7, 6,
                0, 4, 7, 0, 7, 3,
                1, 2, 6, 1, 6, 5,
            ], dtype=np.uint32)
            box_mesh_id = len(vs_list) - 1
            v_chunks.append(box_verts)
            t_chunks.append(box_tris)
            vs_list.append(v_off + len(box_verts))
            ts_list.append(t_off + len(box_tris))
            tf_s = np.abs(size)
            for i in np.where(kind == 0)[0]:
                sx_b, sy_b, sz_b = float(tf_s[i, 0]), float(tf_s[i, 1]), float(tf_s[i, 2])
                if sy_b < 0.8 or max(sx_b, sz_b) > 180.0 or sy_b > 120.0:
                    continue
                m = mat[i]
                cx_b, cy_b, cz_b = float(center[i, 0]), float(center[i, 1]), float(center[i, 2])
                # M_box = m * T(center) * S(|size|)
                r_mat = m[:, :3]
                t_vec = r_mat @ np.array([cx_b, cy_b, cz_b], dtype=np.float32) + m[:, 3]
                bm = np.zeros((3, 4), dtype=np.float32)
                bm[:, 0] = r_mat[:, 0] * sx_b
                bm[:, 1] = r_mat[:, 1] * sy_b
                bm[:, 2] = r_mat[:, 2] * sz_b
                bm[:, 3] = t_vec
                wh_b = np.abs(bm[:, :3]) @ np.array([0.5, 0.5, 0.5], dtype=np.float32)
                wc_b = bm[:, 3]
                if band_m > 0.0:
                    g_base = _sample_fg(float(wc_b[0]), float(wc_b[2]))
                    yb0 = float(wc_b[1] - wh_b[1])
                    yb1 = float(wc_b[1] + wh_b[1])
                    if yb0 > g_base + band_m - 0.3 or yb1 < g_base + 0.35:
                        continue
                    if yb1 > g_base + band_m:
                        y_anchor = min(yb0, g_base)
                        k_y = max(0.5, (g_base + band_m) - y_anchor) / max(0.5, yb1 - y_anchor)
                        bm[1, :3] *= k_y
                        bm[1, 3] = y_anchor + (bm[1, 3] - y_anchor) * k_y
                elif float(wc_b[1] + wh_b[1]) > 260.0 and float(wc_b[1] - wh_b[1]) > 180.0:
                    continue
                mx0 = (float(wc_b[0] - wh_b[0]) - ox) * sc
                mx1 = (float(wc_b[0] + wh_b[0]) - ox) * sc
                my0 = (float(wc_b[2] - wh_b[2]) - oz) * sc
                my1 = (float(wc_b[2] + wh_b[2]) - oz) * sc
                inst_rows.append([
                    float(box_mesh_id),
                    float(bm[0, 0]), float(bm[0, 1]), float(bm[0, 2]), float(bm[0, 3]),
                    float(bm[1, 0]), float(bm[1, 1]), float(bm[1, 2]), float(bm[1, 3]),
                    float(bm[2, 0]), float(bm[2, 1]), float(bm[2, 2]), float(bm[2, 3]),
                    mx0, my0, mx1, my1,
                ])
                total_tris += 12

        if v_chunks:
            verts_all = np.concatenate(v_chunks, axis=0).astype(np.float32)
            tris_all = np.concatenate(t_chunks, axis=0).astype(np.uint32)
        v_starts = np.asarray(vs_list, dtype=np.int32)
        t_starts = np.asarray(ts_list, dtype=np.int32)
        inst_arr = np.asarray(inst_rows, dtype=np.float32) if inst_rows else np.zeros((0, 17), dtype=np.float32)

        tree_rows = []
        for i in np.where(kind == 3)[0]:
            r_m = float(radius[i])
            h_m = max(float(height[i]), 2.0 * r_m)
            if h_m < 3.5 or h_m > 85.0 or r_m > 12.0:
                continue
            m = mat[i]
            wc_t = m[:, :3] @ center[i] + m[:, 3]
            sy = float(np.linalg.norm(m[:, 1]))
            sx = float(np.linalg.norm(m[:, 0]))
            real_h = h_m * sy
            if real_h < 3.5 or real_h > 75.0:
                continue
            hh = 0.5 * real_h
            rr = max(1.0, min(8.0, r_m * sx * 1.4))
            y0_t = float(wc_t[1] - hh)
            y1_t = float(wc_t[1] + hh)
            if band_m > 0.0:
                g_base = _sample_fg(float(wc_t[0]), float(wc_t[2]))
                if y0_t > g_base + band_m - 0.3 or y1_t < g_base + 0.35:
                    continue
                y0_t = max(y0_t, g_base - 0.5)
                y1_t = min(y1_t, g_base + band_m)
                if y1_t - y0_t < 0.8:
                    continue
            tree_rows.append([
                (float(wc_t[0]) - ox) * sc,
                y0_t,
                (float(wc_t[2]) - oz) * sc,
                rr * sc,
                y1_t,
            ])
        tree_arr = np.asarray(tree_rows, dtype=np.float32) if tree_rows else np.zeros((0, 5), dtype=np.float32)

    g_min, g_step, g_q16 = _quantize_u16_with_invalid(g_h)
    o_min, o_step, o_q16 = _quantize_u16_with_invalid(obs_h)

    # Pack payload: quantization meta + counts + raw array bytes -> zlib level 9
    meta_fmt = '<HHHHffHffHHffffffIIIIII'
    meta = struct.pack(
        meta_fmt,
        gw, int(round(cell * 1000)), fw, int(round(fcell * 1000)),
        xmin, zmin,
        0,  # reserved
        fx0, fz0,
        len(v_starts), len(t_starts),
        g_min, g_step, o_min, o_step, fh_min, fh_step,
        len(verts_all), len(tris_all), len(inst_arr), len(tree_arr),
        raw_total, total_tris,
    )
    payload = b''.join([
        meta,
        tag_grid.astype(np.uint8).tobytes(),
        g_q16.tobytes(),
        o_q16.tobytes(),
        fine_q16.tobytes(),
        v_starts.tobytes(),
        t_starts.tobytes(),
        verts_all.tobytes(),
        tris_all.tobytes(),
        inst_arr.tobytes(),
        tree_arr.tobytes(),
    ])
    comp = zlib.compress(payload, level=9)
    header = struct.pack('<4sHHII', APNV_MAGIC, APNV_VERSION, sid, len(payload), len(comp))
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_bytes(header + comp)
    return {
        'map_id': map_id,
        'sid': sid,
        'out': str(out_path),
        'raw_bytes': len(payload),
        'comp_bytes': len(header) + len(comp),
        'structs': int(len(inst_arr)),
        'trees': int(len(tree_arr)),
        'tris': int(total_tris),
    }


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument('--src-dir', required=True, help='Raw NavData root containing nav_mesh/ and colliders/')
    ap.add_argument('--out-dir', default=str(ROOT / 'assets' / 'map' / 'nav_exp'))
    ap.add_argument('--names-dir', default=str(ROOT / 'assets' / 'map' / 'nav_exp'))
    ap.add_argument('--ground-band-m', type=float, default=0.0, help='If >0, keep only 0..ground-band-m colliders above base terrain')
    args = ap.parse_args()

    src_dir = Path(args.src_dir)
    out_dir = Path(args.out_dir)
    names_dir = Path(args.names_dir)

    for map_id, sid in _MAP_SCENE_IDS.items():
        nm = src_dir / 'nav_mesh' / f'{sid}.npz'
        if not nm.is_file():
            nm = src_dir / f'nav_mesh_{sid}.npz'
        co = src_dir / 'colliders' / f'{sid}.npz'
        if not co.is_file():
            co = src_dir / f'colliders_{sid}.npz'
        np_names = names_dir / f'colliders_{sid}_names.json'
        if not np_names.is_file():
            np_names = src_dir / f'colliders_{sid}_names.json'
        if not nm.is_file():
            print(f'SKIP {map_id} ({sid}): missing nav_mesh')
            continue
        info = bake_scene(
            ROOT, map_id, sid, nm,
            co if co.is_file() else None,
            np_names if np_names.is_file() else None,
            out_dir / f'nav_{sid}.apnav',
            ground_band_m=float(args.ground_band_m or 0.0),
        )
        print(json.dumps(info, ensure_ascii=False))


if __name__ == '__main__':
    main()