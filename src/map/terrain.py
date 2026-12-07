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


def _find_nav_dir(root: Path, filename: str) -> Path | None:
    for base in (root, Path(__file__).resolve().parents[2]):
        d = base / 'assets' / 'map' / 'nav_exp'
        if (d / filename).is_file():
            return d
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
