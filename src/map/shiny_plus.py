"""刷闪+（实验性）：基于地面导航网格与 A* 寻路的选怪划区、自动分段与航线生成引擎。"""
from __future__ import annotations

import base64
import heapq
import math
import uuid
from pathlib import Path
from typing import Any

import cv2
import numpy as np

from src.map.nav_astar import NavAStarGraph, get_nav_astar
from src.map.terrain import _MAP_SCENE_IDS, _find_nav_dir, load_apnav_pack

_REPO_ROOT = Path(__file__).resolve().parents[2]


def _candidate_roots(root: Path) -> list[Path]:
    roots: list[Path] = []
    for p in (root, _REPO_ROOT):
        try:
            rp = Path(p).resolve()
        except Exception:
            rp = Path(p)
        if rp not in roots:
            roots.append(rp)
    return roots


def _load_nav(root: Path, map_id: str) -> NavAStarGraph | None:
    for r in _candidate_roots(root):
        nav = get_nav_astar(r, map_id)
        if nav is not None:
            return nav
    return None


def list_navmesh_maps(root: Path) -> list[str]:
    """返回当前环境中实际拥有可用导航网格模型（.apnav 或 nav_mesh_*.npz）的地图 ID 列表。"""
    found: list[str] = []
    roots = _candidate_roots(root)
    for mid, sid in _MAP_SCENE_IDS.items():
        has_mesh = False
        for r in roots:
            if load_apnav_pack(r, sid) is not None:
                has_mesh = True
                break
            if _find_nav_dir(r, f'nav_mesh_{sid}.npz') is not None:
                has_mesh = True
                break
        if has_mesh:
            found.append(mid)
    return found


def _nav_bounds_map(nav: NavAStarGraph) -> dict[str, float]:
    x0, y0 = nav.rc_to_map(0, 0)
    x1, y1 = nav.rc_to_map(nav.gw - 1, nav.gw - 1)
    return {
        'min_x': round(min(x0, x1), 2),
        'max_x': round(max(x0, x1), 2),
        'min_y': round(min(y0, y1), 2),
        'max_y': round(max(y0, y1), 2),
    }


def _render_nav_mask_png(nav: NavAStarGraph, max_dim: int = 256) -> str:
    """将地面导航网格渲染为紧凑的透明底 PNG（Base64），供前端 2D 画布叠加预览。"""
    gw = nav.gw
    rgba = np.zeros((gw, gw, 4), dtype=np.uint8)
    # 不可走区域（建筑/悬崖/障碍）：暗红灰半透明
    blocked = (nav.tag_grid == 255)
    water = (nav.tag_grid == 1)
    road = (nav.tag_grid == 4)
    walk = (nav.tag_grid == 0)
    rgba[walk] = (52, 211, 153, 55)     # 柔和翠绿：可走地面
    rgba[road] = (110, 231, 183, 85)    # 亮翠绿：道路
    rgba[water] = (56, 189, 248, 95)    # 浅蓝：水域
    rgba[blocked] = (239, 68, 68, 80)   # 暗红：建筑/悬崖不可走
    # map_y = oz - wz * scale，rc=(row, col) 中 row=0 是 zmin（map_y 最大），
    # 与 SVG y 向下增大时需按 map_y 方向对齐：在 SVG 中 top=min_y, bottom=max_y，
    # 而 row=0 对应 max_y（底部），row=gw-1 对应 min_y（顶部），因此垂直翻转一次。
    rgba = np.flipud(rgba)
    if gw > max_dim:
        rgba = cv2.resize(rgba, (max_dim, max_dim), interpolation=cv2.INTER_NEAREST)
    # cv2.imencode 期望 BGRA
    bgra = cv2.cvtColor(rgba, cv2.COLOR_RGBA2BGRA)
    ok, buf = cv2.imencode('.png', bgra)
    if not ok:
        return ''
    return 'data:image/png;base64,' + base64.b64encode(buf.tobytes()).decode('ascii')


def _snap_to_passable(nav: NavAStarGraph, mx: float, my: float, max_r_cells: int = 6, min_wall_m: float = 1.4) -> tuple[int, int] | None:
    r0, c0 = nav.map_to_rc(mx, my)
    gw = nav.gw
    if not (0 <= r0 < gw and 0 <= c0 < gw):
        return None
    min_wall_cells = min_wall_m / nav.cell
    if nav.passable[r0, c0] and float(nav.wall_dist[r0, c0]) >= min_wall_cells:
        return (r0, c0)
    best: tuple[float, int, int] | None = None
    best_fallback: tuple[float, int, int] | None = None
    for dr in range(-max_r_cells, max_r_cells + 1):
        rr = r0 + dr
        if rr < 0 or rr >= gw:
            continue
        for dc in range(-max_r_cells, max_r_cells + 1):
            cc = c0 + dc
            if cc < 0 or cc >= gw or not nav.passable[rr, cc]:
                continue
            d2 = float(dr * dr + dc * dc)
            if float(nav.wall_dist[rr, cc]) >= min_wall_cells:
                if best is None or d2 < best[0]:
                    best = (d2, rr, cc)
            else:
                if best_fallback is None or d2 < best_fallback[0]:
                    best_fallback = (d2, rr, cc)
    pick = best or best_fallback
    return (pick[1], pick[2]) if pick is not None else None


def get_shiny_plus_catalog(vd: Any, root: Path, map_id: str) -> dict[str, Any]:
    """返回指定地图在导航网格覆盖范围内的奇波刷新点、物种目录、传送点与网格预览。"""
    nav = _load_nav(root, map_id)
    if nav is None:
        return {
            'ok': True,
            'available': False,
            'map_id': map_id,
            'species': [],
            'spawns': [],
            'teleports': [],
        }

    bounds = _nav_bounds_map(nav)
    payload = vd.map_payload()
    map_obj = next((m for m in payload.get('maps', []) if m.get('id') == map_id), None)
    if map_obj is None:
        return {'ok': False, 'error': f'未找到地图 {map_id}'}

    spawns_in_nav: list[dict[str, Any]] = []
    species_map: dict[str, dict[str, Any]] = {}
    for sp in map_obj.get('spawns') or []:
        x = sp.get('x')
        y = sp.get('y')
        if not isinstance(x, (int, float)) or not isinstance(y, (int, float)):
            continue
        fx, fy = float(x), float(y)
        if not nav.in_bounds_map(fx, fy):
            continue
        # 优先从 habitat.species 读取真实奇波物种（剔除非奇波采集/杂项点）
        hab = sp.get('habitat') if isinstance(sp.get('habitat'), dict) else None
        hab_species = [
            str(s.get('name') or '').strip()
            for s in (hab.get('species') or [])
            if isinstance(s, dict) and str(s.get('name') or '').strip()
        ] if hab else []
        if not hab_species:
            title_name = str(sp.get('title') or '').strip()
            raw_name = str(sp.get('name') or '').strip()
            if title_name and not title_name.startswith('未知种类'):
                hab_species = [title_name]
            elif raw_name and not raw_name.startswith('未知种类'):
                hab_species = [raw_name]
            else:
                continue
        snapped = _snap_to_passable(nav, fx, fy, max_r_cells=5)
        if snapped is None:
            continue
        pid = str(sp.get('point_id') or f"{sp.get('markType', '')}:{sp.get('id', '')}")
        primary_name = hab_species[0]
        display_name = ' / '.join(dict.fromkeys(hab_species))
        category = str(sp.get('category') or '')
        sx, sy = nav.rc_to_map(snapped[0], snapped[1])
        item = {
            'point_id': pid,
            'name': display_name,
            'primary_name': primary_name,
            'species_names': list(dict.fromkeys(hab_species)),
            'category': category,
            'x': round(fx, 2),
            'y': round(fy, 2),
            'nav_x': round(sx, 2),
            'nav_y': round(sy, 2),
        }
        spawns_in_nav.append(item)
        for sname in dict.fromkeys(hab_species):
            grp = species_map.get(sname)
            if grp is None:
                grp = {'name': sname, 'category': category, 'count': 0, 'spawn_ids': []}
                species_map[sname] = grp
            grp['count'] += 1
            grp['spawn_ids'].append(pid)

    species_list = sorted(species_map.values(), key=lambda g: (-g['count'], g['name']))
    teleports = [
        {
            'name': str(tp.get('name') or '传送点'),
            'x': float(tp['x']),
            'y': float(tp['y']),
            'in_nav': bool(nav.in_bounds_map(float(tp['x']), float(tp['y']))),
        }
        for tp in (map_obj.get('teleports') or [])
        if isinstance(tp.get('x'), (int, float)) and isinstance(tp.get('y'), (int, float))
    ]
    return {
        'ok': True,
        'available': True,
        'map_id': map_id,
        'map_name': str(map_obj.get('name') or map_id),
        'units_per_meter': float(map_obj.get('units_per_meter') or nav.scale or 3.2768),
        'nav_bounds': bounds,
        'nav_grid_size': nav.gw,
        'nav_cell_m': nav.cell,
        'nav_mask_png': _render_nav_mask_png(nav),
        'species': species_list,
        'spawns': spawns_in_nav,
        'teleports': teleports,
    }


def _flood_activity_polygon(
    nav: NavAStarGraph,
    anchors_rc: list[tuple[int, int]],
    radius_m: float,
    min_wall_m: float = 1.2,
) -> tuple[list[list[float]], float]:
    """从多个刷新点锚点沿可走地面做多源 Dijkstra 扩散，提取避开建筑/悬崖/水域的活动区多边形。"""
    gw = nav.gw
    cell = nav.cell
    min_wall_cells = min_wall_m / cell
    dist = np.full((gw, gw), np.inf, dtype=np.float32)
    pq: list[tuple[float, int, int]] = []
    for r, c in anchors_rc:
        if 0 <= r < gw and 0 <= c < gw and nav.passable[r, c]:
            dist[r, c] = 0.0
            heapq.heappush(pq, (0.0, r, c))

    nbrs = (
        (-1, 0, cell), (1, 0, cell), (0, -1, cell), (0, 1, cell),
        (-1, -1, cell * 1.4142), (-1, 1, cell * 1.4142),
        (1, -1, cell * 1.4142), (1, 1, cell * 1.4142),
    )
    while pq:
        d, r, c = heapq.heappop(pq)
        if d > dist[r, c] + 1e-4 or d >= radius_m:
            continue
        for dr, dc, step in nbrs:
            nr, nc = r + dr, c + dc
            if nr < 0 or nr >= gw or nc < 0 or nc >= gw:
                continue
            if not nav.passable[nr, nc]:
                continue
            if float(nav.wall_dist[nr, nc]) < min_wall_cells and d > cell * 2.0:
                continue
            nd = d + step
            if nd <= radius_m and nd < dist[nr, nc]:
                dist[nr, nc] = nd
                heapq.heappush(pq, (nd, nr, nc))

    mask = (dist <= radius_m).astype(np.uint8)
    area_m2 = float(mask.sum()) * (cell * cell)
    if mask.sum() == 0:
        return [], 0.0

    # 轻度闭运算消除 1-cell 锯齿，再提取最大外轮廓
    kernel = np.ones((3, 3), np.uint8)
    smooth = cv2.morphologyEx(mask, cv2.MORPH_CLOSE, kernel)
    contours, _ = cv2.findContours(smooth, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
    if not contours:
        return [], area_m2
    largest = max(contours, key=cv2.contourArea)
    approx = cv2.approxPolyDP(largest, 1.2, True)
    poly: list[list[float]] = []
    for pt in approx.reshape(-1, 2):
        col, row = int(pt[0]), int(pt[1])
        mx, my = nav.rc_to_map(row, col)
        poly.append([round(mx, 2), round(my, 2)])
    return poly, round(area_m2, 1)


def _pairwise_ground_distances(
    nav: NavAStarGraph,
    spawns: list[dict[str, Any]],
    search_cap_m: float,
) -> list[list[float]]:
    """对每个选中刷新点做一次有界单源 Dijkstra（O(N) 而非 O(N^2) A*），批量求出两两真实地面距离。"""
    n = len(spawns)
    INF = 1e9
    dist_mat = [[0.0 if i == j else INF for j in range(n)] for i in range(n)]
    if n <= 1:
        return dist_mat

    gw = nav.gw
    cell = nav.cell
    passable = nav.passable
    rcs = [nav.map_to_rc(s['nav_x'], s['nav_y']) for s in spawns]
    rc_to_idxs: dict[tuple[int, int], list[int]] = {}
    for idx, rc in enumerate(rcs):
        rc_to_idxs.setdefault(rc, []).append(idx)

    nbrs = (
        (-1, 0, cell), (1, 0, cell), (0, -1, cell), (0, 1, cell),
        (-1, -1, cell * 1.4142), (-1, 1, cell * 1.4142),
        (1, -1, cell * 1.4142), (1, 1, cell * 1.4142),
    )

    for i in range(n):
        r0, c0 = rcs[i]
        if not (0 <= r0 < gw and 0 <= c0 < gw and passable[r0, c0]):
            continue
        # 只需要找还没填满且索引 > i 的目标
        remaining = {j for j in range(i + 1, n)}
        if not remaining:
            continue
        g = np.full((gw, gw), np.inf, dtype=np.float32)
        g[r0, c0] = 0.0
        pq: list[tuple[float, int, int]] = [(0.0, r0, c0)]
        while pq and remaining:
            d, r, c = heapq.heappop(pq)
            if d > g[r, c] + 1e-4 or d > search_cap_m:
                continue
            hits = rc_to_idxs.get((r, c))
            if hits:
                for j in hits:
                    if j in remaining:
                        dist_mat[i][j] = dist_mat[j][i] = float(d)
                        remaining.discard(j)
                if not remaining:
                    break
            for dr, dc, step in nbrs:
                nr, nc = r + dr, c + dc
                if 0 <= nr < gw and 0 <= nc < gw and passable[nr, nc]:
                    nd = d + step
                    if nd <= search_cap_m and nd < g[nr, nc]:
                        g[nr, nc] = nd
                        heapq.heappush(pq, (nd, nr, nc))
    return dist_mat


def _cluster_spawns(
    nav: NavAStarGraph,
    spawns: list[dict[str, Any]],
    max_seg_dist_m: float,
    max_segments: int,
) -> tuple[list[list[int]], list[list[float]]]:
    """按 A* 真实地面距离将所选刷新点聚类/自动拆分为 1..max_segments 段。"""
    n = len(spawns)
    INF = 1e9
    search_cap = max(max_seg_dist_m * 2.5, 240.0)
    dist_mat = _pairwise_ground_distances(nav, spawns, search_cap)

    if n <= 1 or max_segments <= 1:
        return [list(range(n))], dist_mat

    # 1) 先按阈值做连通分量（A* 距离 <= max_seg_dist_m 视为同组）
    parent = list(range(n))

    def find(x: int) -> int:
        while parent[x] != x:
            parent[x] = parent[parent[x]]
            x = parent[x]
        return x

    for i in range(n):
        for j in range(i + 1, n):
            if dist_mat[i][j] <= max_seg_dist_m:
                ri, rj = find(i), find(j)
                if ri != rj:
                    parent[ri] = rj

    groups_dict: dict[int, list[int]] = {}
    for i in range(n):
        groups_dict.setdefault(find(i), []).append(i)
    clusters = list(groups_dict.values())

    # 2) 若只有 1 个大连通分量但直径超过阈值，且允许拆分，则按最远两极 2-medoids 拆分为 2 段
    if len(clusters) == 1 and max_segments >= 2 and n >= 2:
        best_pair = (0, 1)
        best_d = -1.0
        for i in range(n):
            for j in range(i + 1, n):
                d = dist_mat[i][j]
                if d < INF and d > best_d:
                    best_d = d
                    best_pair = (i, j)
        if best_d > max_seg_dist_m:
            a, b = best_pair
            g1, g2 = [], []
            for i in range(n):
                if dist_mat[i][a] <= dist_mat[i][b]:
                    g1.append(i)
                else:
                    g2.append(i)
            if g1 and g2:
                clusters = [g1, g2]

    # 3) 若连通分量数超过 max_segments，合并距离最近的两组（优先按 A* 距离，其次欧氏距离）
    while len(clusters) > max_segments:
        best_merge = (0, 1)
        best_score = (INF, INF)
        for a in range(len(clusters)):
            for b in range(a + 1, len(clusters)):
                min_astar = min(dist_mat[i][j] for i in clusters[a] for j in clusters[b])
                min_euc = min(
                    math.hypot(spawns[i]['nav_x'] - spawns[j]['nav_x'], spawns[i]['nav_y'] - spawns[j]['nav_y'])
                    for i in clusters[a] for j in clusters[b]
                )
                score = (min_astar, min_euc)
                if score < best_score:
                    best_score = score
                    best_merge = (a, b)
        a, b = best_merge
        clusters[a] = clusters[a] + clusters[b]
        clusters.pop(b)

    clusters.sort(key=lambda g: -len(g))
    return clusters, dist_mat


def _order_tsp(indices: list[int], dist_mat: list[list[float]], start_idx: int) -> list[int]:
    if len(indices) <= 2:
        return [start_idx] + [i for i in indices if i != start_idx]
    rem = set(indices)
    rem.discard(start_idx)
    order = [start_idx]
    while rem:
        cur = order[-1]
        nxt = min(rem, key=lambda j: dist_mat[cur][j])
        order.append(nxt)
        rem.remove(nxt)
    # 轻量 2-opt
    improved = True
    while improved and len(order) >= 4:
        improved = False
        for i in range(1, len(order) - 2):
            for j in range(i + 1, len(order) - 1):
                d_old = dist_mat[order[i - 1]][order[i]] + dist_mat[order[j]][order[j + 1]]
                d_new = dist_mat[order[i - 1]][order[j]] + dist_mat[order[i]][order[j + 1]]
                if d_new + 1e-3 < d_old:
                    order[i:j + 1] = reversed(order[i:j + 1])
                    improved = True
    return order


def _build_combat_profile(
    combat_preset: str,
    ranged_char: int,
    radius_m: float,
    loop_mode: str,
    loop_value: int,
    target_name: str,
) -> dict[str, Any]:
    rc = max(1, min(3, int(ranged_char or 1)))
    preset = str(combat_preset or 'single_basic').strip().lower()
    if preset == 'smart_mash':
        return {
            'purpose': 'shiny',
            'loop_mode': loop_mode,
            'loop_value': loop_value,
            'roam_shape': 'zone',
            'fence_radius_m': round(radius_m, 1),
            'actions': [str(rc), 'e', 'lmb', 'lmb', 'lmb', 'wait05'],
            'target_name': target_name,
            'refresh_interval_s': 15.0,
            'refresh_keys': ['1', '2', '3'],
            'suspected_action': 'pause',
            'auto_ult_switch': False,
            'low_hp_switch': False,
            'auto_f_break': True,
            'ranged_pull_char': rc,
            'ranged_pull_next_char': 0,
            'smart_mash': True,
            'smart_mash_chars': ['1', '2', '3'],
            'smart_mash_main_char': rc,
            'smart_mash_main_s': 24.0,
            'smart_mash_sub_s': 6.0,
            'rotation_name': '刷闪+ 智能连招',
            'use_astar': True,
        }
    if preset == 'basic_e':
        return {
            'purpose': 'shiny',
            'loop_mode': loop_mode,
            'loop_value': loop_value,
            'roam_shape': 'zone',
            'fence_radius_m': round(radius_m, 1),
            'actions': [str(rc), 'e', 'lmb', 'lmb', 'lmb', 'lmb', 'wait05'],
            'target_name': target_name,
            'refresh_interval_s': 15.0,
            'refresh_keys': [str(rc)],
            'suspected_action': 'pause',
            'auto_ult_switch': False,
            'low_hp_switch': False,
            'auto_f_break': True,
            'ranged_pull_char': rc,
            'ranged_pull_next_char': 0,
            'smart_mash': False,
            'rotation_name': f'刷闪+ 单角色E+平A({rc}号位)',
            'use_astar': True,
        }
    # 默认：单角色纯平A（不切人输出，远程拉怪同角色）
    return {
        'purpose': 'shiny',
        'loop_mode': loop_mode,
        'loop_value': loop_value,
        'roam_shape': 'zone',
        'fence_radius_m': round(radius_m, 1),
        'actions': [str(rc), 'lmb', 'lmb', 'lmb', 'lmb', 'wait05'],
        'target_name': target_name,
        'refresh_interval_s': 15.0,
        'refresh_keys': [str(rc)],
        'suspected_action': 'pause',
        'auto_ult_switch': False,
        'low_hp_switch': False,
        'auto_f_break': True,
        'ranged_pull_char': rc,
        'ranged_pull_next_char': 0,
        'smart_mash': False,
        'rotation_name': f'刷闪+ 单角色纯平A({rc}号位)',
        'use_astar': True,
    }


def plan_shiny_plus(
    vd: Any,
    root: Path,
    map_id: str,
    *,
    spawn_ids: list[str] | None = None,
    species: list[str] | None = None,
    radius_m: float = 26.0,
    max_seg_dist_m: float = 110.0,
    max_segments: int = 2,
    combat_preset: str = 'single_basic',
    ranged_char: int = 1,
    loop_mode: str = 'infinite',
    loop_value: int = 10,
    route_prefix: str = '',
) -> dict[str, Any]:
    """根据用户勾选的奇波/刷新点，在导航网格内生成活动区、自动分段与可直接保存的刷闪+航线。"""
    cat = get_shiny_plus_catalog(vd, root, map_id)
    if not cat.get('ok'):
        return cat
    if not cat.get('available'):
        return {'ok': False, 'error': f'地图 {map_id} 暂无可用的导航网格模型'}

    nav = _load_nav(root, map_id)
    assert nav is not None

    want_ids = set(str(x) for x in (spawn_ids or []) if x)
    want_species = set(str(x).strip() for x in (species or []) if str(x).strip())
    selected = [
        sp for sp in cat['spawns']
        if (sp['point_id'] in want_ids)
        or any(sn in want_species for sn in (sp.get('species_names') or [sp['name']]))
    ]
    if not selected:
        return {'ok': False, 'error': '请至少选择 1 个位于导航网格覆盖范围内的奇波或刷新点'}

    radius_m = max(10.0, min(60.0, float(radius_m)))
    max_seg_dist_m = max(40.0, min(400.0, float(max_seg_dist_m)))
    max_segments = max(1, min(4, int(max_segments)))
    if loop_mode not in ('once', 'rounds', 'minutes', 'infinite'):
        loop_mode = 'infinite'
    loop_value = max(1, min(999, int(loop_value or 10)))

    clusters, dist_mat = _cluster_spawns(nav, selected, max_seg_dist_m, max_segments)
    teleports = cat['teleports']
    upm = float(cat.get('units_per_meter') or nav.scale or 3.2768)

    segments: list[dict[str, Any]] = []
    for seg_i, idxs in enumerate(clusters):
        seg_spawns = [selected[k] for k in idxs]
        cx = sum(s['nav_x'] for s in seg_spawns) / len(seg_spawns)
        cy = sum(s['nav_y'] for s in seg_spawns) / len(seg_spawns)

        # 选择最近传送点（优先考虑在网格内且 A* 可达最近的 TP，否则欧氏最近）
        chosen_tp: dict[str, Any] | None = None
        if teleports:
            def _tp_cost(tp: dict[str, Any]) -> tuple[int, float]:
                euc_m = math.hypot(tp['x'] - cx, tp['y'] - cy) / upm
                if tp.get('in_nav'):
                    ad = nav.nav_path_distance_m((tp['x'], tp['y']), (seg_spawns[0]['nav_x'], seg_spawns[0]['nav_y']), max_m=650.0)
                    if ad is not None:
                        return (0, float(ad))
                return (1, euc_m)
            chosen_tp = min(teleports, key=_tp_cost)

        # 确定巡逻顺序（从离 TP 最近的刷新点起步）
        if chosen_tp is not None:
            start_idx = min(
                idxs,
                key=lambda k: math.hypot(selected[k]['nav_x'] - chosen_tp['x'], selected[k]['nav_y'] - chosen_tp['y']),
            )
        else:
            start_idx = idxs[0]
        ordered = _order_tsp(idxs, dist_mat, start_idx)

        # 生成 A* 地面巡逻路径（包含 TP 到首站 + 各站之间）
        astar_path: list[list[float]] = []
        total_path_m = 0.0
        leg_pairs: list[tuple[tuple[float, float], tuple[float, float], float | None]] = []
        if chosen_tp is not None and ordered:
            p_tp = (chosen_tp['x'], chosen_tp['y'])
            p_first = (selected[ordered[0]]['nav_x'], selected[ordered[0]]['nav_y'])
            leg_pairs.append((p_tp, p_first, None))
        for a_i, b_i in zip(ordered, ordered[1:]):
            pa = (selected[a_i]['nav_x'], selected[a_i]['nav_y'])
            pb = (selected[b_i]['nav_x'], selected[b_i]['nav_y'])
            d_ab = dist_mat[a_i][b_i]
            leg_pairs.append((pa, pb, d_ab if d_ab < 1e8 else None))
        for pa, pb, d_ab in leg_pairs:
            pts = nav.find_ground_path(pa, pb, max_seg_m=14.0) or [pa, pb]
            for pt in pts:
                if not astar_path or math.hypot(pt[0] - astar_path[-1][0], pt[1] - astar_path[-1][1]) > 1.0:
                    astar_path.append([round(pt[0], 2), round(pt[1], 2)])
            total_path_m += d_ab if d_ab is not None else math.hypot(pa[0] - pb[0], pa[1] - pb[1]) / upm

        if not astar_path:
            p0 = selected[ordered[0]]
            astar_path = [[p0['nav_x'], p0['nav_y']]]

        # 活动区多边形（多源地面可走扩散）
        anchors_rc = [nav.map_to_rc(selected[k]['nav_x'], selected[k]['nav_y']) for k in ordered]
        poly, area_m2 = _flood_activity_polygon(nav, anchors_rc, radius_m=radius_m)

        species_names = sorted({selected[k]['name'] for k in ordered})
        species_label = '、'.join(species_names[:3]) + (f'等{len(species_names)}种' if len(species_names) > 3 else '')
        base_title = (route_prefix.strip() or f'刷闪+ {species_label}')
        seg_name = f'{base_title} - 段{seg_i + 1}' if len(clusters) > 1 else base_title

        # 构建可直接保存的 APAP 航线对象（TP 点为 #1，后续为 A* 围栏站点）
        waypoints: list[dict[str, Any]] = []
        if chosen_tp is not None:
            waypoints.append({
                'id': f'wp-tp-{seg_i + 1}',
                'x': chosen_tp['x'],
                'y': chosen_tp['y'],
                'name': f"TP · {chosen_tp['name']}",
                'must_reach': False,
                'ground_arrival': False,
                'departure_ref': {
                    'map_id': map_id,
                    'kind': 'teleport',
                    'x': chosen_tp['x'],
                    'y': chosen_tp['y'],
                },
            })
        for rank, k in enumerate(ordered, start=1):
            sp = selected[k]
            waypoints.append({
                'id': f'wp-z-{seg_i + 1}-{rank}',
                'x': sp['nav_x'],
                'y': sp['nav_y'],
                'name': f"{sp['name']}#{rank}",
                'must_reach': True,
                'ground_arrival': True,
                'farm_seconds': 35.0,
                'farm_fence_radius_m': round(radius_m, 1),
                'farm_idle_leave_s': 6.0,
            })

        route_id = f'shiny_plus_{map_id}_{uuid.uuid4().hex[:8]}'
        route_payload = {
            'id': route_id,
            'name': seg_name,
            'folder': '刷闪+',
            'waypoints': waypoints,
            'farm_profile': _build_combat_profile(
                combat_preset=combat_preset,
                ranged_char=ranged_char,
                radius_m=radius_m,
                loop_mode=loop_mode,
                loop_value=loop_value,
                target_name=species_label,
            ),
        }

        segments.append({
            'index': seg_i + 1,
            'name': seg_name,
            'species': species_names,
            'spawn_count': len(ordered),
            'spawns': [selected[k] for k in ordered],
            'teleport': chosen_tp,
            'activity_polygon': poly,
            'walkable_area_m2': area_m2,
            'astar_path': astar_path,
            'path_length_m': round(total_path_m, 1),
            'route_payload': route_payload,
        })

    return {
        'ok': True,
        'map_id': map_id,
        'selected_count': len(selected),
        'segment_count': len(segments),
        'auto_split': len(segments) > 1,
        'segments': segments,
    }
