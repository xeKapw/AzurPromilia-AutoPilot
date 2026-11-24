"""界面状态判定：左上角 OCR 为唯一权威，像素签名为快速路径。

2026-10 重构（实机 201 航线巡航 8.9s 即中止）：

旧实现 ``_diagnostic_screen`` 全靠 ``fast_bigmap`` —— 三个固定单像素颜色
（右侧栏羊皮纸）。游戏 UI 一次改版（侧栏加了个 65x70 的金色高亮图标正好压住
第三个点）就让命中率从 100% 掉到 1.75%，巡航在开局定位阶段整段报废。

本模块把"是不是大地图"的权威从取色改为 **左上角 OCR 文本**：

    冒险地图  -> bigmap/adventure_map  （大地图-冒险地图，可定位可传送）
    世界地图  -> bigmap/world_map      （大地图-世界地图，选区域用）
    都没有    -> not_bigmap            （大世界角色操作界面或浮层）

依据：实机 83 帧回归（25 ground_origin + 3 teleport_arrival + 23 传送面板 +
16+14+2 世界帧）左上角判定 82/83 正确，唯一失败帧是纯黑过渡帧（均值 1.4/255）。
OCR 读作 ``冒险地图`` 的置信度恒为 0.999~1.0，世界帧左上角只有 ``Esc``。

性能：单区域 OCR 中位 22ms。逐帧循环（``loop``/``_first_fresh_frames``）
与输入 guard 无法承受每帧一次，故本模块提供两级缓存：

* 按帧对象身份缓存 —— 同一帧反复判定只算一次。
* ``ttl`` 时窗缓存（默认 0.2s）—— 地图层级切换要 0.3~0.5s 动画，
  短窗口内复用上一结论是安全的。需要精确确认的决策点传 ``force=True``。

``fast_bigmap`` 仅在没有 OCR 可用（离线单测等）时作为降级判据；它只回答
"是否在大地图"，说不出地图层级。绝不再让它主导判定——这正是事故教训。
"""
from __future__ import annotations

import time
from dataclasses import dataclass

import numpy as np

from src.map.patrol_motion import fast_bigmap

#: 左上角：地图层级标题（"冒险地图" / "世界地图"）。
TOPLEFT = (0.01, 0.01, 0.25, 0.15)
#: 顶部横幅：当前冒险地图名（"弗利斯城邦" / "新芽山谷"）。
TOP_BANNER = (0.35, 0.01, 0.65, 0.12)
#: 右下角：世界地图按钮（仅在冒险地图层级出现）。
BOTTOM_RIGHT = (0.82, 0.80, 1.00, 1.00)
#: 中部：世界地图界面的区域入口按钮。
MIDDLE = (0.30, 0.40, 0.75, 0.85)

#: 低于此置信度的 OCR 结果一律丢弃（世界帧会读出 "7"/"E"/"①" 等噪声）。
MIN_CONFIDENCE = 0.55

ADVENTURE_MAP = "adventure_map"
WORLD_MAP = "world_map"
NOT_BIGMAP = "not_bigmap"

#: 冒险地图名的通用字。OCR 只读出这些字时不足以确认是哪张地图。
#: 例：``弗利斯城邦`` 与 ``新芽山谷`` 是同级的两个冒险地图，只命中
#: ``城/邦`` 或 ``山/谷`` 无法区分二者，必须排除后才计分。
GENERIC_MAP_CHARS = frozenset("城邦山谷森林地原迹庄村落湖海荒雪洞")


@dataclass(frozen=True)
class ScreenState:
    """一帧的界面判定结果。"""

    kind: str                   # bigmap / world / unknown
    map_level: str | None       # adventure_map / world_map / None
    map_name: str               # 顶部横幅地名（可能为空）
    texts: tuple[str, ...]      # 左上角原始 OCR 文本
    source: str                 # ocr / pixel / cache / invalid

    @property
    def is_bigmap(self) -> bool:
        return self.kind == "bigmap"


def _crop(frame, region):
    h, w = frame.shape[:2]
    x, y, tx, ty = region
    x0, y0 = int(w * x), int(h * y)
    x1, y1 = int(w * tx), int(h * ty)
    if x1 <= x0 or y1 <= y0:
        return None
    return frame[y0:y1, x0:x1]


def read_texts(ocr, frame, region, *, min_confidence: float = MIN_CONFIDENCE):
    """对某区域做 OCR，返回 (文本, 置信度) 列表；任何异常都退化为空。"""
    if frame is None or ocr is None:
        return []
    crop = _crop(frame, region)
    if crop is None or crop.size == 0:
        return []
    try:
        boxes = ocr(crop)
    except Exception:
        return []
    out = []
    for box in boxes or ():
        name = str(getattr(box, "name", "") or "").strip()
        try:
            conf = float(getattr(box, "confidence", 0.0) or 0.0)
        except (TypeError, ValueError):
            conf = 0.0
        if name and conf >= min_confidence:
            out.append((name, conf))
    return out


ADVENTURE_TITLES = ('弗利斯城邦', '新芽山谷')


def read_adventure_title(ocr, frame) -> str:
    """只在屏幕顶部正中的同一行文字上判身份，不根据预选目标挑 OCR 框。"""
    crop = _crop(frame, TOP_BANNER)
    if crop is None or not crop.size:
        return ''
    h, w = frame.shape[:2]
    left, top = int(w * TOP_BANNER[0]), int(h * TOP_BANNER[1])
    pieces = []
    try:
        for b in ocr(crop) or ():
            text = ''.join(str(b.name or '').split())
            if not text or not MIN_CONFIDENCE <= float(b.confidence) <= 1.:
                continue
            x, y = (left + b.x + b.width / 2) / w, (top + b.y + b.height / 2) / h
            if (.44 <= x <= .56 and .018 <= y <= .077 and 0 < b.width <= w * .14
                    and 0 < b.height <= h * .065):
                pieces.append((left + b.x, left + b.x + b.width, y, text))
    except (TypeError, ValueError, AttributeError, ArithmeticError):
        return ''
    # 相邻拆字可拼接；侧边地名、另一行和间隔很大的字符不能拼成标题。
    groups = []
    for x0, x1, cy, text in sorted(pieces):
        if (groups and abs(cy - groups[-1][2]) <= .009
                and -.006 * w <= x0 - groups[-1][1] <= .012 * w):
            groups[-1][1] = x1
            groups[-1][3] += text
        else:
            groups.append([x0, x1, cy, text])
    centered = [text for x0, x1, _, text in groups if abs((x0 + x1) / (2 * w) - .5) <= .024]
    if len(centered) != 1:
        return ''
    matches = [name for name in ADVENTURE_TITLES if name_matches(centered[0], name)]
    return matches[0] if len(matches) == 1 else ''


def map_level_from_texts(texts) -> str | None:
    """左上角文本 -> 地图层级。全部转成字符串后做子串匹配。

    用子串而非全等：OCR 会把标题和旁边的等级/昵称连成一条
    （实测 ``LV.68监羽西格尼`` 与 ``冒险地图`` 分成两个 box，但也可能合并）。
    """
    joined = "".join(t for t, _ in texts)
    if "世界地图" in joined:
        return WORLD_MAP
    if "冒险地图" in joined:
        return ADVENTURE_MAP
    return None


class ScreenClassifier:
    """界面判定器；优先像素快速路径，OCR 结果按帧身份 + 短时窗双层缓存。

    为什么要两层缓存：

    * ``_first_fresh_frames`` / ``_transition_map`` 每帧都是新 ndarray，
      帧身份缓存只能省掉同一帧的重复判定。
    * 飞行输入 guard 有 80ms 周期预算，逐帧 22ms 的 OCR 会把它顶穿。
      界面层级（world / 冒险地图 / 世界地图）切换要 0.3~0.5s 动画，
      因此在 ``ttl`` 内复用上一帧结论是安全的；需要精确确认的决策点
      （开图确认、传送前）用 ``force=True`` 绕过时窗缓存。
    """

    def __init__(self, *, cache_size: int = 8, ttl: float = 0.20):
        self._cache: dict[int, tuple[ScreenState, object]] = {}
        self._order: list[int] = []
        self._cache_size = max(1, int(cache_size))
        self._ttl = max(0.0, float(ttl))
        self._last: tuple[float, ScreenState] | None = None
        self.ocr_calls = 0

    # ── 缓存 ────────────────────────────────────────────────
    def _get(self, frame):
        key = id(frame)
        entry = self._cache.get(key)
        if entry is None:
            return None
        state, ref = entry
        # 弱引用还活着且正是这一帧，才算命中（防 id 复用）。
        if ref() is not frame:
            self._cache.pop(key, None)
            return None
        return state

    def _put(self, frame, state):
        import weakref
        key = id(frame)
        if key in self._cache:
            # 已在表里：只更新条目，不再重复入队（否则 LRU 顺序会失真）。
            self._cache[key] = (state, weakref.ref(frame))
            return
        self._cache[key] = (state, weakref.ref(frame))
        self._order.append(key)
        while len(self._order) > self._cache_size:
            self._cache.pop(self._order.pop(0), None)

    def clear(self):
        self._cache.clear()
        self._order.clear()
        self._last = None

    # ── 判定 ────────────────────────────────────────────────
    def classify(self, frame, ocr=None, *, allow_ocr: bool = True,
                 force: bool = False) -> ScreenState:
        """判定单帧界面状态。

        Args:
            frame: BGR 1080p 帧。
            ocr: ``ocr(frame_or_crop) -> [Box]`` 的可调用对象。
            allow_ocr: False 时只用像素签名（极度高频路径可关掉 OCR）。
            force: True 时跳过 ``ttl`` 时窗缓存，必须重新判定。
        """
        if frame is None or not isinstance(frame, np.ndarray):
            return ScreenState("unknown", None, "", (), "invalid")
        if (frame.dtype != np.uint8 or frame.ndim != 3 or frame.shape[2] != 3):
            return ScreenState("unknown", None, "", (), "invalid")

        cached = self._get(frame)
        if cached is not None:
            return ScreenState(cached.kind, cached.map_level, cached.map_name,
                               cached.texts, "cache")

        # 时窗缓存：新帧但距今很近，界面层级不可能已切完。
        if not force and self._last is not None and self._ttl > 0:
            stamp, prev = self._last
            if time.monotonic() - stamp <= self._ttl:
                self._put(frame, prev)
                return ScreenState(prev.kind, prev.map_level, prev.map_name,
                                   prev.texts, "cache")

        if not allow_ocr or ocr is None:
            # 没有 OCR 可用时才退回像素签名（此时只能给出"是否大图"，
            # 说不出地图层级）。正常路径下 OCR 永远是权威判据。
            state = ScreenState("bigmap" if fast_bigmap(frame) else "world",
                                None, "", (), "pixel")
            self._remember(frame, state)
            return state

        # 权威判据：左上角 OCR 文本。
        texts = read_texts(ocr, frame, TOPLEFT)
        self.ocr_calls += 1
        level = map_level_from_texts(texts)
        if level is None:
            state = ScreenState("world", None, "", tuple(t for t, _ in texts), "ocr")
        else:
            name = read_adventure_title(ocr, frame) if level == ADVENTURE_MAP else ''
            state = ScreenState("bigmap", level, name,
                                tuple(t for t, _ in texts), "ocr")
        self._remember(frame, state)
        return state

    def _remember(self, frame, state):
        self._put(frame, state)
        self._last = (time.monotonic(), state)


def name_matches(name: str, target: str, *, min_chars: int = 2) -> bool:
    """顶部地名容错匹配：整名/前缀命中，或目标里任意 ``min_chars`` 个字出现。

    用户需求（2026-10）：**"地图上面取几个字里有 2 个字对上（即使不连贯）"**。
    担心的是 OCR 把 ``弗利斯城邦`` 拆成一堆单字 box，拼接顺序不可靠，所以
    不做连续子串匹配，而是**按字符集合计数**：目标名 5 个字里命中 2 个即可。

    但单纯的"命中 2 字"会把通用后缀当成地图身份。``弗利斯城邦`` 与
    ``新芽山谷`` 是同级的两个冒险地图，若只命中 ``城邦``/``山谷`` 这类后缀，
    说明不了是哪张图，必须排除——否则会进错地图还自认为正确。

    实测（2026-10-26 实机 + 45 个历史帧）：OCR 稳定输出整词
    ``弗利斯城邦``(0.98~1.0) / ``新芽山谷``(0.997)，从未真的拆成单字；
    字符计数只是对错字/漏字的冗余，不承担主要判据。
    """
    if not name or not target:
        return False
    if target in name:
        return True
    # OCR 只读出目标的前缀（尾巴丢了）也算命中。
    if len(name) >= 2 and target.startswith(name):
        return True
    # 按字符计数：目标里的"特征字"（排除 城/邦/山/谷 这类通用字）出现在
    # name 里就记一分。特征字少于 min_chars 的短名（如"新芽山谷"只有
    # 新/芽 两字）自动降到"全部命中"，否则永远配不上。
    distinct = list(dict.fromkeys(target))
    distinctive = [ch for ch in distinct if ch not in GENERIC_MAP_CHARS]
    pool = distinctive or distinct
    need = max(1, min(min_chars, len(pool)))
    hit = sum(1 for ch in pool if ch in name)
    return hit >= need
