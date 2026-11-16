"""地图底图瓦片金字塔：索引计算 / 生成 / 读取缓存。

设计要点
--------
* 不依赖界面工具包，由地图服务与生成脚本共用。
* 坐标约定与当前地图工作台一致：
  世界原点位于底图中心，Y 轴向上；``world_size=[W,H]`` 表示世界范围
  ``[-W/2, W/2] × [-H/2, H/2]``。
* 源图像素尺寸与 ``world_size`` 为 1:1（felis.png 为 8192×8192），
  因此「世界单位 → 原图像素」的换算非常直接。

目录布局::

    cache/map_tiles/<map_id>/meta.json
    cache/map_tiles/<map_id>/<z>/<tx>_<ty>.jpg

``meta.json`` 记录源图指纹（路径 / 大小 / mtime）与金字塔参数，
源图变化时生成脚本会自动重建。
"""
from __future__ import annotations

import json
import math
import os
from pathlib import Path

TILE = 256


class TileIndex:
    """瓦片金字塔索引（纯计算 + 磁盘查询）。"""

    def __init__(self, root: Path | str, map_id: str, world_size, max_z: int | None = None,
                 tile: int = TILE):
        self.root = Path(root)
        self.map_id = str(map_id)
        ws = list(world_size or [8192, 8192])
        self.W = float(ws[0]) if len(ws) > 0 else 8192.0
        self.H = float(ws[1]) if len(ws) > 1 else self.W
        self._meta = None
        self.tile = int(tile)
        # meta 里记录的 tile 优先：生成时可能用了非默认值（如 512），
        # 读取端必须按同一个 tile 算层级，否则会挑错层。
        try:
            _m = self.meta()
            if _m and int(_m.get('tile') or 0) > 0:
                self.tile = int(_m['tile'])
        except Exception:
            pass
        # 最大层级：让 tile * 2^z 恰好覆盖源图分辨率
        span = max(self.W, self.H)
        self._max_z = (int(max_z) if max_z is not None
                       else max(0, int(math.ceil(math.log2(max(span, 1) / float(self.tile))))))

    # ── 路径 ──

    @property
    def dir(self) -> Path:
        return self.root / 'cache' / 'map_tiles' / self.map_id

    @property
    def max_z(self) -> int:
        return self._max_z

    @property
    def real_max_z(self) -> int:
        """磁盘上真实存在的最高层（meta 记录值）。

        金字塔按**源图像素**而非 ``world_size`` 定层，因此实际层级可能低于
        ``max_z``；上层缺失时自动回退到本层，保证任意缩放都有底图。
        """
        m = self.meta()
        try:
            return int(m.get('max_z', self._max_z)) if m else self._max_z
        except Exception:
            return self._max_z

    @property
    def ext(self) -> str:
        """瓦片文件扩展名（由 meta 决定，默认 jpg）。"""
        m = self.meta()
        e = str(m.get('ext') or 'jpg').lstrip('.').lower()
        return e if e in ('jpg', 'png', 'webp') else 'jpg'

    def ext_for_level(self, z: int) -> str:
        """某一层的扩展名：最高（最精细）层可单独用无损格式。"""
        try:
            if int(z) >= int(self.real_max_z):
                top = (self.meta() or {}).get('top_ext')
                if top:
                    return str(top).lstrip('.').lower()
        except Exception:
            pass
        return self.ext

    def path(self, z: int, tx: int, ty: int, ext: str | None = None) -> Path:
        e = (ext or self.ext_for_level(z)).lstrip('.').lower()
        if e not in ('jpg', 'png', 'webp'):
            e = 'jpg'
        return self.dir / str(int(z)) / f'{int(tx)}_{int(ty)}.{e}'

    def meta_path(self) -> Path:
        return self.dir / 'meta.json'

    def meta(self) -> dict:
        if self._meta is None:
            try:
                self._meta = json.loads(self.meta_path().read_text(encoding='utf-8'))
            except Exception:
                self._meta = {}
        return self._meta

    def available(self) -> bool:
        """金字塔是否已生成且层级完整。"""
        m = self.meta()
        if not m:
            return False
        try:
            top = int(m.get('max_z', self._max_z))
            lo = max(0, int(m.get('min_z', 0)))
            return all((self.dir / str(z)).is_dir() for z in range(lo, top + 1))
        except Exception:
            return False

    # ── 坐标换算 ──


    def tile_count(self, z: int) -> int:
        return 2 ** int(z)

    def tile_world_rect(self, z: int, tx: int, ty: int) -> tuple[float, float, float, float]:
        """瓦片覆盖的世界矩形 (x0, y0, x1, y1)，y0 < y1。"""
        n = self.tile_count(z)
        cw, ch = self.W / n, self.H / n
        x0 = tx * cw - self.W / 2.0
        x1 = x0 + cw
        y1 = self.H / 2.0 - ty * ch          # 上边（世界 Y 更大）
        y0 = y1 - ch                          # 下边
        return x0, y0, x1, y1


    def visible(self, x0: float, y0: float, x1: float, y1: float, z: int):
        """视口世界矩形 → 可见瓦片 [(tx, ty, wx0, wy0, wx1, wy1)]。"""
        n = self.tile_count(z)
        cw, ch = self.W / n, self.H / n
        u0 = (x0 + self.W / 2.0) / cw
        u1 = (x1 + self.W / 2.0) / cw
        v0 = (self.H / 2.0 - y1) / ch       # y1 更大 → v 更小
        v1 = (self.H / 2.0 - y0) / ch
        tx0 = max(0, int(math.floor(u0)))
        tx1 = min(n - 1, int(math.floor(u1)))
        ty0 = max(0, int(math.floor(v0)))
        ty1 = min(n - 1, int(math.floor(v1)))
        out = []
        for ty in range(ty0, ty1 + 1):
            for tx in range(tx0, tx1 + 1):
                out.append((tx, ty) + self.tile_world_rect(z, tx, ty))
        return out


# ══════════════════════════════════════════════════════════════
# 生成
# ══════════════════════════════════════════════════════════════

def source_fingerprint(source: Path) -> dict:
    try:
        st = source.stat()
        return {'source': str(source), 'size': int(st.st_size), 'mtime': round(float(st.st_mtime), 3)}
    except Exception:
        return {'source': str(source), 'size': 0, 'mtime': 0}


def needs_rebuild(index: TileIndex, source: Path, ext: str = 'jpg') -> bool:
    meta = index.meta()
    if not meta:
        return True
    fp = source_fingerprint(source)
    return (meta.get('source_size') != fp['size'] or meta.get('source_mtime') != fp['mtime']
            or meta.get('max_z') != index.max_z
            or str(meta.get('ext') or 'jpg') != ext)


def build_tiles(source: Path, index: TileIndex, quality: int = 95, fmt: str = 'jpg',
                lossless: bool = False, levels: int | None = None,
                progress=None, log=None) -> dict:
    """由源图构建瓦片金字塔。

    **每一层都直接从源图重采样**，而不是「上一层 2×2 降采样」——
    逐级降采样会把重采样模糊和 JPEG 重编码损失一层层累积，
    导致适应全图时用的低层（z2）明显发糊。
    """
    import shutil

    import cv2
    import numpy as np

    from src.image.detection_assets import read_image, write_image

    log = log or (lambda *a, **k: None)
    source = Path(source)
    img = read_image(source, cv2.IMREAD_UNCHANGED)
    if img is None:
        raise RuntimeError(f'无法读取源图：{source}')
    h, w = img.shape[:2]
    log(f'源图 {w}×{h}，通道 {img.shape[2] if img.ndim > 2 else 1}')

    # 统一为 BGR（丢弃 alpha，底图不需要透明）
    if img.ndim == 2:
        img = cv2.cvtColor(img, cv2.COLOR_GRAY2BGR)
    elif img.shape[2] == 4:
        img = cv2.cvtColor(img, cv2.COLOR_BGRA2BGR)

    max_z = index.max_z
    tile = index.tile
    out_dir = index.dir

    ext = str(fmt or 'jpg').lstrip('.').lower()
    if ext == 'jpeg':
        ext = 'jpg'
    if ext not in ('jpg', 'png', 'webp'):
        ext = 'jpg'

    # 换格式时清空旧瓦片，避免两种扩展名混存
    old = (index.meta() or {}).get('ext')
    if old and str(old).lstrip('.').lower() != ext and out_dir.is_dir():
        log(f'编码格式 {old} → {ext}，清空旧瓦片')
        shutil.rmtree(out_dir, ignore_errors=True)
    out_dir.mkdir(parents=True, exist_ok=True)

    enc: list = []
    if ext == 'jpg':
        # 4:4:4 色度采样：地图有密集等高线/道路细纹理，默认 4:2:0 会把彩色边缘压糊
        enc = [int(cv2.IMWRITE_JPEG_QUALITY), int(quality)]
        try:
            enc += [int(cv2.IMWRITE_JPEG_SAMPLING_FACTOR),
                    int(cv2.IMWRITE_JPEG_SAMPLING_FACTOR_444)]
        except Exception:
            pass
    elif ext == 'png':
        enc = [int(cv2.IMWRITE_PNG_COMPRESSION), 6]
    elif ext == 'webp':
        # OpenCV: quality > 100 表示真无损
        enc = [int(cv2.IMWRITE_WEBP_QUALITY), 101 if lossless else int(quality)]
    log(f'编码：{ext}{"（无损）" if lossless and ext == "webp" else ""}')

    total = 0
    min_z = max_z - (int(levels or max_z + 1) - 1)
    if min_z < 0:
        min_z = 0
    for z in range(max_z, min_z - 1, -1):
        n = 2 ** z
        side = n * tile
        # 每层都从源图一次性重采样，不累积中间损失
        level = img if side >= max(w, h) else cv2.resize(
            img, (side, side), interpolation=cv2.INTER_AREA)
        lw, lh = level.shape[1], level.shape[0]
        sx, sy = lw / float(side), lh / float(side)
        cnt = 0
        for ty in range(n):
            for tx in range(n):
                x0 = int(round(tx * tile * sx))
                x1 = int(round((tx + 1) * tile * sx))
                y0 = int(round(ty * tile * sy))
                y1 = int(round((ty + 1) * tile * sy))
                block = level[y0:y1, x0:x1]
                if block.size == 0:
                    continue
                if block.shape[0] != tile or block.shape[1] != tile:
                    block = cv2.resize(block, (tile, tile), interpolation=cv2.INTER_AREA)
                p = index.path(z, tx, ty, ext)
                p.parent.mkdir(parents=True, exist_ok=True)
                write_image(p, block, enc)
                cnt += 1
            if progress:
                progress((max_z - z) / float(max_z + 1))
        total += cnt
        log(f'层级 {z}：{n}×{n}（{side}px，{cnt} 块）')

    fp = source_fingerprint(source)
    meta = {
        'map_id': index.map_id,
        'world_size': [index.W, index.H],
        'tile': tile,
        'max_z': max_z,
        'min_z': min_z,
        'ext': ext,
        'lossless': bool(lossless),
        'quality': int(quality),
        'source': str(source),
        'source_size': fp['size'],
        'source_mtime': fp['mtime'],
        'source_px': [w, h],
        'tiles': total,
    }
    index.meta_path().write_text(json.dumps(meta, ensure_ascii=False, indent=2), encoding='utf-8')
    index._meta = None          # 让后续 index.ext / real_max_z 读到新 meta
    return meta
