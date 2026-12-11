"""离线烘焙 APAP 自研脱敏地空路网与微障碍二进制包 (.apgr)。

仅从本地离线导航数据与 .apnav/.npz 缓存出发，剥离全部原始表名、
字符串与任务文案，输出魔数 APGR + zlib 压缩的纯几何与枚举二进制包：
  1) 连续 3D 基准路网折线（预置行走路径 + 道路区域骨架中轴线）
  2) 贴地微障碍点位（石块、矿石、灌木、树干、大型纤维，含半径与类别枚举）
  3) 空气墙 / 毒雾禁区边界折线
"""
from __future__ import annotations

import argparse
import json
import math
import shutil
import struct
import sys
import zlib
from pathlib import Path

import cv2
import numpy as np

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from src.map.terrain import load_apnav_pack

APGR_MAGIC = b'APGR'
APGR_VERSION = 1

_OBS_KIND_MAP = {
    'stone': (0, 1.45),
    'ore': (1, 1.25),
    'bush': (2, 1.30),
    'tree': (3, 1.55),
    'fibre': (4, 1.15),
}


def _zhang_suen_thin(binary: np.ndarray, max_iter: int = 40) -> np.ndarray:
    """纯 NumPy 向量化 Zhang-Suen 骨架细化，将 2m 道路面提取为 1px 连续中轴线。"""
    img = (binary > 0).astype(np.uint8)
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
            center = img[1:-1, 1:-1]

            nb = p2 + p3 + p4 + p5 + p6 + p7 + p8 + p9
            trans = (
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
                cond = (p2 * p4 * p6 == 0) & (p4 * p6 * p8 == 0)
            else:
                cond = (p2 * p4 * p8 == 0) & (p2 * p6 * p8 == 0)

            rm = (center == 1) & (nb >= 2) & (nb <= 6) & (trans == 1) & cond
            if np.any(rm):
                img[1:-1, 1:-1][rm] = 0
                changed = True
        if not changed:
            break
    return img


def _rdp_simplify(pts: list[tuple[float, float, float]], tol: float) -> list[tuple[float, float, float]]:
    if len(pts) <= 2:
        return pts
    ax, _, az = pts[0]
    bx, _, bz = pts[-1]
    dx, dz = bx - ax, bz - az
    seg_len = math.hypot(dx, dz)
    max_d = -1.0
    max_i = 0
    for i in range(1, len(pts) - 1):
        px, _, pz = pts[i]
        if seg_len < 1e-6:
            d = math.hypot(px - ax, pz - az)
        else:
            d = abs(dx * (pz - az) - dz * (px - ax)) / seg_len
        if d > max_d:
            max_d = d
            max_i = i
    if max_d > tol:
        left = _rdp_simplify(pts[: max_i + 1], tol)
        right = _rdp_simplify(pts[max_i:], tol)
        return left[:-1] + right
    return [pts[0], pts[-1]]


def _extract_road_centerlines(
    tag_grid: np.ndarray,
    ground_h: np.ndarray,
    xmin: float,
    zmin: float,
    cell: float,
) -> list[np.ndarray]:
    """从 tag==4 道路栅格提取连续、平滑的 3D 道路中轴线折线列表。"""
    road_mask = (tag_grid == 4).astype(np.uint8)
    if int(road_mask.sum()) < 8:
        return []
    k3 = np.ones((3, 3), np.uint8)
    closed = cv2.morphologyEx(road_mask, cv2.MORPH_CLOSE, k3)
    skel = _zhang_suen_thin(closed, max_iter=36)

    ys, xs = np.where(skel > 0)
    if len(ys) == 0:
        return []

    pts_set = set(zip(ys.tolist(), xs.tolist()))
    nbrs_map: dict[tuple[int, int], list[tuple[int, int]]] = {}
    offsets = [(-1, 0), (1, 0), (0, -1), (0, 1), (-1, -1), (-1, 1), (1, -1), (1, 1)]
    for p in pts_set:
        r, c = p
        ns = []
        for dr, dc in offsets:
            q = (r + dr, c + dc)
            if q in pts_set:
                ns.append(q)
        nbrs_map[p] = ns

    visited_edges: set[tuple[tuple[int, int], tuple[int, int]]] = set()

    def _edge_key(a, b):
        return (a, b) if a < b else (b, a)

    chains: list[list[tuple[int, int]]] = []
    # 先从端点和分叉点出发追踪主干链
    key_nodes = [p for p, ns in nbrs_map.items() if len(ns) != 2]
    for start in key_nodes:
        for nxt in nbrs_map[start]:
            ek = _edge_key(start, nxt)
            if ek in visited_edges:
                continue
            chain = [start, nxt]
            visited_edges.add(ek)
            cur = nxt
            prev = start
            while len(nbrs_map[cur]) == 2:
                n0, n1 = nbrs_map[cur]
                cand = n1 if n0 == prev else n0
                ek2 = _edge_key(cur, cand)
                if ek2 in visited_edges:
                    break
                visited_edges.add(ek2)
                chain.append(cand)
                prev, cur = cur, cand
            chains.append(chain)

    # 剩余纯闭环链
    for p, ns in nbrs_map.items():
        if len(ns) != 2:
            continue
        for nxt in ns:
            ek = _edge_key(p, nxt)
            if ek in visited_edges:
                continue
            chain = [p, nxt]
            visited_edges.add(ek)
            cur, prev = nxt, p
            while len(nbrs_map[cur]) == 2:
                n0, n1 = nbrs_map[cur]
                cand = n1 if n0 == prev else n0
                ek2 = _edge_key(cur, cand)
                if ek2 in visited_edges:
                    break
                visited_edges.add(ek2)
                chain.append(cand)
                prev, cur = cur, cand
            chains.append(chain)

    polylines: list[np.ndarray] = []
    gw = tag_grid.shape[0]
    for ch in chains:
        if len(ch) < 4:
            continue
        pts3d: list[tuple[float, float, float]] = []
        for gz, gx in ch:
            wx = xmin + gx * cell
            wz = zmin + gz * cell
            wy = float(ground_h[gz, gx])
            if wy < -1e8:
                # 邻域找有效高度
                z0, z1 = max(0, gz - 2), min(gw, gz + 3)
                x0, x1 = max(0, gx - 2), min(gw, gx + 3)
                sub = ground_h[z0:z1, x0:x1]
                ok = sub[sub > -1e8]
                wy = float(np.median(ok)) if len(ok) else 100.0
            pts3d.append((wx, wy, wz))
        simp = _rdp_simplify(pts3d, tol=2.2)
        if len(simp) >= 2:
            # 计算折线总长，过滤 < 8m 的碎毛刺
            total_l = sum(
                math.hypot(simp[i + 1][0] - simp[i][0], simp[i + 1][2] - simp[i][2])
                for i in range(len(simp) - 1)
            )
            if total_l >= 8.0:
                polylines.append(np.array(simp, dtype=np.float32))
    return polylines


def bake_apgraph_scene(
    sid: int,
    raw_dir: Path,
    apnav_root: Path,
    out_path: Path,
) -> dict:
    pack = load_apnav_pack(apnav_root, sid)
    xmin = float(pack['xmin']) if pack else -1100.0
    zmin = float(pack['zmin']) if pack else -1100.0
    cell = float(pack['cell']) if pack else 2.0
    gw = float(pack['gw']) if pack else 1100.0

    road_lines: list[tuple[int, np.ndarray]] = []

    # 1A) 预置行走路径 (world_paths.json) -> kind = 0
    # 过滤掉空中飞行生物/鸟类/长距离穿墙样条：要求贴近地表且单段不过长、不穿墙
    wp_file = raw_dir / 'world_paths.json'
    n_walk_paths = 0
    gh_chk = pack.get('ground_h') if pack is not None else None
    tg_chk = pack.get('tag_grid') if pack is not None else None
    gw_chk = int(gh_chk.shape[0]) if gh_chk is not None else 0

    def _sample_ground_ok(wx_v: float, wz_v: float) -> tuple[float, int]:
        if gh_chk is None or tg_chk is None or gw_chk <= 0:
            return (-1e9, 0)
        gx_v = int(round((wx_v - xmin) / cell))
        gz_v = int(round((wz_v - zmin) / cell))
        if not (0 <= gx_v < gw_chk and 0 <= gz_v < gw_chk):
            return (-1e9, 255)
        return (float(gh_chk[gz_v, gx_v]), int(tg_chk[gz_v, gx_v]))

    if wp_file.is_file():
        wp_all = json.loads(wp_file.read_text(encoding='utf-8'))
        for row in wp_all:
            if row.get('scene') != sid:
                continue
            pts = row.get('points') or []
            if len(pts) < 2:
                continue
            raw_pts = [[float(p[0]), float(p[1]), float(p[2])] for p in pts]
            # 先按贴地与单段长度拆分成干净的地面子链，彻底剔除浮空直线与穿墙长线
            cur_chain: list[list[float]] = []
            sub_chains: list[list[list[float]]] = []
            for p_i in raw_pts:
                gh_v, tg_v = _sample_ground_ok(p_i[0], p_i[2])
                pt_ok = True
                if gh_v > -1e8:
                    # 高于地表 > 3.5m（空中飞鸟/飞行怪路线）或低于地表 > 4.5m 一律剔除
                    if (p_i[1] - gh_v) > 3.5 or (p_i[1] - gh_v) < -4.5:
                        pt_ok = False
                if not pt_ok:
                    if len(cur_chain) >= 2:
                        sub_chains.append(cur_chain)
                    cur_chain = []
                    continue
                if cur_chain:
                    prev_p = cur_chain[-1]
                    seg_d = math.hypot(p_i[0] - prev_p[0], p_i[2] - prev_p[2])
                    seg_ok = seg_d <= 28.0 and abs(p_i[1] - prev_p[1]) <= 6.0
                    if seg_ok and gh_chk is not None and seg_d > 4.0:
                        # 检查中点是否悬空或穿墙
                        n_chk = max(2, int(seg_d // 4.0))
                        for k_c in range(1, n_chk):
                            fr = k_c / n_chk
                            mx_c = prev_p[0] + (p_i[0] - prev_p[0]) * fr
                            my_c = prev_p[1] + (p_i[1] - prev_p[1]) * fr
                            mz_c = prev_p[2] + (p_i[2] - prev_p[2]) * fr
                            mh_c, mt_c = _sample_ground_ok(mx_c, mz_c)
                            if mt_c == 255 or (mh_c > -1e8 and abs(my_c - mh_c) > 4.0):
                                seg_ok = False
                                break
                    if not seg_ok:
                        if len(cur_chain) >= 2:
                            sub_chains.append(cur_chain)
                        cur_chain = [p_i]
                        continue
                cur_chain.append(p_i)
            if len(cur_chain) >= 2:
                sub_chains.append(cur_chain)
            for ch in sub_chains:
                arr = np.array(ch, dtype=np.float32)
                road_lines.append((0, arr))
                n_walk_paths += 1

    # 1B) 导航网格道路区域 (tag==4) 骨架中轴线 -> kind = 1
    n_skel_paths = 0
    if pack is not None and pack.get('tag_grid') is not None and pack.get('ground_h') is not None:
        skels = _extract_road_centerlines(
            pack['tag_grid'], pack['ground_h'], xmin, zmin, cell
        )
        for arr in skels:
            road_lines.append((1, arr))
            n_skel_paths += 1

    # 1C) 自动桥接基准路网短断口 (2m ~ 14m，且中点位于可通行陆地且坡度平缓) -> kind = 1
    n_bridged = 0
    if len(road_lines) >= 2:
        eps: list[tuple[float, float, float, int]] = []
        for idx_r, (_k, arr) in enumerate(road_lines):
            if len(arr) >= 2:
                eps.append((float(arr[0, 0]), float(arr[0, 1]), float(arr[0, 2]), idx_r))
                eps.append((float(arr[-1, 0]), float(arr[-1, 1]), float(arr[-1, 2]), idx_r))
        ep_arr = np.array([[e[0], e[2]] for e in eps], dtype=np.float32)
        ep_r = np.array([e[3] for e in eps], dtype=np.int32)
        tag_g = pack.get('tag_grid') if pack is not None else None
        gh_g = pack.get('ground_h') if pack is not None else None
        gw_i = int(tag_g.shape[0]) if tag_g is not None else 0
        used_ep: set[int] = set()
        # 贪心按距离从小到大配对，避免重复拉线
        cand_pairs: list[tuple[float, int, int]] = []
        for i in range(len(eps)):
            dx = ep_arr[i + 1:, 0] - ep_arr[i, 0]
            dz = ep_arr[i + 1:, 1] - ep_arr[i, 1]
            d = np.hypot(dx, dz)
            hits = np.where((d >= 2.0) & (d <= 14.0))[0]
            for h_idx in hits:
                j = i + 1 + int(h_idx)
                if ep_r[i] == ep_r[j]:
                    continue
                if abs(eps[i][1] - eps[j][1]) > 3.5:
                    continue
                cand_pairs.append((float(d[h_idx]), i, j))
        cand_pairs.sort(key=lambda x: x[0])
        for dist_m, i, j in cand_pairs:
            if i in used_ep or j in used_ep:
                continue
            p0 = eps[i]
            p1 = eps[j]
            ok_mid = True
            if tag_g is not None and gh_g is not None and gw_i > 0:
                for frac in (0.33, 0.5, 0.67):
                    mx_w = p0[0] + (p1[0] - p0[0]) * frac
                    mz_w = p0[2] + (p1[2] - p0[2]) * frac
                    gx = int(round((mx_w - xmin) / cell))
                    gz = int(round((mz_w - zmin) / cell))
                    if not (0 <= gx < gw_i and 0 <= gz < gw_i):
                        ok_mid = False
                        break
                    t_m = int(tag_g[gz, gx])
                    if t_m not in (0, 4):
                        ok_mid = False
                        break
            if not ok_mid:
                continue
            used_ep.add(i)
            used_ep.add(j)
            seg = np.array([[p0[0], p0[1], p0[2]], [p1[0], p1[1], p1[2]]], dtype=np.float32)
            road_lines.append((1, seg))
            n_bridged += 1

    # 2) 贴地微障碍点位 (world_objects.json)
    obs_rows: list[tuple[float, float, float, float, float]] = []
    wo_file = raw_dir / 'world_objects.json'
    if wo_file.is_file():
        wo_all = json.loads(wo_file.read_text(encoding='utf-8'))
        for sc_entry in wo_all:
            if sc_entry.get('scene') != sid:
                continue
            cols = sc_entry.get('columns') or []
            if not all(k in cols for k in ('category', 'x', 'y', 'z')):
                continue
            ci = cols.index('category')
            xi = cols.index('x')
            yi = cols.index('y')
            zi = cols.index('z')
            for r in sc_entry.get('rows') or []:
                cat = r[ci]
                info = _OBS_KIND_MAP.get(cat)
                if info is None:
                    continue
                kind_id, rad = info
                wx, wy, wz = float(r[xi]), float(r[yi]), float(r[zi])
                obs_rows.append((wx, wy, wz, rad, float(kind_id)))

    obs_arr = np.array(obs_rows, dtype=np.float32) if obs_rows else np.zeros((0, 5), dtype=np.float32)

    # 3) 空气墙边界 (world_gates.json) — 彻底剔除毒雾(buff_zone)/天气(weather)与干扰盒
    gate_lines: list[tuple[int, np.ndarray]] = []
    wg_file = raw_dir / 'world_gates.json'
    if wg_file.is_file():
        wg_all = json.loads(wg_file.read_text(encoding='utf-8'))
        for g in wg_all:
            if g.get('scene') != sid:
                continue
            if str(g.get('kind') or '') != 'air_wall':
                continue
            shape = g.get('shape') or {}
            lines = shape.get('lines') or []
            if sid == 100:
                # 新芽山谷：仅保留外围沿山边一圈 (pts>=80) 与最内部中心一环 (x in [-300,200], z in [-250,250])
                for line in lines:
                    if len(line) < 4:
                        continue
                    xs = [float(p[0]) for p in line]
                    zs = [float(p[1]) for p in line]
                    is_outer_ring = len(line) >= 80
                    is_center_ring = (min(xs) > -300.0 and max(xs) < 220.0 and min(zs) > -260.0 and max(zs) < 240.0)
                    if is_outer_ring or is_center_ring:
                        arr = np.array([[float(p[0]), float(p[1])] for p in line], dtype=np.float32)
                        gate_lines.append((0, arr))
            elif sid == 101:
                # 弗利斯城邦：仅保留空气墙轮廓线，剔除地图中间长方形与两条超长垂直直线(均位于 boxes 中)
                for line in lines:
                    if len(line) >= 4:
                        arr = np.array([[float(p[0]), float(p[1])] for p in line], dtype=np.float32)
                        gate_lines.append((0, arr))
            else:
                for line in lines:
                    if len(line) >= 4:
                        arr = np.array([[float(p[0]), float(p[1])] for p in line], dtype=np.float32)
                        gate_lines.append((0, arr))

    # 打包为魔数二进制 APGR
    chunks = [struct.pack('<Iffff', int(sid), xmin, zmin, cell, gw)]
    chunks.append(struct.pack('<I', len(road_lines)))
    for kind, arr in road_lines:
        n_pts = min(65535, len(arr))
        chunks.append(struct.pack('<BH', int(kind), n_pts))
        chunks.append(arr[:n_pts].astype(np.float32).tobytes())

    chunks.append(struct.pack('<I', len(obs_arr)))
    if len(obs_arr) > 0:
        chunks.append(obs_arr.tobytes())

    chunks.append(struct.pack('<I', len(gate_lines)))
    for gkind, arr in gate_lines:
        n_pts = min(65535, len(arr))
        chunks.append(struct.pack('<BH', int(gkind), n_pts))
        chunks.append(arr[:n_pts].astype(np.float32).tobytes())

    payload = zlib.compress(b''.join(chunks), level=9)
    out_path.parent.mkdir(parents=True, exist_ok=True)
    header = struct.pack('<4sHH', APGR_MAGIC, APGR_VERSION, 0)
    out_path.write_bytes(header + payload)

    return {
        'sid': sid,
        'walk_paths': n_walk_paths,
        'skel_paths': n_skel_paths,
        'total_roads': len(road_lines),
        'micro_obs': int(len(obs_arr)),
        'gate_lines': len(gate_lines),
        'size_kb': round((len(header) + len(payload)) / 1024.0, 1),
    }


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument('--raw-dir', required=True)
    parser.add_argument('--apnav-root', default=str(Path(__file__).resolve().parents[1]))
    parser.add_argument('--out-dir', default=str(Path(__file__).resolve().parents[1] / 'assets' / 'map' / 'nav_exp'))
    parser.add_argument('--mirror-dir', default='')
    parser.add_argument('--sids', default='100,101,200')
    args = parser.parse_args()

    raw_dir = Path(args.raw_dir)
    apnav_root = Path(args.apnav_root)
    out_dir = Path(args.out_dir)
    mirror_dir = Path(args.mirror_dir) if args.mirror_dir else None

    for s in args.sids.split(','):
        sid = int(s.strip())
        out_p = out_dir / f'nav_graph_{sid}.apgr'
        stat = bake_apgraph_scene(sid, raw_dir, apnav_root, out_p)
        if mirror_dir is not None:
            mirror_dir.mkdir(parents=True, exist_ok=True)
            shutil.copy2(out_p, mirror_dir / out_p.name)
        print('BAKED:', stat)


if __name__ == '__main__':
    main()
