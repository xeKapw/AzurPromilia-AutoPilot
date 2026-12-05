"""OCR 文本语言规范化：繁体中文客户端识别结果先转简体再参与既有匹配。

本项目的界面判定、地图名、传送按钮、TP 选项与采集提示全部按简体中文词表
匹配（见 docs/ZH_TW_ADAPTATION.md）。繁体中文（台灣）客户端的 OCR 文字先
经 ``assets/lang/zh_tw_to_zh_cn.json`` 做繁→简规范化，后续代码无需改动。

设计约束：

* 只做文本规范化，不读写游戏文件，不影响截图/输入。
* 默认语言为简体中文；此时 ``canonicalize_ocr_text`` 原样返回，零开销。
* 词表缺失或损坏时不抛异常打断巡航，原样返回文本；启动检查由
  :func:`require_game_locale_assets` 提前失败并给出可读原因。
* 规范化后的文本会进入识别结果、报告与证据记录（与简体客户端一致）。
"""
from __future__ import annotations

import json
import os
import threading
from pathlib import Path

LOCALE_ZH_CN = "zh_CN"
LOCALE_ZH_TW = "zh_TW"
SUPPORTED_GAME_LOCALES = (LOCALE_ZH_CN, LOCALE_ZH_TW)

#: 游戏语言环境变量；命令行 ``--game-locale`` 也写这里，优先级高于界面配置。
GAME_LOCALE_ENV = "APAP_GAME_LOCALE"

#: 词表随 ``assets/lang`` 一起打包，与源码目录保持同一相对路径。
PACK_RELATIVE_PATH = Path("assets") / "lang" / "zh_tw_to_zh_cn.json"

_ALIASES = {
    "zh_cn": LOCALE_ZH_CN, "zh-cn": LOCALE_ZH_CN, "chs": LOCALE_ZH_CN,
    "简体": LOCALE_ZH_CN, "简体中文": LOCALE_ZH_CN, "simplified": LOCALE_ZH_CN,
    "zh_tw": LOCALE_ZH_TW, "zh-tw": LOCALE_ZH_TW, "cht": LOCALE_ZH_TW,
    "繁体": LOCALE_ZH_TW, "繁體": LOCALE_ZH_TW, "繁体中文": LOCALE_ZH_TW,
    "繁體中文": LOCALE_ZH_TW, "traditional": LOCALE_ZH_TW,
}

_lock = threading.RLock()
_locale = LOCALE_ZH_CN
_converter: "_Converter | None" = None
_converter_error: str | None = None
_load_attempted = False


def normalize_game_locale(value) -> str | None:
    """归一化语言代码；无法识别返回 None。"""
    if value is None:
        return None
    key = str(value).strip().casefold()
    return _ALIASES.get(key)


def set_game_locale(value) -> str:
    """记录界面配置的语言；返回归一化后的代码。"""
    global _locale
    locale = normalize_game_locale(value) or LOCALE_ZH_CN
    with _lock:
        _locale = locale
    return locale


def get_game_locale() -> str:
    """生效语言：环境变量优先，其次界面配置。"""
    env_locale = normalize_game_locale(os.environ.get(GAME_LOCALE_ENV))
    if env_locale is not None:
        return env_locale
    with _lock:
        return _locale


def pack_path() -> Path:
    return Path(__file__).resolve().parents[2] / PACK_RELATIVE_PATH


class _ConversionPass:
    """一次最长匹配替换；chars 与 phrases 使用同一实现。"""

    __slots__ = ("table", "max_len")

    def __init__(self, table: dict[str, str]):
        self.table = {str(key): str(value) for key, value in table.items()
                      if isinstance(key, str) and isinstance(value, str) and key}
        self.max_len = max((len(key) for key in self.table), default=0)

    def apply(self, text: str) -> str:
        if not self.table or not text:
            return text
        out = []
        index, total = 0, len(text)
        while index < total:
            hit = None
            for size in range(min(self.max_len, total - index), 0, -1):
                value = self.table.get(text[index:index + size])
                if value is not None:
                    hit = (size, value)
                    break
            if hit is None:
                out.append(text[index])
                index += 1
            else:
                out.append(hit[1])
                index += hit[0]
        return "".join(out)


class _Converter:
    __slots__ = ("passes",)

    def __init__(self, pack: dict):
        passes = pack.get("passes")
        if not isinstance(passes, list) or not passes:
            raise ValueError("词表缺少 passes")
        self.passes = []
        for entry in passes:
            if not isinstance(entry, dict) or not isinstance(entry.get("map"), dict):
                raise ValueError("词表 pass 定义无效")
            self.passes.append(_ConversionPass(entry["map"]))
        game = pack.get("game_phrases")
        if isinstance(game, dict) and game:
            # 游戏专用词优先于 OpenCC 通用词（例如 自訂標記 → 自定义标记）。
            self.passes.insert(0, _ConversionPass(game))

    def convert(self, text: str) -> str:
        for convert_pass in self.passes:
            text = convert_pass.apply(text)
        return text


def _load_converter() -> "_Converter | None":
    global _converter, _converter_error, _load_attempted
    with _lock:
        if _converter is not None or _load_attempted:
            return _converter
        _load_attempted = True
        path = pack_path()
        try:
            raw = json.loads(path.read_text(encoding="utf-8-sig"))
            if not isinstance(raw, dict):
                raise ValueError("词表根节点必须是对象")
            _converter = _Converter(raw)
            _converter_error = None
        except (OSError, ValueError, TypeError) as exc:
            _converter = None
            _converter_error = f"{type(exc).__name__}: {exc}"
        return _converter


def reset_game_locale_cache() -> None:
    """测试或热更新词表后重置；同时把语言恢复为简体中文。"""
    global _converter, _converter_error, _load_attempted, _locale
    with _lock:
        _converter = None
        _converter_error = None
        _load_attempted = False
        _locale = LOCALE_ZH_CN


def conversion_error() -> str | None:
    _load_converter()
    return _converter_error


def canonicalize_ocr_text(text: str) -> str:
    """繁体客户端下把 OCR 文本转成简体；简体/未知语言原样返回。"""
    if not text or get_game_locale() != LOCALE_ZH_TW:
        return text
    converter = _load_converter()
    if converter is None:
        return text
    return converter.convert(text)


def require_game_locale_assets() -> None:
    """启动前检查：选择繁体中文时必须能加载词表，否则立即失败。"""
    if get_game_locale() != LOCALE_ZH_TW:
        return
    if _load_converter() is not None:
        return
    raise ValueError(
        "繁体中文适配词表缺失或无效："
        f"{pack_path().as_posix()}（{conversion_error() or '未知原因'}）；"
        "请使用完整安装包，不要只复制 EXE。"
    )
