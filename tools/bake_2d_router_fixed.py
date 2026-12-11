"""从修复后的 8K 手绘 2D 路线图提取高精连续路网（支持 3D 桥上/桥下立交分离 + 防空岛高程跳变 + 断口补连）。

输入:
  - <workspace>/_tmp/2d_router_fixed/{map_id}-2d-router-fixed.png (优先)
    或 <data>/assets/map/{map_id}-2d-router-fixed.png

输出 (同时镜像写入 data/assets/map/nav_exp 和 v89/assets/map/nav_exp):
  - road_2d_soft_{sid}.png  (1100x1100 uint8 地面 A* 软偏好掩码)
  - road_2d_lines_{sid}.json (带 [mx, my, z] 3D 高度与立交桥标记 b 的连续折线集合)
"""
from __future__ import annotations

import json
import math
import shutil
import time
from collections import defaultdict
from pathlib import Path

import cv2
import numpy as np

from src.map.nav_astar import get_nav_astar
from src.map.terrain import load_terrain_heightmap

SCENES = [('sprout_valley', 100), ('felis', 101)]


def _thin_mask(bin_img: np.ndarray, max_iter: int = 48) -> np.ndarray:
    """Zhang-Suen 细化，将 2K 路面掩码抽取为 1px 中心骨架。"""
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


def _px2k_to_map(x2k: float, y2k: float) -> tuple[float, float]:
    mx = x2k * 4.0 + 1.5 - 4096.0
    my = 4096.0 - (y2k * 4.0 + 1.5)
    return mx, my


class TerrainSampler:
    """结合 3D 底图地形网格与导航高度，自动屏蔽空岛/悬浮平台跳变。"""

    def __init__(self, g, hm: dict | None):
        self.g = g
        self.hm_grid = None
        self.hm_bounds = None
        if hm is not None and hm.get('heights_b64'):
            import base64
            gw = int(hm['grid_w'])
            gh = int(hm['grid_h'])
            raw = np.frombuffer(base64.b64decode(hm['heights_b64']), dtype=np.float32)
            if raw.size == gw * gh:
                self.hm_grid = raw.reshape(gh, gw)
                self.hm_bounds = (
                    float(hm['x_min']),
                    float(hm['x_max']),
                    float(hm['y_min']),
                    float(hm['y_max']),
                    gw,
                    gh,
                )

    def sample_mesh_z(self, mx: float, my: float) -> float | None:
        if self.hm_grid is None or self.hm_bounds is None:
            return None
        xmin, xmax, ymin, ymax, gw, gh = self.hm_bounds
        if not (xmin <= mx <= xmax and ymin <= my <= ymax):
            return None
        fx = (mx - xmin) / max(1e-6, xmax - xmin) * (gw - 1)
        fy = (my - ymin) / max(1e-6, ymax - ymin) * (gh - 1)
        x0 = max(0, min(gw - 2, int(fx)))
        y0 = max(0, min(gh - 2, int(fy)))
        tx = fx - x0
        ty = fy - y0
        z00 = float(self.hm_grid[y0, x0])
        z10 = float(self.hm_grid[y0, x0 + 1])
        z01 = float(self.hm_grid[y0 + 1, x0])
        z11 = float(self.hm_grid[y0 + 1, x0 + 1])
        vals = [v for v in (z00, z10, z01, z11) if v > -1e5]
        if len(vals) == 4:
            return (1 - ty) * ((1 - tx) * z00 + tx * z10) + ty * ((1 - tx) * z01 + tx * z11)
        if vals:
            return float(np.median(vals))
        return None

    def sample_nav_z(self, mx: float, my: float) -> float | None:
        g = self.g
        rr, cc = g.map_to_rc(mx, my)
        if 0 <= rr < g.gw and 0 <= cc < g.gw:
            z = float(g.ground_h[rr, cc])
            if z > -1e7:
                return z
        return None

    def sample_safe_z(self, mx: float, my: float) -> float | None:
        """返回防空岛跳变后的安全地面/桥面高度（若导航高度比地形高 >40m 视为空岛并回落地形）。"""
        mz = self.sample_mesh_z(mx, my)
        nz = self.sample_nav_z(mx, my)
        if mz is not None and nz is not None:
            if nz - mz > 40.0 or mz - nz > 40.0:
                return mz
            return nz
        return mz if mz is not None else nz

    def sample_tag(self, mx: float, my: float) -> int:
        g = self.g
        rr, cc = g.map_to_rc(mx, my)
        if 0 <= rr < g.gw and 0 <= cc < g.gw:
            return int(g.tag_grid[rr, cc])
        return 0


def _bridge_skeleton_gaps(skel: np.ndarray) -> np.ndarray:
    """在 2K 骨架上补连残留的短断口（端点对向直连 <=22px，端点射线 T 形接驳 <=16px）。"""
    out = (skel > 0).astype(np.uint8)
    H, W = out.shape
    ys, xs = np.nonzero(out)
    if len(ys) == 0:
        return out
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

    # 收集所有端点及其向外切向量
    endpoints = []
    for p, nb in nbrs.items():
        if len(nb) != 1:
            continue
        chain = [p]
        prev, cur = p, nb[0]
        while len(chain) < 10:
            chain.append(cur)
            cnb = nbrs.get(cur, [])
            if len(cnb) != 2:
                break
            nxt = cnb[0] if cnb[1] == prev else cnb[1]
            prev, cur = cur, nxt
        tail = chain[-1]
        dr = p[0] - tail[0]
        dc = p[1] - tail[1]
        L = math.hypot(dr, dc)
        if L > 1e-6:
            endpoints.append((p[0], p[1], dr / L, dc / L))

    # 连通块标签（用于允许跨块优先、同块更严格）
    _, cc_lbl = cv2.connectedComponents(out, connectivity=8)

    # 1) 端点-端点对齐直连（<=22px = 88 地图单位）
    used = set()
    cands = []
    for i in range(len(endpoints)):
        r1, c1, ur1, uc1 = endpoints[i]
        for j in range(i + 1, len(endpoints)):
            r2, c2, ur2, uc2 = endpoints[j]
            d = math.hypot(r2 - r1, c2 - c1)
            if d < 2.0 or d > 22.0:
                continue
            vr, vc = (r2 - r1) / d, (c2 - c1) / d
            dot1 = ur1 * vr + uc1 * vc
            dot2 = -(ur2 * vr + uc2 * vc)
            same_cc = int(cc_lbl[r1, c1]) == int(cc_lbl[r2, c2])
            min_dot = 0.65 if same_cc else 0.42
            if dot1 >= min_dot and dot2 >= min_dot:
                cands.append((d - (dot1 + dot2) * 3.0, i, j))
    cands.sort(key=lambda x: x[0])
    bridged = 0
    for _, i, j in cands:
        if i in used or j in used:
            continue
        r1, c1, _, _ = endpoints[i]
        r2, c2, _, _ = endpoints[j]
        cv2.line(out, (c1, r1), (c2, r2), 1, thickness=1)
        used.add(i)
        used.add(j)
        bridged += 1

    # 2) 未配对端点向前射线接驳 T 形路口（<=16px = 64 地图单位）
    for i, (r1, c1, ur1, uc1) in enumerate(endpoints):
        if i in used:
            continue
        cc1 = int(cc_lbl[r1, c1])
        hit = None
        for step in range(3, 17):
            rr = int(round(r1 + ur1 * step))
            cc = int(round(c1 + uc1 * step))
            if not (1 <= rr < H - 1 and 1 <= cc < W - 1):
                break
            # 3x3 命中检查
            found = None
            for dr in (-1, 0, 1):
                for dc in (-1, 0, 1):
                    if out[rr + dr, cc + dc] > 0:
                        if math.hypot(rr + dr - r1, cc + dc - c1) >= 3.0:
                            # 若同连通块，仅在距离 >= 5px 时接驳避免自环
                            if int(cc_lbl[rr + dr, cc + dc]) != cc1 or step >= 5:
                                found = (rr + dr, cc + dc)
                                break
                if found is not None:
                    break
            if found is not None:
                hit = found
                break
        if hit is not None:
            cv2.line(out, (c1, r1), (hit[1], hit[0]), 1, thickness=1)
            bridged += 1

    if bridged > 0:
        out = _thin_mask(out, max_iter=16)
    return out


def _smooth_xy(pts: list[tuple[float, float]], passes: int = 2) -> list[tuple[float, float]]:
    if len(pts) <= 3:
        return pts
    cur = list(pts)
    closed = math.hypot(cur[0][0] - cur[-1][0], cur[0][1] - cur[-1][1]) < 6.0
    for _ in range(passes):
        nxt = [cur[0]]
        for i in range(1, len(cur) - 1):
            x = 0.25 * cur[i - 1][0] + 0.5 * cur[i][0] + 0.25 * cur[i + 1][0]
            y = 0.25 * cur[i - 1][1] + 0.5 * cur[i][1] + 0.25 * cur[i + 1][1]
            nxt.append((x, y))
        nxt.append(cur[-1])
        if closed:
            nxt[-1] = nxt[0]
        cur = nxt
    return cur


def _extract_graph_edges(skel: np.ndarray, spur_px: int = 4, junc_radius: int = 6) -> tuple[dict[int, tuple[float, float]], list[dict]]:
    """将 1px 骨架转为干净拓扑图：仅裁剪极短毛刺(<=4px)、合并宽交叉口(<=6px)、绝不误删正常连接边。"""
    ys, xs = np.nonzero(skel)
    if len(ys) == 0:
        return {}, []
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

    # 1) 仅裁剪极短边缘毛刺（<= spur_px = 4px ≈ 4m）
    for _ in range(2):
        to_remove: set[tuple[int, int]] = set()
        for p, nb in list(nbrs.items()):
            if len(nb) != 1:
                continue
            chain = [p]
            prev, cur = p, nb[0]
            hit_junc = False
            while True:
                cnb = nbrs.get(cur, [])
                if len(cnb) >= 3:
                    hit_junc = True
                    break
                chain.append(cur)
                if len(cnb) != 2 or len(chain) > spur_px:
                    break
                nxt = cnb[0] if cnb[1] == prev else cnb[1]
                prev, cur = cur, nxt
            if hit_junc and len(chain) <= spur_px:
                to_remove.update(chain)
        if not to_remove:
            break
        for p in to_remove:
            nbrs.pop(p, None)
        for p in list(nbrs.keys()):
            nbrs[p] = [q for q in nbrs[p] if q not in to_remove]

    # 2) 将 deg >= 3 的分叉像素按 junc_radius (6px) 聚类为完整交叉口节点，防止宽立交口拆成两个近邻三岔
    junc_pixels = [p for p, nb in nbrs.items() if len(nb) >= 3]
    px_to_node: dict[tuple[int, int], int] = {}
    node_pos: dict[int, tuple[float, float]] = {}
    next_nid = 0

    junc_visited: set[tuple[int, int]] = set()
    junc_set = set(junc_pixels)
    for jp in junc_pixels:
        if jp in junc_visited:
            continue
        cluster = [jp]
        junc_visited.add(jp)
        queue = [jp]
        while queue:
            cr, cc = queue.pop()
            for dr in range(-junc_radius, junc_radius + 1):
                for dc in range(-junc_radius, junc_radius + 1):
                    q = (cr + dr, cc + dc)
                    if q in junc_set and q not in junc_visited:
                        junc_visited.add(q)
                        cluster.append(q)
                        queue.append(q)
        nid = next_nid
        next_nid += 1
        mr = sum(p[0] for p in cluster) / len(cluster)
        mc = sum(p[1] for p in cluster) / len(cluster)
        node_pos[nid] = (mc, mr)  # (x, y)
        for p in cluster:
            px_to_node[p] = nid
        # 吸收夹在同簇分叉像素之间、完全位于簇包围盒内的短像素链，避免内部自环
        r_min = min(p[0] for p in cluster) - 1
        r_max = max(p[0] for p in cluster) + 1
        c_min = min(p[1] for p in cluster) - 1
        c_max = max(p[1] for p in cluster) + 1
        for p in list(cluster):
            for q in nbrs.get(p, []):
                if q in px_to_node or len(nbrs.get(q, [])) != 2:
                    continue
                # 追踪这条 deg=2 短链是否立刻回到同一个 nid
                sub = [q]
                prev, cur = p, q
                loops_back = False
                while len(sub) <= junc_radius * 2 + 2:
                    cnb = nbrs.get(cur, [])
                    if len(cnb) != 2:
                        break
                    nxt = cnb[0] if cnb[1] == prev else cnb[1]
                    if px_to_node.get(nxt) == nid:
                        loops_back = True
                        break
                    if nxt in px_to_node:
                        break
                    if not (r_min <= nxt[0] <= r_max and c_min <= nxt[1] <= c_max):
                        break
                    sub.append(nxt)
                    prev, cur = cur, nxt
                if loops_back:
                    for sp in sub:
                        px_to_node[sp] = nid

    # 3) 端点 (deg == 1) 作为独立节点
    for p, nb in nbrs.items():
        if len(nb) == 1 and p not in px_to_node:
            nid = next_nid
            next_nid += 1
            node_pos[nid] = (float(p[1]), float(p[0]))
            px_to_node[p] = nid

    # 4) 从所有节点出发追踪拓扑边
    def _ek(a, b):
        return (a, b) if a < b else (b, a)

    visited_px_edges: set[tuple[tuple[int, int], tuple[int, int]]] = set()
    edges: list[dict] = []

    for p, u_nid in list(px_to_node.items()):
        for nxt in nbrs.get(p, []):
            if px_to_node.get(nxt) == u_nid:
                continue
            ek = _ek(p, nxt)
            if ek in visited_px_edges:
                continue
            visited_px_edges.add(ek)
            chain = [node_pos[u_nid]]
            prev, cur = p, nxt
            while cur not in px_to_node:
                chain.append((float(cur[1]), float(cur[0])))
                cnb = nbrs.get(cur, [])
                if len(cnb) != 2:
                    break
                cand = cnb[0] if cnb[1] == prev else cnb[1]
                ek2 = _ek(cur, cand)
                if ek2 in visited_px_edges:
                    break
                visited_px_edges.add(ek2)
                prev, cur = cur, cand
            if cur in px_to_node:
                v_nid = px_to_node[cur]
                chain.append(node_pos[v_nid])
            else:
                v_nid = next_nid
                next_nid += 1
                node_pos[v_nid] = (float(cur[1]), float(cur[0]))
                px_to_node[cur] = v_nid
                chain.append(node_pos[v_nid])
            # 丢弃交叉口内部极短自环（消除 180° 折返，同时保留真实小回环）
            if u_nid == v_nid and len(chain) < 8:
                continue
            if len(chain) >= 2:
                edges.append({'u': u_nid, 'v': v_nid, 'pts': chain})

    # 5) 处理纯闭合环
    for p, nb in nbrs.items():
        if p in px_to_node or len(nb) != 2:
            continue
        for nxt in nb:
            ek = _ek(p, nxt)
            if ek in visited_px_edges:
                continue
            visited_px_edges.add(ek)
            nid = next_nid
            next_nid += 1
            node_pos[nid] = (float(p[1]), float(p[0]))
            chain = [(float(p[1]), float(p[0]))]
            prev, cur = p, nxt
            while cur != p:
                chain.append((float(cur[1]), float(cur[0])))
                cnb = nbrs.get(cur, [])
                if len(cnb) != 2:
                    break
                cand = cnb[0] if cnb[1] == prev else cnb[1]
                ek2 = _ek(cur, cand)
                if ek2 in visited_px_edges:
                    break
                visited_px_edges.add(ek2)
                prev, cur = cur, cand
            chain.append((float(p[1]), float(p[0])))
            if len(chain) >= 8:
                edges.append({'u': nid, 'v': nid, 'pts': chain})

    return node_pos, edges


def _edge_tangent_and_z(edge: dict, at_start: bool, ts: TerrainSampler) -> tuple[tuple[float, float], float | None, bool, float]:
    pts = edge['pts'] if at_start else list(reversed(edge['pts']))
    n = len(pts)
    # 用远离交叉口 4..18 px 处算切向，避开交叉口中心畸变
    i0 = min(n - 1, 4) if n > 8 else 0
    i1 = min(n - 1, 18)
    dx = pts[i1][0] - pts[i0][0]
    dy = pts[i1][1] - pts[i0][1]
    L = math.hypot(dx, dy)
    if L < 1e-6:
        dx = pts[-1][0] - pts[0][0]
        dy = pts[-1][1] - pts[0][1]
        L = max(1e-6, math.hypot(dx, dy))
    u = (dx / L, dy / L)

    # 采样 6..26 px 远端两臂高程，避开交叉口中心单层高度混叠
    zs = []
    bridge_hits = 0
    samples = 0
    s0 = min(n - 1, 6)
    s1 = min(n, 28)
    for idx in range(s0, s1, 2):
        mx, my = _px2k_to_map(pts[idx][0], pts[idx][1])
        z = ts.sample_safe_z(mx, my)
        if z is not None:
            zs.append(z)
        if ts.sample_tag(mx, my) == 4:
            bridge_hits += 1
        samples += 1
    z_med = float(np.median(zs)) if zs else None
    is_bridge = (samples > 0 and bridge_hits >= max(2, samples // 3))
    edge_len = sum(math.hypot(pts[k + 1][0] - pts[k][0], pts[k + 1][1] - pts[k][1]) for k in range(n - 1))
    return u, z_med, is_bridge, edge_len


def _merge_routes_with_bridge_separation(node_pos: dict[int, tuple[float, float]], edges: list[dict], ts: TerrainSampler):
    """在交叉口按直行连续性合并主干，并在 >=4 岔立交口依据对向直行+远端3D高度严格分离桥上/桥下。"""
    inc: dict[int, list[tuple[int, bool]]] = defaultdict(list)
    for idx, e in enumerate(edges):
        inc[e['u']].append((idx, True))
        if e['v'] != e['u']:
            inc[e['v']].append((idx, False))

    pair_map: dict[tuple[int, bool], tuple[int, bool]] = {}
    overpass_nodes: dict[tuple[int, bool], float] = {}
    bridge_crossings = 0

    for nid, stubs in inc.items():
        if len(stubs) < 2:
            continue
        if len(stubs) == 2:
            a, b = stubs[0], stubs[1]
            if a[0] != b[0]:
                pair_map[a] = b
                pair_map[b] = a
            continue

        info = {}
        for st in stubs:
            info[st] = _edge_tangent_and_z(edges[st[0]], st[1], ts)

        def _turn_deg(s1, s2) -> float:
            u1 = info[s1][0]
            u2 = info[s2][0]
            dot = max(-1.0, min(1.0, -(u1[0] * u2[0] + u1[1] * u2[1])))
            return math.degrees(math.acos(dot))

        # 对于 >=4 岔口（含 4 岔或带 1 个短干扰支路的 5 岔），先挑出所有满足直行(<55°)且高程匹配的对向配对
        if len(stubs) >= 4:
            # 过滤掉极短干扰毛刺（如果有 >4 条臂，优先取最长的 4 条主臂做立交判定）
            main_stubs = sorted(stubs, key=lambda st: info[st][3], reverse=True)[:4]
            best_split = None
            best_score = 1e9
            combos = [
                ((main_stubs[0], main_stubs[1]), (main_stubs[2], main_stubs[3])),
                ((main_stubs[0], main_stubs[2]), (main_stubs[1], main_stubs[3])),
                ((main_stubs[0], main_stubs[3]), (main_stubs[1], main_stubs[2])),
            ]
            for (a1, a2), (b1, b2) in combos:
                if a1[0] == a2[0] or b1[0] == b2[0]:
                    continue
                ta = _turn_deg(a1, a2)
                tb = _turn_deg(b1, b2)
                if ta < 55.0 and tb < 55.0:
                    za = [z for z in (info[a1][1], info[a2][1]) if z is not None]
                    zb = [z for z in (info[b1][1], info[b2][1]) if z is not None]
                    ba = info[a1][2] or info[a2][2]
                    bb = info[b1][2] or info[b2][2]
                    dza = abs(za[0] - za[1]) if len(za) == 2 else 0.0
                    dzb = abs(zb[0] - zb[1]) if len(zb) == 2 else 0.0
                    dz_between = abs((sum(za) / len(za)) - (sum(zb) / len(zb))) if (za and zb) else 0.0
                    # 立交特征：两对各自高程一致（dza, dzb 小），而两对之间存在明显高差（>=3.5m）或桥面标记不同
                    if (dz_between >= 3.5 or (ba != bb and dz_between >= 1.5)) and dza <= 12.0 and dzb <= 12.0:
                        sc = ta + tb + (dza + dzb) * 2.0 - dz_between * 3.0
                        if sc < best_score:
                            best_score = sc
                            best_split = ((a1, a2), (b1, b2), za, zb)
            if best_split is not None:
                (a1, a2), (b1, b2), za, zb = best_split
                pair_map[a1] = a2
                pair_map[a2] = a1
                pair_map[b1] = b2
                pair_map[b2] = b1
                bridge_crossings += 1
                if za and zb:
                    ma, mb = sum(za) / len(za), sum(zb) / len(zb)
                    high_pair, high_z = ((a1, a2), ma) if ma > mb else ((b1, b2), mb)
                    overpass_nodes[high_pair[0]] = high_z
                    overpass_nodes[high_pair[1]] = high_z
                continue

        # 一般 3 岔/多岔口：仅允许直行(<48°)且高程连续(dz <= 5.5m)配对，严禁 90° 错接
        used: set[tuple[int, bool]] = set()
        cands = []
        for i in range(len(stubs)):
            for j in range(i + 1, len(stubs)):
                s1, s2 = stubs[i], stubs[j]
                if s1[0] == s2[0]:
                    continue
                tdeg = _turn_deg(s1, s2)
                if tdeg > 48.0:
                    continue
                z1, z2 = info[s1][1], info[s2][1]
                dz = abs(z1 - z2) if (z1 is not None and z2 is not None) else 0.0
                if dz > 5.5:
                    continue
                cands.append((tdeg + dz * 4.0, s1, s2))
        cands.sort(key=lambda x: x[0])
        for _, s1, s2 in cands:
            if s1 in used or s2 in used:
                continue
            used.add(s1)
            used.add(s2)
            pair_map[s1] = s2
            pair_map[s2] = s1

    visited_edge: set[int] = set()
    routes: list[dict] = []

    def _trace(start_edge: int, start_at_u: bool) -> dict:
        pts_all: list[tuple[float, float]] = []
        bridge_marks: list[tuple[int, float]] = []
        edge_count = 0

        cur_e = start_edge
        from_start = start_at_u
        first_node = edges[cur_e]['u'] if from_start else edges[cur_e]['v']
        while True:
            visited_edge.add(cur_e)
            edge_count += 1
            e = edges[cur_e]
            seg = e['pts'] if from_start else list(reversed(e['pts']))
            if not pts_all:
                pts_all.extend(seg)
            else:
                pts_all.extend(seg[1:])
            exit_stub = (cur_e, not from_start)
            if exit_stub in overpass_nodes:
                bridge_marks.append((len(pts_all) - 1, overpass_nodes[exit_stub]))
            nxt_stub = pair_map.get(exit_stub)
            if nxt_stub is None or nxt_stub[0] in visited_edge:
                last_node = e['v'] if from_start else e['u']
                break
            cur_e, from_start = nxt_stub[0], nxt_stub[1]
        both_junc = (len(inc[first_node]) >= 2 and len(inc[last_node]) >= 2)
        return {'pts': pts_all, 'bridge_marks': bridge_marks, 'both_junc': both_junc}

    for idx in range(len(edges)):
        if idx in visited_edge:
            continue
        has_u = (idx, True) in pair_map
        has_v = (idx, False) in pair_map
        if not has_u:
            routes.append(_trace(idx, True))
        elif not has_v:
            routes.append(_trace(idx, False))

    for idx in range(len(edges)):
        if idx in visited_edge:
            continue
        routes.append(_trace(idx, True))

    return routes, bridge_crossings


def _despike_z_profile(map_xy: list[tuple[float, float]], zs: list[float], mesh_zs: list[float | None]) -> list[float]:
    """沿单条连续路线彻底剔除空岛/悬浮平台拉高区段，保证整条路线高程平滑连续贴地。"""
    n = len(zs)
    if n <= 2:
        return zs
    out = list(zs)

    # 1) 任何相对底图地形高出 >35m 的点先拉回底图地形
    for i in range(n):
        mz = mesh_zs[i]
        if mz is not None and abs(out[i] - mz) > 35.0:
            out[i] = mz

    # 2) 剥离整段空岛高台：检测任意向上陡跳 (>22m) 并在回落到地面高度前整段线性插值替换
    for _pass in range(3):
        # 正向：处理“地面 -> 空岛 -> 地面”或“地面 -> 空岛(末端)”
        i = 1
        while i < n:
            if out[i] - out[i - 1] > 22.0:
                base_z = out[i - 1]
                j = i + 1
                while j < n and out[j] > base_z + 22.0 and (j - i) < 160:
                    j += 1
                if j < n and out[j] <= base_z + 22.0:
                    end_z = out[j]
                    span = j - (i - 1)
                    for k in range(i, j):
                        t = (k - (i - 1)) / span
                        out[k] = base_z + (end_z - base_z) * t
                    i = j + 1
                    continue
                else:
                    # 一直到末端都在空岛上（阶跃 >55m 或短末梢 <=40 点），拉回 base_z
                    if (out[i] - base_z) > 55.0 or (n - i) <= 40:
                        for k in range(i, n):
                            out[k] = base_z
                    i = j
                    continue
            i += 1

        # 反向：处理“空岛(起端) -> 地面”
        i = n - 2
        while i >= 0:
            if out[i] - out[i + 1] > 22.0:
                base_z = out[i + 1]
                j = i - 1
                while j >= 0 and out[j] > base_z + 22.0 and (i - j) < 160:
                    j -= 1
                if j >= 0 and out[j] <= base_z + 22.0:
                    start_z = out[j]
                    span = (i + 1) - j
                    for k in range(j + 1, i + 1):
                        t = (k - j) / span
                        out[k] = start_z + (base_z - start_z) * t
                    i = j - 1
                    continue
                else:
                    if (out[i] - base_z) > 55.0 or (i + 1) <= 40:
                        for k in range(0, i + 1):
                            out[k] = base_z
                    i = j
                    continue
            i -= 1

    # 3) 滑动窗口中位去孤立单点尖刺
    for _ in range(2):
        nxt = list(out)
        for i in range(1, n - 1):
            w0 = max(0, i - 4)
            w1 = min(n, i + 5)
            med = float(np.median(out[w0:w1]))
            if abs(out[i] - med) > 10.0:
                nxt[i] = med
        out = nxt
    return out


def bake_one(
    root: Path,
    fixed_dir: Path,
    map_img_dir: Path,
    out_dir: Path,
    mirror_dir: Path,
    map_id: str,
    sid: int,
) -> dict:
    t0 = time.time()
    g = get_nav_astar(root, map_id)
    if g is None:
        raise RuntimeError(f'NavAStarGraph not loaded for {map_id}')
    hm = load_terrain_heightmap(root, map_id)
    ts = TerrainSampler(g, hm)

    src_p = fixed_dir / f'{map_id}-2d-router-fixed.png'
    if not src_p.is_file():
        src_p = map_img_dir / f'{map_id}-2d-router-fixed.png'
    if not src_p.is_file():
        raise FileNotFoundError(src_p)

    dst_fixed = map_img_dir / f'{map_id}-2d-router-fixed.png'
    if src_p.resolve() != dst_fixed.resolve():
        shutil.copy2(src_p, dst_fixed)

    mask8k = cv2.imread(str(src_p), cv2.IMREAD_GRAYSCALE)
    if mask8k is None or mask8k.shape != (8192, 8192):
        raise ValueError(f'Unexpected mask shape for {src_p}: {None if mask8k is None else mask8k.shape}')

    # 1) 1100x1100 软偏好掩码 road_2d_soft_{sid}.png
    mask8k_dil = cv2.dilate((mask8k > 127).astype(np.uint8) * 255, np.ones((5, 5), np.uint8))
    rr, cc = np.meshgrid(
        np.arange(g.gw, dtype=np.float32),
        np.arange(g.gw, dtype=np.float32),
        indexing='ij',
    )
    mx_g = (g.xmin + cc * g.cell - g.ox) * g.scale
    my_g = (g.zmin + rr * g.cell - g.oz) * g.scale
    ix = np.clip(np.round(mx_g + 4096.0).astype(np.int32), 0, 8191)
    iy = np.clip(np.round(4096.0 - my_g).astype(np.int32), 0, 8191)
    soft_u8 = ((mask8k_dil[iy, ix] > 127) & g.passable).astype(np.uint8) * 255

    out_dir.mkdir(parents=True, exist_ok=True)
    out_soft = out_dir / f'road_2d_soft_{sid}.png'
    cv2.imwrite(str(out_soft), soft_u8, [cv2.IMWRITE_PNG_COMPRESSION, 9])

    # 2) 2K 骨架化 + 骨架断口直连补桥 + 拓扑图 + 立交分离 + 防空岛平滑高程
    m2k = (mask8k > 127).reshape(2048, 4, 2048, 4).max(axis=(1, 3)).astype(np.uint8)
    skel = _thin_mask(m2k, max_iter=48)
    skel = _bridge_skeleton_gaps(skel)
    node_pos, edges = _extract_graph_edges(skel, spur_px=4, junc_radius=6)
    raw_routes, bridge_crossings = _merge_routes_with_bridge_separation(node_pos, edges, ts)

    lines_out: list[dict] = []
    total_len_all = 0.0
    max_z_jump = 0.0
    for rr_item in raw_routes:
        pts_2k = rr_item['pts']
        if len(pts_2k) < 2:
            continue
        map_xy = [_px2k_to_map(x, y) for x, y in pts_2k]
        if len(map_xy) >= 4:
            map_xy = _smooth_xy(map_xy, passes=2)

        mesh_zs = [ts.sample_mesh_z(x, y) for x, y in map_xy]
        raw_zs = [ts.sample_safe_z(x, y) for x, y in map_xy]
        valid_idx = [i for i, z in enumerate(raw_zs) if z is not None]
        if not valid_idx:
            zs_f = [0.0] * len(map_xy)
        else:
            zs_f = [
                float(raw_zs[i]) if raw_zs[i] is not None else float(raw_zs[min(valid_idx, key=lambda vi: abs(vi - i))])
                for i in range(len(map_xy))
            ]

        # 防空岛尖刺滤波
        zs_f = _despike_z_profile(map_xy, zs_f, mesh_zs)

        # 立交桥上窗口平滑抬升（仅在已识别的立交桥上生效，上限 +35m）
        has_bridge = len(rr_item['bridge_marks']) > 0
        for b_idx, high_z in rr_item['bridge_marks']:
            win = 14
            for k in range(max(0, b_idx - win), min(len(zs_f), b_idx + win + 1)):
                w = 1.0 - abs(k - b_idx) / (win + 1.0)
                if high_z > zs_f[k] and high_z - zs_f[k] <= 35.0:
                    zs_f[k] = zs_f[k] + (high_z - zs_f[k]) * w

        simp_xy = _rdp(map_xy, eps=2.5)
        if len(simp_xy) < 2:
            continue
        xy_to_z = {(x, y): z for (x, y), z in zip(map_xy, zs_f)}
        mpts: list[list[float]] = []
        seg_len = 0.0
        for x, y in simp_xy:
            z = xy_to_z.get((x, y))
            if z is None:
                z = ts.sample_safe_z(x, y) or 0.0
            if mpts:
                seg_len += math.hypot(x - mpts[-1][0], y - mpts[-1][1])
                max_z_jump = max(max_z_jump, abs(z - mpts[-1][2]))
            mpts.append([round(float(x), 1), round(float(y), 1), round(float(z), 1)])

        # 只要两端都连在路口上（连接短边），绝不因短而丢弃；仅过滤极短孤立碎点
        if not rr_item['both_junc'] and seg_len < 12.0:
            continue
        total_len_all += seg_len
        entry: dict = {'pts': mpts}
        if has_bridge:
            entry['b'] = 1
        lines_out.append(entry)

    # 修正 2D 平面掩码中因桥面遮挡导致的已知立交 90° 错接（东西高架桥 vs 南北桥底）
    if map_id == 'sprout_valley':
        def _find_idx(pts: list[list[float]], tx: float, ty: float, rad: float = 45.0) -> int | None:
            best_i, best_d = None, rad
            for i, p in enumerate(pts):
                d = math.hypot(p[0] - tx, p[1] - ty)
                if d < best_d:
                    best_d = d
                    best_i = i
            return best_i

        ws_idx = None
        en_idx = None
        ws_pts_pos = None
        en_pts_pos = None
        for ri, ent in enumerate(lines_out):
            pts = ent['pts']
            i_s = _find_idx(pts, 1681.0, -652.5, 40.0)
            i_w = _find_idx(pts, 1605.5, -576.5, 45.0)
            if i_s is not None and i_w is not None and ws_idx is None:
                ws_idx = ri
                ws_pts_pos = (i_s, i_w)
            i_e = _find_idx(pts, 1817.5, -702.5, 50.0)
            i_n = _find_idx(pts, 1717.5, -605.5, 40.0)
            if i_e is not None and i_n is not None and en_idx is None:
                en_idx = ri
                en_pts_pos = (i_e, i_n)

        if ws_idx is not None and en_idx is not None and ws_idx != en_idx:
            ws_pts = list(lines_out[ws_idx]['pts'])
            en_pts = list(lines_out[en_idx]['pts'])
            i_s, i_w = ws_pts_pos
            i_e, i_n = en_pts_pos

            if i_s > i_w:
                ws_pts.reverse()
                n_ws = len(ws_pts)
                i_s, i_w = n_ws - 1 - i_s, n_ws - 1 - i_w
            if i_e > i_n:
                en_pts.reverse()
                n_en = len(en_pts)
                i_e, i_n = n_en - 1 - i_e, n_en - 1 - i_n

            south_arm = ws_pts[: i_s + 1]
            west_arm = ws_pts[i_w:]
            east_arm = en_pts[: i_e + 1]
            north_arm = en_pts[i_n:]

            for arm in (west_arm[:12], east_arm[-12:]):
                for p in arm:
                    nz = ts.sample_nav_z(p[0], p[1])
                    if nz is not None and 135.0 <= nz <= 175.0:
                        p[2] = round(float(nz), 1)

            w_to_br = list(reversed(west_arm))
            e_from_br = list(reversed(east_arm))
            p_w = w_to_br[-1]
            p_e = e_from_br[0]
            bridge_span = []
            for k in range(1, 5):
                t = k / 5.0
                bridge_span.append([
                    round(p_w[0] + (p_e[0] - p_w[0]) * t, 1),
                    round(p_w[1] + (p_e[1] - p_w[1]) * t, 1),
                    round(p_w[2] + (p_e[2] - p_w[2]) * t, 1),
                ])
            ew_bridge_pts = w_to_br + bridge_span + e_from_br

            p_s = south_arm[-1]
            p_n = north_arm[0]
            mid_ns = [
                round((p_s[0] + p_n[0]) * 0.5, 1),
                round((p_s[1] + p_n[1]) * 0.5, 1),
                round((p_s[2] + p_n[2]) * 0.5, 1),
            ]
            ns_under_pts = south_arm + [mid_ns] + north_arm

            lines_out[ws_idx] = {'pts': ew_bridge_pts, 'b': 1}
            lines_out[en_idx] = {'pts': ns_under_pts}
            bridge_crossings += 1

    out_lines = out_dir / f'road_2d_lines_{sid}.json'
    out_lines.write_text(json.dumps(lines_out, separators=(',', ':')), encoding='utf-8')

    if mirror_dir is not None:
        mirror_dir.mkdir(parents=True, exist_ok=True)
        shutil.copy2(out_soft, mirror_dir / out_soft.name)
        shutil.copy2(out_lines, mirror_dir / out_lines.name)

    total_km = total_len_all / max(1e-6, g.scale) / 1000.0
    return {
        'map_id': map_id,
        'sid': sid,
        'soft_cells': int((soft_u8 > 0).sum()),
        'routes': len(lines_out),
        'bridge_crossings': bridge_crossings,
        'max_z_jump_m': round(max_z_jump, 1),
        'total_km': round(total_km, 2),
        'lines_kb': round(out_lines.stat().st_size / 1024.0, 1),
        'time_s': round(time.time() - t0, 2),
    }


if __name__ == '__main__':
    root = Path(__file__).resolve().parents[1]
    fixed_dir = root.parent / '_tmp' / '2d_router_fixed'
    data_root = root.parent / 'data'
    map_img_dir = data_root / 'assets' / 'map'
    out_dir = data_root / 'assets' / 'map' / 'nav_exp'
    mirror_dir = root / 'assets/map/nav_exp'
    for mid, sid in SCENES:
        print('BAKED_FIXED_ROUTER:', bake_one(root, fixed_dir, map_img_dir, out_dir, mirror_dir, mid, sid))
