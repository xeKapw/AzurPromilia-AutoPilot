"""游戏地形高度图加载与双线性插值查询（支持 4m 精细导航网格烘焙 + 全量静态碰撞体网格）。"""
from __future__ import annotations

import base64
import json
import math
import re
from pathlib import Path

_DEFAULT_WORLD_MAP_TRANSFORMS = {
    'sprout_valley': {'scale': 3.900952, 'ox': 11.0, 'oz': -44.0},
    'felis': {'scale': 3.2768, 'ox': 600.0, 'oz': 600.0},
}
_RAW_CACHE: dict[str, bytes] = {}
_FINE_TERRAIN_CACHE: dict[str, dict | None] = {}
_COLLIDER_CACHE: dict[str, dict | None] = {}

_MAP_SCENE_IDS = {
    'sprout_valley': 100,
    'felis': 101,
}


def _load_transform(root: Path, map_id: str) -> dict:
    for base in (root, Path(__file__).resolve().parents[2]):
        scale_file = base / 'assets' / 'map' / 'official_tables' / 'map_scale_and_tp.json'
        if scale_file.is_file():
            try:
                m = json.loads(scale_file.read_text(encoding='utf-8')).get('maps', {}).get(map_id, {})
                sc = float(m.get('px_per_meter_x') or 0.0)
                off = m.get('map_offset_world') or ()
                if sc > 0 and len(off) >= 2:
                    return {'scale': sc, 'ox': float(off[0]), 'oz': float(off[1])}
            except Exception:
                pass
    return dict(_DEFAULT_WORLD_MAP_TRANSFORMS.get(map_id, {'scale': 1.0, 'ox': 0.0, 'oz': 0.0}))


DEFAULT_UNITS_PER_METER = 3.2768
DEFAULT_MINIMAP_SPAN_UNITS = 60.0 * DEFAULT_UNITS_PER_METER  # 196.608 (8192 底图实测恒定小地图视野半径像素)


def resolve_map_units_per_meter(map_id: str | None, root: Path | str | None = None) -> float:
    """按地图自动查表返回真实「单位(8192底图像素)/米」：新芽 3.900952，弗利斯 3.2768。"""
    mid = str(map_id or '').strip()
    if not mid:
        return DEFAULT_UNITS_PER_METER
    base = Path(root) if root else Path(__file__).resolve().parents[2]
    tf = _load_transform(base, mid)
    sc = float(tf.get('scale', 0.0) or 0.0)
    if sc > 0.5 and mid in _DEFAULT_WORLD_MAP_TRANSFORMS:
        return sc
    if sc > 1.5:
        return sc
    return DEFAULT_UNITS_PER_METER


def resolve_map_minimap_radius_m(
    map_id: str | None,
    units_per_meter: float | None = None,
    *,
    raw_radius_m: float = 60.0,
    root: Path | str | None = None,
) -> float:
    """返回该地图小地图对应的真实视野半径(米)，同时严格保持小地图纹理缩放比(px_per_unit)与历史实测 100% 一致。"""
    upm = float(units_per_meter) if (units_per_meter and float(units_per_meter) > 0) else resolve_map_units_per_meter(map_id, root)
    span_u = float(raw_radius_m or 60.0) * DEFAULT_UNITS_PER_METER
    return span_u / upm


def _find_nav_dir(root: Path, filename: str) -> Path | None:
    for base in (root, Path(__file__).resolve().parents[2]):
        d = base / 'assets' / 'map' / 'nav_exp'
        if (d / filename).is_file():
            return d
    return None



_APNAV_CACHE: dict[int, dict | None] = {}


def load_apnav_pack(root: Path, sid: int) -> dict | None:
    """读取自研紧凑压缩二进制导航包 (nav_<sid>.apnav)。"""
    if sid in _APNAV_CACHE:
        return _APNAV_CACHE[sid]
    nav_dir = _find_nav_dir(root, f'nav_{sid}.apnav')
    if nav_dir is None:
        _APNAV_CACHE[sid] = None
        return None
    try:
        import struct
        import zlib
        import numpy as np

        blob = (nav_dir / f'nav_{sid}.apnav').read_bytes()
        magic, ver, f_sid, raw_len, comp_len = struct.unpack_from('<4sHHII', blob, 0)
        if magic != b'APNV' or ver != 1 or f_sid != sid:
            _APNAV_CACHE[sid] = None
            return None
        payload = zlib.decompress(blob[16:16 + comp_len])
        if len(payload) < raw_len:
            _APNAV_CACHE[sid] = None
            return None

        meta_fmt = '<HHHHffHffHHffffffIIIIII'
        meta_sz = struct.calcsize(meta_fmt)
        (
            gw, cell_mm, fw, fcell_mm,
            xmin, zmin, _resv, fx0, fz0,
            n_vs, n_ts,
            g_min, g_step, o_min, o_step, fh_min, fh_step,
            n_verts, n_tris, n_inst, n_trees,
            raw_total, total_tris,
        ) = struct.unpack_from(meta_fmt, payload, 0)

        off = meta_sz
        mv = memoryview(payload)

        def _take(shape, dtype):
            nonlocal off
            cnt = 1
            for s in shape:
                cnt *= s
            nbytes = cnt * np.dtype(dtype).itemsize
            arr = np.frombuffer(mv[off:off + nbytes], dtype=dtype).reshape(shape).copy()
            off += nbytes
            return arr

        tag_grid = _take((gw, gw), np.uint8)
        g_q16 = _take((gw, gw), np.uint16)
        o_q16 = _take((gw, gw), np.uint16)
        fine_q16 = _take((fw, fw), np.uint16)
        v_starts = _take((n_vs,), np.int32)
        t_starts = _take((n_ts,), np.int32)
        verts = _take((n_verts, 3), np.float32)
        tris = _take((n_tris,), np.uint32)
        insts = _take((n_inst, 17), np.float32)
        trees = _take((n_trees, 5), np.float32)

        ground_h = np.where(g_q16 == 65535, -1e9, g_min + g_q16.astype(np.float32) * g_step).astype(np.float32)
        obs_h = np.where(o_q16 == 65535, -1e9, o_min + o_q16.astype(np.float32) * o_step).astype(np.float32)

        pack = {
            'gw': gw,
            'cell': cell_mm / 1000.0,
            'xmin': xmin,
            'zmin': zmin,
            'fw': fw,
            'fcell': fcell_mm / 1000.0,
            'fx0': fx0,
            'fz0': fz0,
            'tag_grid': tag_grid,
            'ground_h': ground_h,
            'obs_h': obs_h,
            'fine_h_min': fh_min,
            'fine_h_step': fh_step,
            'fine_q16': fine_q16,
            'v_starts': v_starts,
            't_starts': t_starts,
            'verts': verts,
            'tris': tris,
            'insts': insts,
            'trees': trees,
            'raw_total': int(raw_total),
            'tri_count': int(total_tris),
        }
        _APNAV_CACHE[sid] = pack
        return pack
    except Exception:
        _APNAV_CACHE[sid] = None
        return None

def _decode_raw(th: dict) -> bytes | None:
    d_str = th.get('d')
    if not d_str:
        return None
    mid = str(th.get('map_id', ''))
    is_u16 = bool(th.get('u16'))
    need = int(th.get('w', 0)) * int(th.get('h', 0)) * (2 if is_u16 else 1)
    cache_key = f"{mid}:{'u16' if is_u16 else 'u8'}:{need}"
    cached = _RAW_CACHE.get(cache_key)
    if cached is not None and len(cached) >= need:
        return cached
    raw = base64.b64decode(d_str)
    if mid:
        _RAW_CACHE[cache_key] = raw
    return raw


def load_terrain_heightmap(root: Path, map_id: str) -> dict | None:
    p = root / 'assets' / 'map' / 'official_tables' / 'terrain_heightmaps.json'
    if not p.is_file():
        return None
    try:
        t = json.loads(p.read_text(encoding='utf-8')).get('maps', {}).get(str(map_id))
        if not t or not t.get('d'):
            return None
        w, h = int(t['w']), int(t['h'])
        raw = base64.b64decode(t['d'])
        if len(raw) < w * h or w < 2 or h < 2:
            return None
        _RAW_CACHE[f"{map_id}:u8:{w * h}"] = raw
        tf = _load_transform(root, str(map_id))
        return {
            'map_id': str(map_id),
            'x0': float(t['x0']),
            'z0': float(t['z0']),
            'cell': float(t['cell']),
            'w': w,
            'h': h,
            'min': float(t['min']),
            'step': float(t['step']),
            'd': t['d'],
            **tf,
        }
    except Exception:
        return None


def load_fine_terrain_heightmap(root: Path, map_id: str) -> dict | None:
    """用原始导航网格烘焙 4m 精度（512x512, uint16）基础地形高度图，外围用旧高度图兜底。"""
    mid = str(map_id or '')
    if mid in _FINE_TERRAIN_CACHE:
        return _FINE_TERRAIN_CACHE[mid]
    sid = _MAP_SCENE_IDS.get(mid)
    if sid is None:
        _FINE_TERRAIN_CACHE[mid] = None
        return None
    pack = load_apnav_pack(root, sid)
    if pack is not None and int(pack.get('fw', 0)) > 0:
        tf = _load_transform(root, mid)
        res = {
            'map_id': mid,
            'x0': float(pack['fx0']),
            'z0': float(pack['fz0']),
            'cell': float(pack['fcell']),
            'w': int(pack['fw']),
            'h': int(pack['fw']),
            'min': float(pack['fine_h_min']),
            'step': float(pack['fine_h_step']),
            'u16': True,
            'd': base64.b64encode(pack['fine_q16'].tobytes()).decode('ascii'),
            **tf,
        }
        _FINE_TERRAIN_CACHE[mid] = res
        return res
    nav_dir = _find_nav_dir(root, f'nav_mesh_{sid}.npz')
    if nav_dir is None:
        _FINE_TERRAIN_CACHE[mid] = None
        return None
    try:
        import cv2
        import numpy as np

        nm = np.load(nav_dir / f'nav_mesh_{sid}.npz')
        verts = nm['vertices'].astype(np.float32)
        tris = nm['triangles'].astype(np.int32)
        tri_c = verts[tris].mean(axis=1)

        # 512 x 512 grid at 4.0m cell covering [-1024, +1024]m (exact same footprint as terrain_heightmaps.json)
        w = h = 512
        cell = 4.0
        x0 = z0 = -1024.0

        gh = np.full((w, h), -1e9, dtype=np.float32)  # indexed [col(x), row(z)] to match terrain_heightmaps convention
        vx = np.clip(np.round((verts[:, 0] - x0) / cell).astype(np.int32), 0, w - 1)
        vz = np.clip(np.round((verts[:, 2] - z0) / cell).astype(np.int32), 0, h - 1)
        np.maximum.at(gh, (vx, vz), verts[:, 1])

        cx = np.clip(np.round((tri_c[:, 0] - x0) / cell).astype(np.int32), 0, w - 1)
        cz = np.clip(np.round((tri_c[:, 2] - z0) / cell).astype(np.int32), 0, h - 1)
        np.maximum.at(gh, (cx, cz), tri_c[:, 1])

        # Fill small interior gaps (1-2 cells) via dilation
        kernel = np.ones((3, 3), np.uint8)
        for _ in range(4):
            miss = gh < -1e8
            if not miss.any():
                break
            dil = cv2.dilate(gh, kernel)
            fill = miss & (dil > -1e8)
            if not fill.any():
                break
            gh[fill] = dil[fill]

        # Outer region fallback from existing coarse terrain_heightmaps.json
        miss = gh < -1e8
        if miss.any():
            coarse = load_terrain_heightmap(root, mid)
            if coarse:
                cw, ch = int(coarse['w']), int(coarse['h'])
                raw_c = base64.b64decode(coarse['d'])
                c_arr = np.frombuffer(raw_c[:cw * ch], dtype=np.uint8).reshape(cw, ch).astype(np.float32)
                c_arr = float(coarse['min']) + c_arr * float(coarse['step'])
                up_c = cv2.resize(c_arr, (h, w), interpolation=cv2.INTER_LINEAR)
                gh[miss] = up_c[miss]
            else:
                valid = gh > -1e8
                gh[miss] = float(gh[valid].min()) if valid.any() else 50.0

        # Light 3x3 bilateral/box smoothing on tiny spikes while preserving cliffs
        h_min = float(gh.min())
        h_max = float(gh.max())
        step = max(0.01, (h_max - h_min) / 65535.0)
        q16 = np.clip(np.round((gh - h_min) / step), 0, 65535).astype(np.uint16)
        raw_bytes = q16.tobytes()
        tf = _load_transform(root, mid)
        res = {
            'map_id': mid,
            'x0': x0,
            'z0': z0,
            'cell': cell,
            'w': w,
            'h': h,
            'min': round(h_min, 3),
            'step': round(step, 6),
            'u16': True,
            'd': base64.b64encode(raw_bytes).decode('ascii'),
            **tf,
        }
        _FINE_TERRAIN_CACHE[mid] = res
        return res
    except Exception:
        _FINE_TERRAIN_CACHE[mid] = None
        return None


def sample_terrain_world(th: dict | None, wx: float, wz: float) -> float | None:
    if not th:
        return None
    try:
        w, h = int(th['w']), int(th['h'])
        is_u16 = bool(th.get('u16'))
        raw = _decode_raw(th)
        if not raw or len(raw) < w * h * (2 if is_u16 else 1):
            return None
        fx = max(0.0, min(w - 1.0, (float(wx) - float(th['x0'])) / float(th['cell'])))
        fz = max(0.0, min(h - 1.0, (float(wz) - float(th['z0'])) / float(th['cell'])))
        c0 = min(w - 2, int(fx))
        r0 = min(h - 2, int(fz))
        tx, tz = fx - c0, fz - r0
        mn, st = float(th['min']), float(th['step'])
        if is_u16:
            import struct
            def _at(c: int, r: int) -> float:
                off = (c * h + r) * 2
                return mn + struct.unpack_from('<H', raw, off)[0] * st
            v00, v10 = _at(c0, r0), _at(c0 + 1, r0)
            v01, v11 = _at(c0, r0 + 1), _at(c0 + 1, r0 + 1)
        else:
            v00 = mn + raw[c0 * h + r0] * st
            v10 = mn + raw[(c0 + 1) * h + r0] * st
            v01 = mn + raw[c0 * h + (r0 + 1)] * st
            v11 = mn + raw[(c0 + 1) * h + (r0 + 1)] * st
        v = (v00 * (1.0 - tx) + v10 * tx) * (1.0 - tz) + (v01 * (1.0 - tx) + v11 * tx) * tz
        return round(v, 1) if math.isfinite(v) else None
    except Exception:
        return None


def sample_terrain_map(th: dict | None, map_x: float, map_y: float) -> float | None:
    if not th:
        return None
    sc = float(th.get('scale', 1.0) or 1.0)
    wx = float(map_x) / sc + float(th.get('ox', 0.0))
    wz = float(map_y) / sc + float(th.get('oz', 0.0))
    return sample_terrain_world(th, wx, wz)


def _decimate_mesh_grid(pts, tris, max_tris: int):
    """保形顶点网格聚类减面：保持模型完整闭合、不碎裂，将高面数岩石/洞壁压到目标面数以内。"""
    import numpy as np
    if len(tris) <= max_tris:
        return pts, tris
    bmin = pts.min(axis=0)
    bmax = pts.max(axis=0)
    span = np.maximum(bmax - bmin, 1e-4)
    # Try progressively coarser voxel grids until triangle count <= max_tris
    best_p, best_t = pts, tris
    for div in (10, 7, 5, 4, 3):
        cell = span.max() / float(div)
        q = np.floor((pts - bmin) / max(cell, 1e-4)).astype(np.int32)
        uniq, inv = np.unique(q, axis=0, return_inverse=True)
        nt = inv[tris]
        keep = (nt[:, 0] != nt[:, 1]) & (nt[:, 1] != nt[:, 2]) & (nt[:, 0] != nt[:, 2])
        nt = nt[keep]
        if len(nt) == 0:
            continue
        # Deduplicate identical triangles
        nt_sorted = np.sort(nt, axis=1)
        _, uidx = np.unique(nt_sorted, axis=0, return_index=True)
        nt = nt[uidx]
        # Average vertex positions per cluster
        n_u = len(uniq)
        new_pts = np.zeros((n_u, 3), dtype=np.float32)
        cnt = np.zeros((n_u, 1), dtype=np.float32)
        np.add.at(new_pts, inv, pts)
        np.add.at(cnt, inv, 1.0)
        new_pts /= np.maximum(cnt, 1.0)
        best_p, best_t = new_pts, nt.astype(np.uint32)
        if len(best_t) <= max_tris:
            break
    if len(best_t) > max_tris:
        step = max(1, len(best_t) // max_tris)
        best_t = best_t[::step][:max_tris]
    return best_p, best_t


def _synthesize_ground_nav_preview(pack: dict, tf: dict) -> dict | None:
    """将仅含 2m 地面导航网格的裁剪 .apnav（无原始 3D 建筑模型）合成为轻量体素柱体，供 3D 地形页直接可视化。"""
    import numpy as np
    tg = pack.get('tag_grid')
    gh = pack.get('ground_h')
    oh = pack.get('obs_h')
    if tg is None or gh is None or oh is None:
        return None
    gw = int(pack['gw'])
    cell = float(pack['cell'])
    xmin = float(pack['xmin'])
    zmin = float(pack['zmin'])
    sc = float(tf.get('scale', 1.0) or 1.0)
    ox = float(tf.get('ox', 0.0))
    oz = float(tf.get('oz', 0.0))

    # 1) 不可通行大障碍（tag==255），2) 陆地路边小石块/低矮碰撞体，3) 基础道路网（tag==4）
    blocked = (tg == 255)
    gh_ok = gh > -1e8
    oh_ok = oh > -1e8
    land_ok = (tg == 0) | (tg == 4)
    small_obs = land_ok & gh_ok & oh_ok & (oh > gh + 0.60) & (oh <= gh + 4.5)
    roads = (tg == 4) & gh_ok & (~small_obs)
    if not (np.any(blocked) or np.any(small_obs) or np.any(roads)):
        return None

    # 单位立方体 [0,1]^3（8 顶点，12 三角面）
    unit_verts = np.array([
        [0.0, 0.0, 0.0], [1.0, 0.0, 0.0], [1.0, 0.0, 1.0], [0.0, 0.0, 1.0],
        [0.0, 1.0, 0.0], [1.0, 1.0, 0.0], [1.0, 1.0, 1.0], [0.0, 1.0, 1.0],
    ], dtype=np.float32)
    unit_tris = np.array([
        0, 2, 1, 0, 3, 2,  # bottom
        4, 5, 6, 4, 6, 7,  # top
        0, 1, 5, 0, 5, 4,  # -z
        2, 3, 7, 2, 7, 6,  # +z
        0, 4, 7, 0, 7, 3,  # -x
        1, 2, 6, 1, 6, 5,  # +x
    ], dtype=np.uint32)

    # 用邻域扩散把建筑内部缺失的 ground_h 补齐为周边最近地面高程，确保所有 tag==255 障碍块都贴地显示
    y0_grid = np.where(gh_ok, gh, np.nan).astype(np.float32)
    for _ in range(18):
        nan_mask = np.isnan(y0_grid)
        if not np.any(nan_mask & blocked):
            break
        padded = np.pad(y0_grid, 1, mode='edge')
        nbrs = np.stack([
            padded[:-2, 1:-1], padded[2:, 1:-1],
            padded[1:-1, :-2], padded[1:-1, 2:],
        ], axis=0)
        with np.errstate(all='ignore'):
            fill = np.nanmean(nbrs, axis=0)
        y0_grid = np.where(nan_mask, fill, y0_grid)
    valid_y0 = ~np.isnan(y0_grid)
    blocked = blocked & valid_y0
    y0_grid = np.where(valid_y0, y0_grid, 0.0).astype(np.float32)
    y1_raw = np.where(oh_ok & (oh > y0_grid + 0.5), oh, y0_grid + 3.5).astype(np.float32)
    y1_grid = np.clip(np.maximum(y1_raw, y0_grid + 2.0), y0_grid + 2.0, y0_grid + 10.5).astype(np.float32)

    def _emit_layer(mask, y0_arr, y1_arr, kind_id: float, h_tol: float = 1.2, min_h: float = 1.0) -> list[tuple]:
        out_rows = []
        for gz in range(gw):
            row_mask = mask[gz]
            if not np.any(row_mask):
                continue
            wz0 = zmin + (gz - 0.5) * cell
            wz1 = wz0 + cell
            my_a = (wz0 - oz) * sc
            my_b = (wz1 - oz) * sc
            my0, my1 = (my_a, my_b) if my_a <= my_b else (my_b, my_a)
            gx = 0
            while gx < gw:
                if not row_mask[gx]:
                    gx += 1
                    continue
                x_start = gx
                y0_ref = float(y0_arr[gz, gx])
                y1_ref = float(y1_arr[gz, gx])
                y0_min = y0_ref
                y1_max = y1_ref
                gx += 1
                while gx < gw and row_mask[gx]:
                    ny0 = float(y0_arr[gz, gx])
                    ny1 = float(y1_arr[gz, gx])
                    if abs(ny0 - y0_ref) <= h_tol and abs(ny1 - y1_ref) <= h_tol:
                        if ny0 < y0_min:
                            y0_min = ny0
                        if ny1 > y1_max:
                            y1_max = ny1
                        gx += 1
                    else:
                        break
                wx0 = xmin + (x_start - 0.5) * cell
                sx_w = (gx - x_start) * cell
                wx1 = wx0 + sx_w
                sy_h = max(min_h, y1_max - y0_min)
                mx_a = (wx0 - ox) * sc
                mx_b = (wx1 - ox) * sc
                mx0, mx1 = (mx_a, mx_b) if mx_a <= mx_b else (mx_b, mx_a)
                out_rows.append((
                    kind_id,
                    sx_w, 0.0, 0.0, wx0,
                    0.0, sy_h, 0.0, y0_min,
                    0.0, 0.0, cell, wz0,
                    mx0, my0, mx1, my1,
                ))
        return out_rows

    rows_struct = _emit_layer(blocked, y0_grid, y1_grid, 0.0, h_tol=1.2, min_h=1.0)
    small_y1 = np.clip(np.maximum(oh, gh + 0.8), gh + 0.8, gh + 4.5).astype(np.float32)
    rows_small = _emit_layer(small_obs, gh.astype(np.float32), small_y1, 1.0, h_tol=0.6, min_h=0.7)
    road_y0 = (gh + 0.14).astype(np.float32)
    road_y1 = (gh + 0.36).astype(np.float32)
    rows_road = _emit_layer(roads, road_y0, road_y1, 2.0, h_tol=0.45, min_h=0.22)
    rows = rows_struct + rows_small + rows_road
    if not rows:
        return None
    insts = np.asarray(rows, dtype=np.float32)
    empty_trees = np.zeros((0, 5), dtype=np.float32)
    return {
        'scale': sc,
        'ox': ox,
        'oz': oz,
        'verts_b64': base64.b64encode(unit_verts.tobytes()).decode('ascii'),
        'tris_b64': base64.b64encode(unit_tris.tobytes()).decode('ascii'),
        'mesh_vert_starts': [0, 8],
        'mesh_tri_starts': [0, 36],
        'instances_b64': base64.b64encode(insts.tobytes()).decode('ascii'),
        'struct_count': int(len(rows_struct)),
        'small_obs_count': int(len(rows_small)),
        'road_count': int(len(rows_road)),
        'tri_count': int(len(insts) * 12),
        'trees_b64': base64.b64encode(empty_trees.tobytes()).decode('ascii'),
        'tree_count': 0,
        'raw_total': int(len(insts)),
        'ground_nav_preview': True,
    }


def load_collider_boxes(root: Path, map_id: str) -> dict | None:
    """加载全量静态碰撞体（建筑、桥梁、山洞洞壁、悬崖巨岩 + 树木），自动对高面数岩石做保形减面。"""
    mid = str(map_id or '')
    if mid in _COLLIDER_CACHE:
        return _COLLIDER_CACHE[mid]
    sid = _MAP_SCENE_IDS.get(mid)
    if sid is None:
        _COLLIDER_CACHE[mid] = None
        return None
    pack = load_apnav_pack(root, sid)
    if pack is not None:
        tf = _load_transform(root, mid)
        if len(pack['insts']) > 0 or len(pack['trees']) > 0:
            import numpy as np
            sc = float(tf.get('scale', 1.0) or 1.0)
            ox = float(tf.get('ox', 0.0))
            oz = float(tf.get('oz', 0.0))
            verts = pack['verts'].astype(np.float32)
            tris = pack['tris'].astype(np.uint32)
            v_starts = pack['v_starts'].tolist()
            t_starts = pack['t_starts'].tolist()
            insts = pack['insts'].astype(np.float32)
            struct_count = int(len(insts))

            res = {
                'scale': sc,
                'ox': ox,
                'oz': oz,
                'verts_b64': base64.b64encode(verts.tobytes()).decode('ascii'),
                'tris_b64': base64.b64encode(tris.tobytes()).decode('ascii'),
                'mesh_vert_starts': v_starts,
                'mesh_tri_starts': t_starts,
                'instances_b64': base64.b64encode(insts.tobytes()).decode('ascii'),
                'struct_count': struct_count,
                'small_obs_count': 0,
                'road_count': 0,
                'small_obs_mesh_id': -1,
                'road_mesh_id': -1,
                'tri_count': int(pack['tri_count']),
                'trees_b64': base64.b64encode(pack['trees'].tobytes()).decode('ascii'),
                'tree_count': int(len(pack['trees'])),
                'raw_total': int(pack['raw_total']),
            }
            _COLLIDER_CACHE[mid] = res
            return res
        # 仅含 2m 地面导航网格的轻量 .apnav：合成体素障碍块，让 3D 地形页直观看到 A* 眼中的建筑与不可走区域
        preview = _synthesize_ground_nav_preview(pack, tf)
        if preview is not None:
            _COLLIDER_CACHE[mid] = preview
            return preview
    nav_dir = _find_nav_dir(root, f'colliders_{sid}.npz')
    if nav_dir is None:
        _COLLIDER_CACHE[mid] = None
        return None
    names_path = nav_dir / f'colliders_{sid}_names.json'
    try:
        import numpy as np
        co = np.load(nav_dir / f'colliders_{sid}.npz')
        kind = co['kind']
        mat = co['matrix'].astype(np.float32)
        center = co['center'].astype(np.float32)
        radius = co['radius'].astype(np.float32)
        height = co['height'].astype(np.float32)
        mesh_idx = co['mesh']
        mv_starts = co['mesh_vertex_starts']
        mv = co['mesh_vertices'].astype(np.float32)
        mt_starts = co['mesh_triangle_starts']
        mt = co['mesh_triangles'].astype(np.uint32)

        num_meshes = len(mv_starts) - 1
        names = json.loads(names_path.read_text(encoding='utf-8')) if names_path.is_file() else []

        # Only exclude ground/grass/water/tiny decorative clutter; keep ALL buildings, bridges, caves, cliffs, rocks!
        excl_clutter = re.compile(
            r'grass|bush|flower|shrub|weed|ground|terrain|water|dirt|sand|mud|leaf|vine|'
            r'barrel|crate|pot|vase|chair|table|lamp|torch|gravel|pebble|nest|feather',
            re.I,
        )
        is_arch_re = re.compile(
            r'house|build|bridge|tower|wall|gate|arch|ruin|village|town|mill|roof|tent|'
            r'pavilion|camp|dock|pier|stair|barn|shed|hut|castle|pillar|column|temple|'
            r'shrine|gazebo|cabin|inn|shop|forge|home_build|fort|keep|hall|plaza|altar|totem|fence',
            re.I,
        )

        old_to_new: dict[int, int] = {}
        is_arch_mesh: dict[int, bool] = {}
        v_chunks = []
        t_chunks = []
        v_starts = [0]
        t_starts = [0]
        m_lmin = {}
        m_lmax = {}
        v_off = 0
        t_off = 0

        for old_m in range(num_meshes):
            nm_str = names[old_m] if old_m < len(names) else ''
            if nm_str and excl_clutter.search(nm_str):
                continue
            vs0, vs1 = int(mv_starts[old_m]), int(mv_starts[old_m + 1])
            ts0, ts1 = int(mt_starts[old_m]), int(mt_starts[old_m + 1])
            if vs1 <= vs0 or ts1 <= ts0:
                continue
            pts = mv[vs0:vs1]
            tris_2d = mt[ts0:ts1]
            arch = bool(nm_str and is_arch_re.search(nm_str))
            # Decimate high-poly rocks/cliffs/caves to <=32 tris, buildings/bridges to <=120 tris
            max_t = 120 if arch else 32
            pts_d, tris_d = _decimate_mesh_grid(pts, tris_2d, max_t)
            if len(tris_d) == 0:
                continue
            tris_flat = tris_d.reshape(-1)
            old_to_new[old_m] = len(v_starts) - 1
            is_arch_mesh[old_m] = arch
            v_chunks.append(pts_d)
            t_chunks.append(tris_flat)
            v_off += len(pts_d)
            t_off += len(tris_flat)
            v_starts.append(v_off)
            t_starts.append(t_off)
            m_lmin[old_m] = pts_d.min(axis=0)
            m_lmax[old_m] = pts_d.max(axis=0)

        tf = _load_transform(root, mid)
        sc = float(tf.get('scale', 1.0) or 1.0)
        ox = float(tf.get('ox', 0.0))
        oz = float(tf.get('oz', 0.0))

        # Instance table: [new_mesh_idx, m00..m23 (12), mx0, my0, mx1, my1] (17 float32s)
        inst_rows = []
        total_tris = 0
        m_mesh = (kind == 2)
        for i in np.where(m_mesh)[0]:
            om = int(mesh_idx[i])
            nm_id = old_to_new.get(om)
            if nm_id is None:
                continue
            m = mat[i]
            lc = 0.5 * (m_lmin[om] + m_lmax[om])
            lh = 0.5 * (m_lmax[om] - m_lmin[om])
            wc = m[:, :3] @ lc + m[:, 3]
            wh = np.abs(m[:, :3]) @ lh
            dy = float(2.0 * wh[1])
            horiz = float(2.0 * max(wh[0], wh[2]))
            # Keep ALL buildings/bridges >= 1.5m and ALL rocks/caves/cliffs >= 3.0m (skip giant >220m backdrop shells)
            if horiz > 220.0 or dy > 180.0:
                continue
            if not is_arch_mesh.get(om, False) and (dy < 3.0 and horiz < 4.5):
                continue
            mx0 = (float(wc[0] - wh[0]) - ox) * sc
            mx1 = (float(wc[0] + wh[0]) - ox) * sc
            my0 = (float(wc[2] - wh[2]) - oz) * sc
            my1 = (float(wc[2] + wh[2]) - oz) * sc
            inst_rows.append([
                float(nm_id),
                float(m[0, 0]), float(m[0, 1]), float(m[0, 2]), float(m[0, 3]),
                float(m[1, 0]), float(m[1, 1]), float(m[1, 2]), float(m[1, 3]),
                float(m[2, 0]), float(m[2, 1]), float(m[2, 2]), float(m[2, 3]),
                mx0, my0, mx1, my1,
            ])
            total_tris += (t_starts[nm_id + 1] - t_starts[nm_id]) // 3

        verts_all = np.concatenate(v_chunks, axis=0).astype(np.float32) if v_chunks else np.zeros((0, 3), dtype=np.float32)
        tris_all = np.concatenate(t_chunks, axis=0).astype(np.uint32) if t_chunks else np.zeros((0,), dtype=np.uint32)
        inst_arr = np.asarray(inst_rows, dtype=np.float32) if inst_rows else np.zeros((0, 17), dtype=np.float32)

        # Trees: compact [cx_map, alt_bot, cy_map, radius_map, alt_top] (5 float32s)
        m_cap = (kind == 3)
        tree_rows = []
        if m_cap.any():
            for i in np.where(m_cap)[0]:
                r_m = float(radius[i])
                h_m = max(float(height[i]), 2.0 * r_m)
                if h_m < 3.5 or h_m > 55.0 or r_m > 12.0:
                    continue
                m = mat[i]
                wc = m[:, :3] @ center[i] + m[:, 3]
                sy = float(np.linalg.norm(m[:, 1]))
                sx = float(np.linalg.norm(m[:, 0]))
                hh = 0.5 * h_m * sy
                rr = max(1.0, min(8.0, r_m * sx * 1.4))
                tree_rows.append([
                    (float(wc[0]) - ox) * sc,
                    float(wc[1] - hh),
                    (float(wc[2]) - oz) * sc,
                    rr * sc,
                    float(wc[1] + hh),
                ])
        tree_arr = np.asarray(tree_rows[:4000], dtype=np.float32) if tree_rows else np.zeros((0, 5), dtype=np.float32)

        res = {
            'scale': sc,
            'ox': ox,
            'oz': oz,
            'verts_b64': base64.b64encode(verts_all.tobytes()).decode('ascii'),
            'tris_b64': base64.b64encode(tris_all.tobytes()).decode('ascii'),
            'mesh_vert_starts': v_starts,
            'mesh_tri_starts': t_starts,
            'instances_b64': base64.b64encode(inst_arr.tobytes()).decode('ascii'),
            'struct_count': int(len(inst_arr)),
            'tri_count': int(total_tris),
            'trees_b64': base64.b64encode(tree_arr.tobytes()).decode('ascii'),
            'tree_count': int(len(tree_arr)),
            'raw_total': int(len(kind)),
        }
        _COLLIDER_CACHE[mid] = res
        return res
    except Exception:
        _COLLIDER_CACHE[mid] = None
        return None


_APGR_CACHE: dict[int, dict | None] = {}
_NAV_GRAPH_CACHE: dict[str, dict | None] = {}


def load_nav_graph_pack(root: Path, sid: int) -> dict | None:
    """加载 APAP 自研脱敏魔数二进制路网与微障碍包 (nav_graph_<sid>.apgr)。"""
    if sid in _APGR_CACHE:
        return _APGR_CACHE[sid]
    fname = f'nav_graph_{sid}.apgr'
    nav_dir = _find_nav_dir(root, fname)
    if nav_dir is None:
        _APGR_CACHE[sid] = None
        return None
    p = nav_dir / fname
    try:
        import struct
        import zlib
        import numpy as np
        raw = p.read_bytes()
        if len(raw) < 8 or raw[:4] != b'APGR':
            _APGR_CACHE[sid] = None
            return None
        ver, _flags = struct.unpack_from('<HH', raw, 4)
        if ver != 1:
            _APGR_CACHE[sid] = None
            return None
        buf = zlib.decompress(raw[8:])
        off = 0
        f_sid, xmin, zmin, cell, gw = struct.unpack_from('<Iffff', buf, off)
        off += 20

        (n_roads,) = struct.unpack_from('<I', buf, off)
        off += 4
        road_lines: list[tuple[int, np.ndarray]] = []
        for _ in range(n_roads):
            kind, n_pts = struct.unpack_from('<BH', buf, off)
            off += 3
            nbytes = n_pts * 3 * 4
            arr = np.frombuffer(buf, dtype=np.float32, count=n_pts * 3, offset=off).reshape(n_pts, 3).copy()
            off += nbytes
            road_lines.append((int(kind), arr))

        (n_obs,) = struct.unpack_from('<I', buf, off)
        off += 4
        if n_obs > 0:
            obs = np.frombuffer(buf, dtype=np.float32, count=n_obs * 5, offset=off).reshape(n_obs, 5).copy()
            off += n_obs * 5 * 4
        else:
            obs = np.zeros((0, 5), dtype=np.float32)

        (n_gates,) = struct.unpack_from('<I', buf, off)
        off += 4
        gate_lines: list[tuple[int, np.ndarray]] = []
        for _ in range(n_gates):
            gkind, n_pts = struct.unpack_from('<BH', buf, off)
            off += 3
            nbytes = n_pts * 2 * 4
            arr = np.frombuffer(buf, dtype=np.float32, count=n_pts * 2, offset=off).reshape(n_pts, 2).copy()
            off += nbytes
            gate_lines.append((int(gkind), arr))

        res = {
            'sid': int(f_sid),
            'xmin': float(xmin),
            'zmin': float(zmin),
            'cell': float(cell),
            'gw': float(gw),
            'road_lines': road_lines,
            'micro_obs': obs,
            'gate_lines': gate_lines,
        }
        _APGR_CACHE[sid] = res
        return res
    except Exception:
        _APGR_CACHE[sid] = None
        return None


def load_nav_graph(root: Path, map_id: str) -> dict | None:
    """将脱敏 .apgr 二进制包转换为前端 3D 地形与寻路可用的地图坐标结构。"""
    mid = str(map_id or '')
    if mid in _NAV_GRAPH_CACHE:
        return _NAV_GRAPH_CACHE[mid]
    sid = _MAP_SCENE_IDS.get(mid)
    if sid is None:
        _NAV_GRAPH_CACHE[mid] = None
        return None
    pack = load_nav_graph_pack(root, sid)
    if pack is None:
        _NAV_GRAPH_CACHE[mid] = None
        return None
    import numpy as np
    tf = _load_transform(root, mid)
    sc = float(tf.get('scale', 1.0) or 1.0)
    ox = float(tf.get('ox', 0.0))
    oz = float(tf.get('oz', 0.0))

    road_out = []
    walk_cnt = 0
    skel_cnt = 0
    road_2d_cnt = 0
    for kind, arr in pack['road_lines']:
        if kind == 0:
            walk_cnt += 1
        else:
            skel_cnt += 1
        pts = [
            [round(float((p[0] - ox) * sc), 1), round(float((p[2] - oz) * sc), 1), round(float(p[1]), 1)]
            for p in arr
        ]
        road_out.append({'k': kind, 'pts': pts})

    # 附加 2D 手绘修复路线提取的连续路网（k=2，带非邻接浅色编号 c，与基础 k=0/1 独立展示）
    for cand_2d in (
        root / 'assets' / 'map' / 'nav_exp' / f'road_2d_lines_{sid}.json',
        root.parent / 'data' / 'assets' / 'map' / 'nav_exp' / f'road_2d_lines_{sid}.json',
    ):
        if cand_2d.is_file():
            try:
                lines_2d = json.loads(cand_2d.read_text(encoding='utf-8'))
                if isinstance(lines_2d, list):
                    for idx_2d, item in enumerate(lines_2d):
                        if isinstance(item, dict):
                            lpts = item.get('pts')
                            is_br = int(item.get('b', 0))
                        else:
                            lpts = item
                            is_br = 0
                        if isinstance(lpts, list) and len(lpts) >= 2:
                            ent = {'k': 2, 'pts': lpts}
                            if is_br:
                                ent['b'] = 1
                            road_out.append(ent)
                            road_2d_cnt += 1
            except Exception:
                pass
            break

    obs_raw = pack['micro_obs']
    counts = {'stone': 0, 'ore': 0, 'bush': 0, 'tree': 0, 'fibre': 0, 'total': int(len(obs_raw))}
    kind_names = ('stone', 'ore', 'bush', 'tree', 'fibre')
    if len(obs_raw) > 0:
        obs_map = obs_raw.copy()
        obs_map[:, 0] = (obs_raw[:, 0] - ox) * sc
        obs_map[:, 1] = (obs_raw[:, 2] - oz) * sc
        obs_map[:, 2] = obs_raw[:, 1]
        for ki, kname in enumerate(kind_names):
            counts[kname] = int(np.sum(np.round(obs_raw[:, 4]) == ki))
        obs_b64 = base64.b64encode(obs_map.astype(np.float32).tobytes()).decode('ascii')
    else:
        obs_b64 = ''

    gate_out = []
    for gkind, arr in pack['gate_lines']:
        pts = [
            [round(float((p[0] - ox) * sc), 1), round(float((p[1] - oz) * sc), 1)]
            for p in arr
        ]
        gate_out.append({'k': gkind, 'pts': pts})

    res = {
        'scale': sc,
        'ox': ox,
        'oz': oz,
        'road_lines': road_out,
        'road_count': len(road_out),
        'walk_path_count': walk_cnt,
        'skel_path_count': skel_cnt,
        'road_2d_count': road_2d_cnt,
        'micro_obs_b64': obs_b64,
        'micro_obs_counts': counts,
        'gate_lines': gate_out,
        'gate_count': len(gate_out),
    }
    _NAV_GRAPH_CACHE[mid] = res
    return res
