#!/usr/bin/env python3
"""生成 / 校验繁体中文 OCR 规范化词表。

词表 ``assets/lang/zh_tw_to_zh_cn.json`` 由 OpenCC（Apache-2.0）的 t2s 词典
编译而来，只保留“字面繁→简”转换：

* ``TWPhrasesRev.txt``（台湾用词 → 大陆用词）**不收录**——它会把
  ``傳送`` 换成 ``發送``、``區域性`` 换成 ``局部``，破坏界面字面匹配。
* ``TWVariantsRevPhrases.txt``（台湾异体字反向规范）**不收录**——它会把
  ``吃`` 换成 ``喫`` 等，方向与需求相反。
* ``TSPhrases.txt`` 与 ``TSCharacters.txt`` 是 hk2s / t2s 通用的字面转换，
  作为 ``passes`` 写入词表，按顺序最长匹配执行。
* ``game_phrases`` 是人工维护的“台湾界面用词 → 本项目简体词表”补丁，
  例如 ``自訂標記 → 自定义标记``、``新增標記 → 添加标记``。

用法：
    python tools/zh_tw_pack.py build --opencc-dir /path/to/OpenCC
    python tools/zh_tw_pack.py check
    python tools/zh_tw_pack.py lookup 傳送 星脈節點

OpenCC 仓库：https://github.com/BYVoid/OpenCC
"""
from __future__ import annotations

import argparse
import json
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PACK = ROOT / "assets" / "lang" / "zh_tw_to_zh_cn.json"
LICENSE_OUT = ROOT / "assets" / "lang" / "zh_tw_to_zh_cn.LICENSE.txt"
SCHEMA = 1

#: 收录顺序即执行顺序；见模块文档对两本排除词典的说明。
PASS_FILES = ("TSPhrases.txt", "TSCharacters.txt")

#: 台湾客户端界面用词与简体词表的差异；新增条目请同步 tests。
DEFAULT_GAME_PHRASES = {
    "自訂標記": "自定义标记",
    "自訂義標記": "自定义标记",
    "新增標記": "添加标记",
    "刪除標記": "删除标记",
    "移除標記": "删除标记",
    "標記名稱": "标记名称",
}

#: check 的回归样例：输入 → 期望（必须是项目内实际使用的简体词）。
PROBES = {
    "傳送": "传送",
    "冒險地圖": "冒险地图",
    "世界地圖": "世界地图",
    "星脈節點": "星脉节点",
    "採集獲得": "采集获得",
    "已獲得": "已获得",
    "擊敗": "击败",
    "閃爍": "闪烁",
    "錨點": "锚点",
    "掃描": "扫描",
    "傳送點": "传送点",
    "3個": "3个",
    "這裡": "这里",
    "乾淨": "干净",
    "弗利斯城邦": "弗利斯城邦",
    "新芽山谷": "新芽山谷",
    "自訂標記": "自定义标记",
    "自訂義標記": "自定义标记",
    "新增標記": "添加标记",
    "刪除標記": "删除标记",
    "移除標記": "删除标记",
    "標記名稱": "标记名称",
}


def parse_opencc_dict(path: Path) -> dict[str, str]:
    """读取 OpenCC 纯文本词典；值取第一个（与 OpenCC 默认行为一致）。"""
    table: dict[str, str] = {}
    for line in path.read_text(encoding="utf-8").splitlines():
        line = line.strip()
        if not line or line.startswith("#"):
            continue
        parts = line.split("\t")
        if len(parts) < 2:
            continue
        key, values = parts[0], parts[1].split()
        if not key or not values:
            continue
        value = values[0]
        if key != value:
            table[key] = value
    return table


class Converter:
    def __init__(self, pack: dict):
        self.passes = []
        game = pack.get("game_phrases")
        if isinstance(game, dict) and game:
            self.passes.append(_Pass(game))
        for entry in pack.get("passes", []):
            mapping = entry.get("map") if isinstance(entry, dict) else None
            if not isinstance(mapping, dict):
                raise ValueError("词表 pass 缺少 map")
            self.passes.append(_Pass(mapping))

    def convert(self, text: str) -> str:
        for convert_pass in self.passes:
            text = convert_pass.apply(text)
        return text


class _Pass:
    def __init__(self, table: dict[str, str]):
        self.table = {str(k): str(v) for k, v in table.items()
                      if isinstance(k, str) and isinstance(v, str) and k}
        self.max_len = max((len(k) for k in self.table), default=0)

    def apply(self, text: str) -> str:
        out, index, total = [], 0, len(text)
        while index < total:
            for size in range(min(self.max_len, total - index), 0, -1):
                value = self.table.get(text[index:index + size])
                if value is not None:
                    out.append(value)
                    index += size
                    break
            else:
                out.append(text[index])
                index += 1
        return "".join(out)


def load_pack(path: Path = PACK) -> dict:
    return json.loads(path.read_text(encoding="utf-8-sig"))


def _git_commit(directory: Path) -> str:
    try:
        result = subprocess.run(
            ["git", "-C", str(directory), "rev-parse", "HEAD"],
            capture_output=True, text=True, timeout=10, check=False,
        )
    except (OSError, subprocess.SubprocessError):
        return ""
    return result.stdout.strip() if result.returncode == 0 else ""


def _write_license(opencc_dir: Path) -> bool:
    source = opencc_dir / "LICENSE"
    if not source.is_file():
        return False
    body = source.read_text(encoding="utf-8").strip()
    header = (
        "本文件随 assets/lang/zh_tw_to_zh_cn.json 一起分发。\n"
        "词表由 OpenCC（https://github.com/BYVoid/OpenCC）的 TSPhrases.txt 与\n"
        "TSCharacters.txt 编译而来，按 Apache License 2.0 授权。\n"
        "下方为 OpenCC 项目的 LICENSE 原文。\n\n"
    )
    LICENSE_OUT.write_text(header + body + "\n", encoding="utf-8")
    return True


def command_build(args) -> int:
    opencc_dir = Path(args.opencc_dir).expanduser().resolve()
    dictionary = opencc_dir / "data" / "dictionary"
    missing = [name for name in PASS_FILES if not (dictionary / name).is_file()]
    if missing:
        print(f"缺少 OpenCC 词典：{', '.join(missing)}（查找目录 {dictionary}）",
              file=sys.stderr)
        return 1

    pack_path = Path(args.out).expanduser() if args.out else PACK
    game_phrases = dict(DEFAULT_GAME_PHRASES)
    if pack_path.is_file():
        try:
            existing = load_pack(pack_path).get("game_phrases")
        except (OSError, ValueError) as exc:
            print(f"忽略无法读取的旧词表：{exc}", file=sys.stderr)
        else:
            if isinstance(existing, dict):
                # 保留维护者已人工调整的词条。
                game_phrases.update({str(k): str(v) for k, v in existing.items()})

    passes = []
    for name in PASS_FILES:
        table = parse_opencc_dict(dictionary / name)
        passes.append({
            "name": name.removesuffix(".txt").lower(),
            "file": name,
            "entries": len(table),
            "map": dict(sorted(table.items())),
        })

    pack = {
        "schema": SCHEMA,
        "name": "zh_tw_to_zh_cn",
        "generator": "tools/zh_tw_pack.py",
        "source": {
            "project": "BYVoid/OpenCC",
            "url": "https://github.com/BYVoid/OpenCC",
            "commit": _git_commit(opencc_dir),
            "files": list(PASS_FILES),
            "license": "Apache-2.0",
            "license_file": LICENSE_OUT.name,
        },
        "game_phrases": dict(sorted(game_phrases.items())),
        "passes": passes,
    }
    pack_path.parent.mkdir(parents=True, exist_ok=True)
    pack_path.write_text(
        json.dumps(pack, ensure_ascii=False, indent=1) + "\n", encoding="utf-8"
    )

    license_note = ""
    if pack_path == PACK:
        if _write_license(opencc_dir):
            license_note = f"，许可文本 {LICENSE_OUT.name}"
        else:
            license_note = "（未找到 OpenCC LICENSE，保留原许可文本）"

    total = sum(entry["entries"] for entry in passes)
    print(f"已写入 {pack_path}：{len(passes)} 个 pass、{total} 条映射、"
          f"{len(pack['game_phrases'])} 条游戏词{license_note}")
    return command_check(argparse.Namespace(pack=str(pack_path)))


def command_check(args) -> int:
    pack_path = Path(args.pack).expanduser() if args.pack else PACK
    try:
        pack = load_pack(pack_path)
    except (OSError, ValueError) as exc:
        print(f"无法读取词表 {pack_path}：{exc}", file=sys.stderr)
        return 1

    problems = []
    if pack.get("schema") != SCHEMA:
        problems.append(f"schema 应为 {SCHEMA}，实际 {pack.get('schema')!r}")
    game = pack.get("game_phrases")
    if not isinstance(game, dict) or not game:
        problems.append("game_phrases 为空")
    passes = pack.get("passes")
    if not isinstance(passes, list) or not passes:
        problems.append("passes 为空")
        passes = []
    for entry in passes:
        if not isinstance(entry, dict) or not isinstance(entry.get("map"), dict):
            problems.append(f"pass 定义无效：{entry!r}"[:120])
        elif not entry["map"]:
            problems.append(f"pass 为空：{entry.get('name')}")

    total = sum(len(entry.get("map", {})) for entry in passes if isinstance(entry, dict))
    print(f"词表 {pack_path.name}：{len(passes)} 个 pass、{total} 条映射、"
          f"{len(game) if isinstance(game, dict) else 0} 条游戏词")

    if problems:
        for problem in problems:
            print(f"错误：{problem}", file=sys.stderr)
        return 1

    converter = Converter(pack)
    failures = 0
    for source, expected in PROBES.items():
        actual = converter.convert(source)
        if actual != expected:
            failures += 1
            print(f"不匹配：{source} → {actual!r}，期望 {expected!r}", file=sys.stderr)
    if failures:
        print(f"{failures}/{len(PROBES)} 个样例不符合预期", file=sys.stderr)
        return 1
    print(f"全部 {len(PROBES)} 个样例通过")
    return 0


def command_lookup(args) -> int:
    pack_path = Path(args.pack).expanduser() if args.pack else PACK
    converter = Converter(load_pack(pack_path))
    for text in args.text:
        print(f"{text} -> {converter.convert(text)}")
    return 0


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    sub = parser.add_subparsers(dest="command", required=True)

    build = sub.add_parser("build", help="从 OpenCC 词典重新生成词表")
    build.add_argument("--opencc-dir", required=True,
                       help="OpenCC 仓库根目录（需含 data/dictionary）")
    build.add_argument("--out", help="输出路径；默认覆盖 assets/lang 词表")
    build.set_defaults(func=command_build)

    check = sub.add_parser("check", help="校验词表结构与回归样例")
    check.add_argument("--pack", help="词表路径")
    check.set_defaults(func=command_check)

    lookup = sub.add_parser("lookup", help="查看若干文本的规范化结果")
    lookup.add_argument("text", nargs="+")
    lookup.add_argument("--pack", help="词表路径")
    lookup.set_defaults(func=command_lookup)

    args = parser.parse_args(argv)
    return args.func(args)


if __name__ == "__main__":
    raise SystemExit(main())
