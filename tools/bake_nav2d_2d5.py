"""Refine 2D 5-state navigation bitmaps (nav2d_<map>.png) with true 3D NavMesh cliff seams.

Problem:
  Original 2D nav bitmaps flatten all 3D Recast NavMesh Y-layers into a 2D footprint,
  causing vertical cliffs / sheer drops (3m~30m height discontinuities) to appear as
  flat walkable ground (state=3). Characters then walk straight off ledges or repeatedly
  slam into unclimbable rock walls during 2D A* navigation.

Method:
  1. Barycentrically rasterize the 3D NavMesh (nav_mesh_<sid>.npz) onto the exact 1m
     nav2d grid using upper-surface height h_high[r, c] (so smooth slopes stay smooth
     with dh < 0.8m/m and underground caves do not create false holes on surface plateaus).
  2. Compute 4-neighbor 1m vertical height jump dh[r, c] = max(|h(r,c) - h(nbr)|).
  3. On state==3 (ground) pixels only (preserving 4=road, 1=water, existing 0/2):
       - dh >= cliff_m (default 3.2m) -> 0 (unwalkable cliff seam)
       - ledge_m <= dh < cliff_m (default 1.8m..3.2m) -> 2 (climb_ledge)
  4. Back up the original nav2d PNG once (*.bak_orig.png) before overwriting.
"""

from __future__ import annotations

import argparse
import json
import shutil
import time
from pathlib import Path

import cv2
import numpy as np


def rasterize_upper_height_1m(
    vertices: np.ndarray,
    triangles: np.ndarray,
    *,
    xmin: float,
    zmin: float,
    cell_m: float,
    gw: int,
    gh: int,
) -> np.ndarray:
    """Barycentrically rasterize upper-surface height Y onto (gh, gw) 1m grid."""
    h_hi = np.full((gh, gw), -np.inf, dtype=np.float32)

    v0 = vertices[triangles[:, 0]]
    v1 = vertices[triangles[:, 1]]
    v2 = vertices[triangles[:, 2]]

    x0, y0, z0 = v0[:, 0], v0[:, 1], v0[:, 2]
    x1, y1, z1 = v1[:, 0], v1[:, 1], v1[:, 2]
    x2, y2, z2 = v2[:, 0], v2[:, 1], v2[:, 2]

    den = (z1 - z2) * (x0 - x2) + (x2 - x1) * (z0 - z2)
    valid = np.abs(den) > 1e-6

    c_lo = np.maximum(0, np.floor((np.minimum(np.minimum(x0, x1), x2) - xmin) / cell_m).astype(np.int32))
    c_hi = np.minimum(gw - 1, np.ceil((np.maximum(np.maximum(x0, x1), x2) - xmin) / cell_m).astype(np.int32))
    r_lo = np.maximum(0, np.floor((np.minimum(np.minimum(z0, z1), z2) - zmin) / cell_m).astype(np.int32))
    r_hi = np.minimum(gh - 1, np.ceil((np.maximum(np.maximum(z0, z1), z2) - zmin) / cell_m).astype(np.int32))

    valid &= (c_lo <= c_hi) & (r_lo <= r_hi)
    idxs = np.nonzero(valid)[0]

    # Fast vectorized pass for 1x1 bbox triangles (common in dense Recast meshes)
    is_1x1 = (c_lo[idxs] == c_hi[idxs]) & (r_lo[idxs] == r_hi[idxs])
    idx_1 = idxs[is_1x1]
    if len(idx_1) > 0:
        rr1 = r_lo[idx_1]
        cc1 = c_lo[idx_1]
        px1 = xmin + cc1 * cell_m
        pz1 = zmin + rr1 * cell_m
        d1 = den[idx_1]
        w0 = ((z1[idx_1] - z2[idx_1]) * (px1 - x2[idx_1]) + (x2[idx_1] - x1[idx_1]) * (pz1 - z2[idx_1])) / d1
        w1 = ((z2[idx_1] - z0[idx_1]) * (px1 - x2[idx_1]) + (x0[idx_1] - x2[idx_1]) * (pz1 - z2[idx_1])) / d1
        w2 = 1.0 - w0 - w1
        ok = (w0 >= -1e-3) & (w1 >= -1e-3) & (w2 >= -1e-3)
        if np.any(ok):
            py1 = (w0[ok] * y0[idx_1[ok]] + w1[ok] * y1[idx_1[ok]] + w2[ok] * y2[idx_1[ok]]).astype(np.float32)
            np.maximum.at(h_hi, (rr1[ok], cc1[ok]), py1)

    # Loop over multi-cell triangles
    idx_m = idxs[~is_1x1]
    for i in idx_m:
        clo = int(c_lo[i])
        chi = int(c_hi[i])
        rlo = int(r_lo[i])
        rhi = int(r_hi[i])
        di = float(den[i])
        ax, ay, az = float(x0[i]), float(y0[i]), float(z0[i])
        bx, by, bz = float(x1[i]), float(y1[i]), float(z1[i])
        cx, cy, cz = float(x2[i]), float(y2[i]), float(z2[i])

        px = xmin + np.arange(clo, chi + 1, dtype=np.float32) * cell_m
        pz = zmin + np.arange(rlo, rhi + 1, dtype=np.float32) * cell_m
        # Broadcast (nr, 1) and (1, nc)
        dx = px[None, :] - cx
        dz = pz[:, None] - cz
        w0 = ((bz - cz) * dx + (cx - bx) * dz) / di
        w1 = ((cz - az) * dx + (ax - cx) * dz) / di
        w2 = 1.0 - w0 - w1
        inside = (w0 >= -1e-3) & (w1 >= -1e-3) & (w2 >= -1e-3)
        if not np.any(inside):
            continue
        py = w0 * ay + w1 * by + w2 * cy
        sub = h_hi[rlo:rhi + 1, clo:chi + 1]
        h_hi[rlo:rhi + 1, clo:chi + 1] = np.where(inside & (py > sub), py, sub)

    return np.where(np.isfinite(h_hi), h_hi, np.nan).astype(np.float32)


def compute_cliff_dh(h: np.ndarray) -> np.ndarray:
    """Compute 4-neighbor max vertical height discontinuity (meters)."""
    dh = np.zeros_like(h, dtype=np.float32)
    valid = np.isfinite(h)
    # Up / Down
    d_ud = np.abs(h[1:, :] - h[:-1, :])
    m_ud = valid[1:, :] & valid[:-1, :]
    d_ud = np.where(m_ud, d_ud, 0.0)
    dh[1:, :] = np.maximum(dh[1:, :], d_ud)
    dh[:-1, :] = np.maximum(dh[:-1, :], d_ud)
    # Left / Right
    d_lr = np.abs(h[:, 1:] - h[:, :-1])
    m_lr = valid[:, 1:] & valid[:, :-1]
    d_lr = np.where(m_lr, d_lr, 0.0)
    dh[:, 1:] = np.maximum(dh[:, 1:], d_lr)
    dh[:, :-1] = np.maximum(dh[:, :-1], d_lr)
    return dh


def refine_nav2d(
    data_dir: Path,
    map_id: str,
    sid: int,
    *,
    cliff_m: float = 3.2,
    ledge_m: float = 1.8,
    dry_run: bool = False,
) -> dict:
    nav2d_png = data_dir / "assets" / "map" / "nav_2d" / f"nav2d_{map_id}.png"
    nav2d_json = data_dir / "assets" / "map" / "nav_2d" / f"nav2d_{map_id}.json"
    bak_png = data_dir / "assets" / "map" / "nav_2d" / f"nav2d_{map_id}.bak_orig.png"
    mesh_npz = data_dir / "assets" / "map" / "nav_exp" / f"nav_mesh_{sid}.npz"

    if not nav2d_png.exists() or not nav2d_json.exists():
        raise FileNotFoundError(f"Missing nav2d files for {map_id}: {nav2d_png}")
    if not mesh_npz.exists():
        raise FileNotFoundError(f"Missing 3D nav mesh: {mesh_npz}")

    meta = json.loads(nav2d_json.read_text(encoding="utf-8"))
    gw = int(meta["gw"])
    gh = int(meta["gh"])
    cell_m = float(meta["cell_m"])
    xmin = float(meta["xmin"])
    zmin = float(meta["zmin"])

    # Always read from original backup if it already exists so re-runs are idempotent
    src_png = bak_png if bak_png.exists() else nav2d_png
    grid = cv2.imread(str(src_png), cv2.IMREAD_GRAYSCALE)
    if grid is None or grid.shape != (gh, gw):
        raise RuntimeError(f"Invalid nav2d PNG {src_png}: shape={None if grid is None else grid.shape}")

    t0 = time.perf_counter()
    npz = np.load(str(mesh_npz))
    vertices = np.asarray(npz["vertices"], dtype=np.float32)
    triangles = np.asarray(npz["triangles"], dtype=np.int32)
    h_hi = rasterize_upper_height_1m(
        vertices, triangles, xmin=xmin, zmin=zmin, cell_m=cell_m, gw=gw, gh=gh,
    )
    dh = compute_cliff_dh(h_hi)
    elapsed = time.perf_counter() - t0

    orig_ground = int((grid == 3).sum())
    new_grid = grid.copy()
    cliff_mask = (grid == 3) & (dh >= cliff_m)
    ledge_mask = (grid == 3) & (dh >= ledge_m) & (dh < cliff_m)
    new_grid[cliff_mask] = 0
    new_grid[ledge_mask] = 2

    cliff_px = int(cliff_mask.sum())
    ledge_px = int(ledge_mask.sum())
    stats = {
        "map_id": map_id,
        "sid": sid,
        "elapsed_s": round(elapsed, 2),
        "orig_ground_px": orig_ground,
        "cliff_px": cliff_px,
        "cliff_pct": round(100.0 * cliff_px / max(1, orig_ground), 2),
        "ledge_px": ledge_px,
        "ledge_pct": round(100.0 * ledge_px / max(1, orig_ground), 2),
        "road_preserved_px": int((new_grid == 4).sum()),
        "water_preserved_px": int((new_grid == 1).sum()),
    }

    if not dry_run:
        if not bak_png.exists():
            shutil.copy2(str(nav2d_png), str(bak_png))
        cv2.imwrite(str(nav2d_png), new_grid)
        meta["cliff_refined"] = {
            "source_mesh": mesh_npz.name,
            "cliff_m": cliff_m,
            "ledge_m": ledge_m,
            "cliff_px": cliff_px,
            "ledge_px": ledge_px,
        }
        nav2d_json.write_text(json.dumps(meta, ensure_ascii=False, indent=2), encoding="utf-8")

    return stats


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--data-dir", default=r"D:\Code\APAP-Private\data")
    ap.add_argument("--map-id", default="sprout_valley")
    ap.add_argument("--sid", type=int, default=100)
    ap.add_argument("--cliff-m", type=float, default=3.2)
    ap.add_argument("--ledge-m", type=float, default=1.8)
    ap.add_argument("--dry-run", action="store_true")
    args = ap.parse_args()
    stats = refine_nav2d(
        Path(args.data_dir),
        args.map_id,
        args.sid,
        cliff_m=args.cliff_m,
        ledge_m=args.ledge_m,
        dry_run=args.dry_run,
    )
    print(json.dumps(stats, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
