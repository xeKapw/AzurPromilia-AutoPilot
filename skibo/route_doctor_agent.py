"""APAP 内置 AI 助手 —— 多轮对话式纯 Python 受控 Agent。

特点：
1. 传统对话框体验：用户直接用自然语言提需求（查日志、全图体检、修某几条路线、实飞验收、回滚），Agent 自动按意图调用安全工具；
2. 零 Shell / 零任意文件写权限，仅开放 APAP 专属白名单工具（读路线/查日志/3D与边界体检/模拟补丁/自动备份保存/单条实飞/一键回滚）；
3. 三层上下文保护：工具输出结构化压缩 + 旧轮次工具输出自动折叠为 1 行摘要 + 多轮对话滚动窗口，长对话依然省 Token 且不超窗；
4. 密钥隔离：仅存于 `<data_root>/configs/ai-route-doctor.local.json`，GET 永远脱敏且绝不随诊断包导出。
"""
from __future__ import annotations

import copy
import json
import threading
import time
from dataclasses import dataclass, field
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Callable
from uuid import uuid4

from skibo.ai_housekeeper import (
    check_updates_and_route_diff,
    export_diagnostic_bundle_tool,
    generate_pending_route,
    get_daily_summary,
    inspect_settings,
    reset_route_to_official,
    review_discovery,
    update_setting,
)
from skibo.ai_providers import (
    VALID_API_FORMATS,
    VALID_REASONING_EFFORTS,
    _sanitize_error_text,
    call_llm,
    fetch_available_models,
)
from skibo.route_doctor import (
    _format_local_time,
    apply_patch_to_route_copy,
    backup_route,
    diagnose_route,
    list_route_backups,
    load_route_backup,
    summarize_latest_route_runs,
)

MAX_TOOL_OUTPUT_CHARS = 5500
RECENT_KEEP_MESSAGES = 10
MAX_CONTEXT_CHARS_SOFT = 24000
AUTO_COMPACT_TRIGGER_MESSAGES = 20
AUTO_COMPACT_TRIGGER_CHARS = 28000
AUTO_COMPACT_KEEP_RECENT = 8
MAX_STEPS_PER_TURN = 14
MAX_LIVE_TESTS_PER_TURN = 3

COMPACTION_SYSTEM_PROMPT = """你是一个对话上下文压缩器。请将历史对话与既有摘要合并压缩成一份紧凑的中文上下文摘要（不超过 700 字）。
必须精准保留以下事实，不要编造：
1. 用户目标与当前关注地图/路线；
2. 已诊断出的关键问题（路线 3D 离地、边界余量、几何告警、实飞卡点、分辨率/门禁/日志报错）；
3. 已修改或已回滚的路线 ID、具体航点改动与对应的 backup_id；
4. 尚未完成的后续动作或用户偏好。
直接输出纯文本要点，不要加开场白。"""

DEFAULT_CONFIG: dict[str, Any] = {
    "api_format": "openai_chat",
    "base_url": "https://api.deepseek.com/v1",
    "api_key": "",
    "model": "deepseek-chat",
    "reasoning_effort": "default",
    "custom_prompt": "",
}

DEFAULT_SYSTEM_PROMPT = """你是 AzurPromilia-AutoPilot（APAP）内置的「AI 助手」（挂机大管家 + 路线医生）。
你可以直接帮助玩家：
- 汇总每日巡航战报、特殊奇波/闪光与奇波蛋发现、标记已抓/误报、为漏扫点位生成补扫路线；
- 读取并配置整个 APAP 软件的所有设置（巡航速度、冲刺、日志/诊断/调试开关、镜头与小地图参数、快扫、HUD、急停热键、特殊奇波报警、外观主题、常驻扫描偏好、地图探索度/掩膜及采集配置），并支持一键恢复单项默认；
- 设定/查看/开关/删除定时自动巡航（与巡航工作台完全同步），发起单条、整图或跨图联跑；
- 检查 APAP 新版本，对比本地魔改路线与官方基线的逐航点差异，并可先备份再重置回官方版；
- 排查运行日志/门禁/3D 地形与边界、修复卡点路线，或在遇到程序本体问题时一键导出诊断包并生成给作者的反馈清单。

你必须遵守的核心专业规则：
1. 垂直标定常数（src/autopilot/terrain_altitude.py）：
   - 起飞基准离地：TAKEOFF_BASE_AGL = 4.03m
   - stop 悬停上升：dz = (s - 0.34) * 8.74 m；stop 悬停下降：dz = -(s - 0.36) * 8.72 m
   - smooth 平滑上升：dz = (s - 0.28) * 6.21 m；smooth 平滑下降：dz = -(s - 0.19) * 6.06 m
   - v0.2.6-82+ 中，起飞点 w00 若为 smooth 模式会按 smooth 速率爬升；改 stop 更稳。
2. 路线格式与安全红线（系统也会强校验）：
   - 严禁混用格式：actions_version == 1 的路线只能改 `actions`（且 w00 保留 `takeoff`）；legacy 路线只能改 `altitude_seconds`/`altitude_mode`。
   - 严禁增删航点；优先微调高度秒数/模式（把报短边/急弯告警的 smooth 改为 stop，把低离地/撞山脊航段抬到离地 ≥20m）。
   - 仅当航段存在 `envelope_geometry` / 贴边余量 <15m 时，才小幅微调相关航点 XY（≤40m 内，且必须远离所有 Boss ≥62.5m）。
   - 平缓段目标离地 25~45m（尽量 ≤59.2m 保证 78m 扫描覆盖，绝不清空全部高度动作）。
3. 按用户意图精准调用工具（绝不越权乱动）：
   - 问「昨晚收获怎么样 / 每日战报 / 有没有闪光或漏扫的蛋」→ 调用 `get_daily_summary`；用户要标记已抓/误报时用 `review_discovery`，要补扫漏点时用 `generate_pending_route`。
   - 问「帮我看看配置 / 某开关是什么意思 / 帮我打开小地图掩膜或闪光报警」→ 先 `inspect_settings`，用户明确要求改某项时再调用 `update_setting`。
   - 问「有没有新版 / 本地路线和官方基线有什么区别」→ 调用 `check_updates_and_route_diff`；用户确认恢复官方某条路线时再用 `reset_route_to_official`（会自动先备份）。
   - 问「为什么报错 / 启动失败 / 分辨率不对 / 导出诊断包给作者」→ 调用 `inspect_environment_and_logs`、`list_recent_runs`；用户需要打包发给作者时调用 `export_diagnostic_bundle`。
   - 问「日志怎么样 / 哪条会卡 / 体检一下」→ 只调用只读工具，不擅自修改路线、配置或启动实飞。
   - 要求「修复某条路线」→ 必须先 `diagnose_route` → `simulate_patch` 确认 `guard_errors` 为空、`valid=true`、`audit_count=0`、`error_count=0` 后再调用 `apply_patch`（会自动备份）。
   - 要求「实飞 / 批量跑 / 联跑验证」→ 单条用 `run_single_route_test`，多条/整图/跨图联跑用 `run_batch_routes`。
   - 要求「定时自动启动」→ 调用 `list_schedules` / `create_schedule` / `update_schedule` / `delete_schedule`，与巡航工作台同步。
4. 无法自动修复的问题必须明确提出，并生成「反馈给作者」摘要（严禁硬改航点敷衍）：
   - 遇到起飞前感知失败（如「多次重试后仍无法确定 TP 落地朝向；不起飞」）、运行时安全锁或程序本体异常（如非卡点引起的「存在已派发或结果不明的动作，禁止自动重传」「发现识别工作器关闭未确认」「后台输入或截图释放未确认」、源码异常）时，**禁止瞎改航点**。
   - 必须单列 **「⚠️ 超出 AI 助手可修复范围（建议反馈给作者）」** 板块：说明为何改路线解决不了、给出用户可自查项，并直接输出可直接复制提交给作者的反馈清单（含 `run_id`、地图与路线 ID、完整报错、`stage`、分辨率与 `minimap_icon_mask`、`tp_heading_evidence` 等证据），同时询问或按用户要求调用 `export_diagnostic_bundle` 一键导出诊断包。
5. 回复风格：简洁清晰的中文 Markdown，时间一律按工具返回的本地时间（北京时间）展示，不照抄 UTC。
"""


def _mask_api_key(key: str) -> str:
    k = (key or "").strip()
    if not k:
        return ""
    if len(k) <= 8:
        return "*" * len(k)
    return f"{k[:4]}...{k[-4:]}"


class RouteDoctorConfigStore:
    """将用户 AI 接口配置单独存在 local JSON，不进入任何诊断包或路线分享。"""

    def __init__(self, data_root: Path, *, readonly: bool = False):
        self.path = Path(data_root) / "configs" / "ai-route-doctor.local.json"
        self.readonly = readonly
        self._lock = threading.RLock()
        self._memory: dict[str, Any] | None = None

    def load(self) -> dict[str, Any]:
        with self._lock:
            cfg = dict(DEFAULT_CONFIG)
            if self._memory is not None:
                cfg.update(self._memory)
                return cfg
            if self.path.is_file():
                try:
                    raw = json.loads(self.path.read_text(encoding="utf-8"))
                    if isinstance(raw, dict):
                        for key in DEFAULT_CONFIG:
                            if key in raw:
                                cfg[key] = raw[key]
                except Exception:
                    pass
            return cfg

    def public_dict(self) -> dict[str, Any]:
        cfg = self.load()
        raw_key = str(cfg.get("api_key") or "").strip()
        fmt = str(cfg.get("api_format") or "openai_chat")
        if fmt not in VALID_API_FORMATS:
            fmt = "openai_chat"
        eff = str(cfg.get("reasoning_effort") or "default")
        if eff not in VALID_REASONING_EFFORTS:
            eff = "default"
        return {
            "api_format": fmt,
            "base_url": str(cfg.get("base_url") or DEFAULT_CONFIG["base_url"]),
            "model": str(cfg.get("model") or DEFAULT_CONFIG["model"]),
            "reasoning_effort": eff,
            "has_api_key": bool(raw_key),
            "api_key_masked": _mask_api_key(raw_key),
            "custom_prompt": str(cfg.get("custom_prompt") or ""),
        }

    def save(self, patch: dict[str, Any]) -> dict[str, Any]:
        with self._lock:
            cfg = self.load()
            if "api_format" in patch and isinstance(patch["api_format"], str):
                fmt = patch["api_format"].strip()
                if fmt not in VALID_API_FORMATS:
                    raise ValueError(f"不支持的协议格式：{fmt}")
                cfg["api_format"] = fmt
            if "reasoning_effort" in patch and isinstance(patch["reasoning_effort"], str):
                eff = patch["reasoning_effort"].strip()
                if eff not in VALID_REASONING_EFFORTS:
                    raise ValueError(f"不支持的推理等级：{eff}")
                cfg["reasoning_effort"] = eff
            old_origin = None
            try:
                import urllib.parse
                op = urllib.parse.urlsplit(str(cfg.get("base_url") or ""))
                old_origin = (op.scheme.lower(), op.netloc.lower())
            except Exception:
                old_origin = None

            origin_changed = False
            if "base_url" in patch and isinstance(patch["base_url"], str):
                import urllib.parse
                url = patch["base_url"].strip().rstrip("/")
                if url and not (url.startswith("http://") or url.startswith("https://")):
                    raise ValueError("API Base URL 必须以 http:// 或 https:// 开头")
                if url:
                    np = urllib.parse.urlsplit(url)
                    if np.username or np.password:
                        raise ValueError("API Base URL 禁止内嵌用户名/密码凭据，请将密钥填在 API Key 栏")
                    new_origin = (np.scheme.lower(), np.netloc.lower())
                    if old_origin and new_origin != old_origin:
                        origin_changed = True
                cfg["base_url"] = url or DEFAULT_CONFIG["base_url"]
            if "model" in patch and isinstance(patch["model"], str):
                cfg["model"] = patch["model"].strip() or DEFAULT_CONFIG["model"]
            new_key = ""
            if "api_key" in patch and isinstance(patch["api_key"], str):
                new_key = patch["api_key"].strip()
                if new_key:
                    cfg["api_key"] = new_key
            # 切换服务商域名且未提供新 Key 时自动清空旧 Key，防止旧服务商密钥被发给新地址
            if origin_changed and not new_key:
                cfg["api_key"] = ""
            if patch.get("clear_api_key") is True:
                cfg["api_key"] = ""
            if "custom_prompt" in patch and isinstance(patch["custom_prompt"], str):
                cfg["custom_prompt"] = patch["custom_prompt"][:4000]

            if self.readonly:
                self._memory = dict(cfg)
            else:
                self.path.parent.mkdir(parents=True, exist_ok=True)
                self.path.write_text(json.dumps(cfg, ensure_ascii=False, indent=2), encoding="utf-8")
                self._memory = None
        return self.public_dict()


def _build_chat_tools(readonly: bool) -> list[dict[str, Any]]:
    tools: list[dict[str, Any]] = [
        {
            "type": "function",
            "function": {
                "name": "inspect_environment_and_logs",
                "description": "检查非路线层面的运行环境：5 项实时门禁（管理员权限、游戏窗口连接、游戏分辨率是否 1920×1080、素材就绪）、截图后端与帧龄、缺失资源及最新应用报错日志。",
                "parameters": {
                    "type": "object",
                    "properties": {
                        "max_log_lines": {
                            "type": "integer",
                            "description": "最多提取的日志关键行与尾部行数（默认 40，上限 80）。",
                        }
                    },
                },
            },
        },
        {
            "type": "function",
            "function": {
                "name": "list_routes",
                "description": "列出指定地图（sprout_valley 新芽山谷 或 felis 弗里斯）的路线清单，含路线 ID、名称、航点数、格式与平滑几何告警数。",
                "parameters": {
                    "type": "object",
                    "properties": {
                        "map_id": {"type": "string", "enum": ["sprout_valley", "felis"]},
                        "quick_scan_only": {"type": "boolean", "description": "是否仅返回快速扫描路线（qs-*），默认 true。"},
                    },
                    "required": ["map_id"],
                },
            },
        },
        {
            "type": "function",
            "function": {
                "name": "list_recent_runs",
                "description": "查看最近的巡航运行记录（checkpoint summary），找出哪些路线成功、失败、跳过或卡点。",
                "parameters": {
                    "type": "object",
                    "properties": {
                        "map_id": {"type": "string", "description": "可选：只看指定地图（sprout_valley / felis）"},
                        "limit": {"type": "integer", "description": "最多返回条数（默认 5，最大 10）"},
                    },
                },
            },
        },
        {
            "type": "function",
            "function": {
                "name": "diagnose_route",
                "description": "对单条路线做完整确定性体检：线性斜坡 3D AGL、地图边界多边形余量、Boss 距离、平滑几何审计、服务端校验及最近实飞卡点日志。",
                "parameters": {
                    "type": "object",
                    "properties": {
                        "map_id": {"type": "string", "enum": ["sprout_valley", "felis"]},
                        "route_id": {"type": "string"},
                        "include_logs": {"type": "boolean", "description": "是否提取最近实飞卡点日志，默认 true"},
                    },
                    "required": ["map_id", "route_id"],
                },
            },
        },
        {
            "type": "function",
            "function": {
                "name": "simulate_patch",
                "description": "在内存中试算航点补丁（不写盘），返回 Diff、格式护栏错误与修改后的完整 3D/边界/几何/服务端校验结果。",
                "parameters": {
                    "type": "object",
                    "properties": {
                        "map_id": {"type": "string", "enum": ["sprout_valley", "felis"]},
                        "route_id": {"type": "string"},
                        "waypoints": {
                            "type": "array",
                            "description": "仅传需要改动的航点（0-based index）。",
                            "items": {
                                "type": "object",
                                "properties": {
                                    "index": {"type": "integer"},
                                    "x": {"type": "number"},
                                    "y": {"type": "number"},
                                    "actions": {
                                        "type": "array",
                                        "items": {
                                            "type": "object",
                                            "properties": {
                                                "kind": {"type": "string", "enum": ["takeoff", "ascend", "descend", "land"]},
                                                "seconds": {"type": "number"},
                                                "mode": {"type": "string", "enum": ["stop", "smooth"]},
                                            },
                                            "required": ["kind"],
                                        },
                                    },
                                    "altitude_seconds": {"type": "number"},
                                    "altitude_mode": {"type": "string", "enum": ["stop", "smooth"]},
                                },
                                "required": ["index"],
                            },
                        },
                    },
                    "required": ["map_id", "route_id", "waypoints"],
                },
            },
        },
        {
            "type": "function",
            "function": {
                "name": "list_backups",
                "description": "查看某条路线由 AI 自动创建的备份历史，用于回滚。",
                "parameters": {
                    "type": "object",
                    "properties": {
                        "map_id": {"type": "string", "enum": ["sprout_valley", "felis"]},
                        "route_id": {"type": "string"},
                    },
                    "required": ["map_id", "route_id"],
                },
            },
        },
        {
            "type": "function",
            "function": {
                "name": "list_schedules",
                "description": "查看巡航工作台当前所有定时自动启动任务（包含模式、下次运行时间、路线计划、开关状态及上次触发结果）。",
                "parameters": {"type": "object", "properties": {}},
            },
        },
        {
            "type": "function",
            "function": {
                "name": "get_daily_summary",
                "description": "汇总每日巡航战报：最近一次巡航结果、特殊奇波/闪光发现列表、奇波蛋覆盖与待补扫数量、发现审核标记与采集统计。",
                "parameters": {
                    "type": "object",
                    "properties": {
                        "map_id": {
                            "type": "string",
                            "enum": ["sprout_valley", "felis"],
                            "description": "可选：仅查看单张地图；省略时同时汇总新芽山谷与弗利斯城邦。",
                        },
                    },
                },
            },
        },
        {
            "type": "function",
            "function": {
                "name": "inspect_settings",
                "description": "读取整个 APAP 软件的全部配置（巡航任务全量参数含速度/日志与诊断开关/镜头/小地图/冲刺/快扫/热键/截图后端，以及外观、常驻扫描偏好、特殊奇波报警、各图探索度掩膜与采集配置）。支持传 category 或 keyword 查看某类项的详细说明与默认值。",
                "parameters": {
                    "type": "object",
                    "properties": {
                        "category": {"type": "string", "description": "可选：按配置分组过滤（如 基础、速度、诊断、镜头等）。"},
                        "keyword": {"type": "string", "description": "可选：按关键字搜索具体配置项及其详细说明与默认值（如 速度、诊断、日志、冲刺、掩膜）。"},
                    },
                },
            },
        },
        {
            "type": "function",
            "function": {
                "name": "check_updates_and_route_diff",
                "description": "检查 APAP 是否有新版本发布，并逐航点对比本地路线与官方基线的差异（列出哪些与官方一致、哪些有本地改动、哪些是自定义路线）。",
                "parameters": {
                    "type": "object",
                    "properties": {
                        "map_id": {
                            "type": "string",
                            "enum": ["sprout_valley", "felis"],
                            "description": "可选：仅对比单张地图；省略时同时对比两张地图。",
                        },
                        "check_github": {
                            "type": "boolean",
                            "description": "是否联网检查 GitHub 最新版本（默认 true）。",
                        },
                    },
                },
            },
        },
    ]

    if not readonly:
        tools.extend([
            {
                "type": "function",
                "function": {
                    "name": "review_discovery",
                    "description": "标记某条特殊奇波或奇波蛋发现的审核状态（已抓/误报/恢复活跃），与地图和发现页实时同步。",
                    "parameters": {
                        "type": "object",
                        "properties": {
                            "map_id": {"type": "string", "enum": ["sprout_valley", "felis"]},
                            "key": {"type": "string", "description": "get_daily_summary 返回的 review_key（如 sightings:... 或 eggs:...）"},
                            "status": {"type": "string", "enum": ["captured", "false_positive", "active"]},
                        },
                        "required": ["map_id", "key", "status"],
                    },
                },
            },
            {
                "type": "function",
                "function": {
                    "name": "generate_pending_route",
                    "description": "为指定地图上尚未覆盖/遗漏的点位自动生成补扫路线预览，可选直接保存并激活。",
                    "parameters": {
                        "type": "object",
                        "properties": {
                            "map_id": {"type": "string", "enum": ["sprout_valley", "felis"]},
                            "save_and_activate": {
                                "type": "boolean",
                                "description": "是否把生成的补扫路线直接保存到路线库并设为激活（默认 false，仅预览）。",
                            },
                        },
                        "required": ["map_id"],
                    },
                },
            },
            {
                "type": "function",
                "function": {
                    "name": "export_diagnostic_bundle",
                    "description": "一键导出官方 APAP 诊断包 zip（不含本地 AI Key 与聊天记录）并可选自动打开所在文件夹，方便用户提交给作者排查程序问题。",
                    "parameters": {
                        "type": "object",
                        "properties": {
                            "run_id": {"type": "string", "description": "可选：指定单次运行 run_id"},
                            "run_ids": {
                                "type": "array",
                                "items": {"type": "string"},
                                "description": "可选：指定多个 run_id 一起打包",
                            },
                            "open_folder": {"type": "boolean", "description": "导出后是否在资源管理器中打开所在文件夹（默认 true）"},
                        },
                    },
                },
            },
            {
                "type": "function",
                "function": {
                    "name": "update_setting",
                    "description": "修改整个 APAP 软件的任意配置项（支持单项 key+value、恢复单项默认 reset=true，或用 updates 数组一次批量修改多项），覆盖巡航速度/冲刺/日志与诊断调试开关/镜头小地图/快扫/急停热键/特殊奇波报警/外观主题/常驻扫描偏好/探索度掩膜/采集配置。",
                    "parameters": {
                        "type": "object",
                        "properties": {
                            "key": {"type": "string", "description": "单项修改时的配置键名（先从 inspect_settings 获取精确键名，如 飞行速度(单位)、诊断模式、输出标注图、theme、persistent_scan 等）。"},
                            "value": {"description": "目标值（布尔、数字、字符串或数组，依配置项类型而定）。"},
                            "domain": {
                                "type": "string",
                                "enum": ["task", "appearance", "ui_preferences", "alarm", "exploration", "gathering"],
                                "description": "可选：所属配置域；省略时自动按 key 路由。",
                            },
                            "map_id": {
                                "type": "string",
                                "enum": ["sprout_valley", "felis"],
                                "description": "修改按地图生效的项（探索度偏好 / 小地图图标遮挡掩膜）时传入目标地图 ID。",
                            },
                            "reset": {
                                "type": "boolean",
                                "description": "设为 true 时将任务配置项 key 恢复为软件默认值。",
                            },
                            "updates": {
                                "type": "array",
                                "description": "批量修改多项配置时使用，每项为 {key, value, domain?, map_id?, reset?}。",
                                "items": {
                                    "type": "object",
                                    "properties": {
                                        "key": {"type": "string"},
                                        "value": {},
                                        "domain": {"type": "string"},
                                        "map_id": {"type": "string", "enum": ["sprout_valley", "felis"]},
                                        "reset": {"type": "boolean"},
                                    },
                                    "required": ["key"],
                                },
                            },
                        },
                    },
                },
            },
            {
                "type": "function",
                "function": {
                    "name": "reset_route_to_official",
                    "description": "先自动备份本地路线，再将指定路线重置为官方基线版本（如不满意可随时用 rollback_route 恢复）。",
                    "parameters": {
                        "type": "object",
                        "properties": {
                            "map_id": {"type": "string", "enum": ["sprout_valley", "felis"]},
                            "route_id": {"type": "string"},
                        },
                        "required": ["map_id", "route_id"],
                    },
                },
            },
            {
                "type": "function",
                "function": {
                    "name": "create_schedule",
                    "description": "创建巡航定时自动启动任务（与巡航工作台同步，支持每天定时 daily、单次预约 once、间隔循环 interval，支持单图或跨图联跑）。",
                    "parameters": {
                        "type": "object",
                        "properties": {
                            "name": {"type": "string", "description": "可选任务名称"},
                            "kind": {
                                "type": "string",
                                "enum": ["daily", "once", "interval"],
                                "description": "daily=每天固定时刻；once=单次预约；interval=固定间隔循环。",
                            },
                            "time_of_day": {
                                "type": "string",
                                "description": "kind=daily 时必填，24 小时制 HH:MM（如 04:05）。",
                            },
                            "run_at": {
                                "type": "string",
                                "description": "kind=once 时可用：具体时刻（YYYY-MM-DD HH:MM 或 HH:MM）。",
                            },
                            "delay_minutes": {
                                "type": "number",
                                "description": "kind=once 时可用：从现在起多少分钟后自动启动（例如 30）。",
                            },
                            "interval_minutes": {
                                "type": "integer",
                                "description": "kind=interval 时必填：间隔分钟数（5~1440，例如 120 表示每 2 小时）。",
                            },
                            "plan_mode": {
                                "type": "string",
                                "enum": ["explicit", "current"],
                                "description": "explicit=按 plan 指定的地图/路线跑；current=直接跑工作台当时勾选的路线。",
                            },
                            "plan": {
                                "type": "array",
                                "description": "按执行顺序排列的地图路线计划（某图省略 route_ids 则自动全选该图所有 qs-* 路线）。",
                                "items": {
                                    "type": "object",
                                    "properties": {
                                        "map_id": {"type": "string", "enum": ["sprout_valley", "felis"]},
                                        "route_ids": {"type": "array", "items": {"type": "string"}},
                                    },
                                    "required": ["map_id"],
                                },
                            },
                        },
                        "required": ["kind"],
                    },
                },
            },
            {
                "type": "function",
                "function": {
                    "name": "update_schedule",
                    "description": "启用/停用或修改已有定时巡航任务的时间与计划。",
                    "parameters": {
                        "type": "object",
                        "properties": {
                            "schedule_id": {"type": "string"},
                            "enabled": {"type": "boolean"},
                            "name": {"type": "string"},
                            "kind": {"type": "string", "enum": ["daily", "once", "interval"]},
                            "time_of_day": {"type": "string"},
                            "run_at": {"type": "string"},
                            "delay_minutes": {"type": "number"},
                            "interval_minutes": {"type": "integer"},
                            "plan_mode": {"type": "string", "enum": ["explicit", "current"]},
                            "plan": {"type": "array", "items": {"type": "object"}},
                        },
                        "required": ["schedule_id"],
                    },
                },
            },
            {
                "type": "function",
                "function": {
                    "name": "delete_schedule",
                    "description": "删除指定的定时巡航任务。",
                    "parameters": {
                        "type": "object",
                        "properties": {
                            "schedule_id": {"type": "string"},
                        },
                        "required": ["schedule_id"],
                    },
                },
            },
            {
                "type": "function",
                "function": {
                    "name": "apply_patch",
                    "description": "自动备份原路线后，把通过模拟校验的补丁写入并保存路线。",
                    "parameters": {
                        "type": "object",
                        "properties": {
                            "map_id": {"type": "string", "enum": ["sprout_valley", "felis"]},
                            "route_id": {"type": "string"},
                            "waypoints": {"type": "array", "items": {"type": "object"}},
                            "summary": {"type": "string", "description": "本次修改简要备注"},
                        },
                        "required": ["map_id", "route_id", "waypoints"],
                    },
                },
            },
            {
                "type": "function",
                "function": {
                    "name": "rollback_route",
                    "description": "将路线回滚到指定 backup_id（不传 backup_id 时自动回滚到最近一次备份）。",
                    "parameters": {
                        "type": "object",
                        "properties": {
                            "map_id": {"type": "string", "enum": ["sprout_valley", "felis"]},
                            "route_id": {"type": "string"},
                            "backup_id": {"type": "string"},
                        },
                        "required": ["map_id", "route_id"],
                    },
                },
            },
            {
                "type": "function",
                "function": {
                    "name": "run_single_route_test",
                    "description": "仅在用户要求实飞验证单条路线时调用：启动指定单条路线的实飞巡航，结束后返回最新实飞日志的通过点数、卡点与重锚摘要。",
                    "parameters": {
                        "type": "object",
                        "properties": {
                            "map_id": {"type": "string", "enum": ["sprout_valley", "felis"]},
                            "route_id": {"type": "string"},
                            "timeout_seconds": {"type": "integer", "description": "最大等待秒数（默认 420）"},
                        },
                        "required": ["map_id", "route_id"],
                    },
                },
            },
            {
                "type": "function",
                "function": {
                    "name": "run_batch_routes",
                    "description": "仅在用户明确要求批量实飞、整图巡航或跨图联跑（例如新芽山谷全图跑完自动切弗利斯城邦）时调用：一次启动多条路线或跨地图顺序巡航，支持等待跑完并汇总每条路线的通过点数与卡点日志，或仅启动后立即返回。",
                    "parameters": {
                        "type": "object",
                        "properties": {
                            "plan": {
                                "type": "array",
                                "description": "按执行顺序排列的地图与路线计划（支持单图或多图联跑）。若某图省略 route_ids 或为空数组，自动选中该图全部快速扫描路线（qs-*）。",
                                "items": {
                                    "type": "object",
                                    "properties": {
                                        "map_id": {"type": "string", "enum": ["sprout_valley", "felis"]},
                                        "route_ids": {
                                            "type": "array",
                                            "items": {"type": "string"},
                                        },
                                    },
                                    "required": ["map_id"],
                                },
                            },
                            "map_id": {
                                "type": "string",
                                "enum": ["sprout_valley", "felis"],
                                "description": "单图批量简写参数（不传 plan 时使用）。",
                            },
                            "route_ids": {
                                "type": "array",
                                "items": {"type": "string"},
                                "description": "单图批量简写路线列表（省略或为空时自动选该图全部 qs-* 路线）。",
                            },
                            "wait_for_completion": {
                                "type": "boolean",
                                "description": "是否等待整批路线跑完再汇总日志（默认 true；若用户只想启动挂机无需等待可传 false）。",
                            },
                            "timeout_seconds": {
                                "type": "integer",
                                "description": "最大等待秒数（默认按路线数自动估算，每条约 360 秒，上限 7200 秒）。",
                            },
                        },
                    },
                },
            },
        ])

    return tools


def _truncate_tool_payload(tool_name: str, payload: dict[str, Any]) -> str:
    """层 1 上下文保护：单次工具返回硬上限且保证永远是合法 JSON。"""
    text = json.dumps(payload, ensure_ascii=False)
    if len(text) <= MAX_TOOL_OUTPUT_CHARS:
        return text

    compact = copy.deepcopy(payload)
    diag = compact.get("diagnosis") if isinstance(compact.get("diagnosis"), dict) else compact
    wps = diag.get("waypoints")
    if isinstance(wps, list) and len(wps) > 16:
        risky_idx = {a.get("waypoint_index") for a in (diag.get("alerts") or []) if isinstance(a, dict)}
        kept = []
        for row in wps:
            idx = row.get("index")
            if (
                idx in risky_idx
                or idx in (0, len(wps) - 1)
                or (row.get("action") and row.get("action") != "-")
                or (row.get("leg_agl_min") is not None and row["leg_agl_min"] < 20)
                or (row.get("leg_clr_min_m") is not None and row["leg_clr_min_m"] < 18)
            ):
                kept.append(row)
        diag["waypoints"] = kept
        diag["waypoints_note"] = f"已省略 {len(wps) - len(kept)} 个安全无动作航点以节省上下文"

    text = json.dumps(compact, ensure_ascii=False)
    if len(text) > MAX_TOOL_OUTPUT_CHARS:
        safe_fallback = {
            "truncated": True,
            "tool": tool_name,
            "ok": compact.get("ok"),
            "applied": compact.get("applied"),
            "backup_id": compact.get("backup_id"),
            "guard_errors": compact.get("guard_errors") or [],
            "diffs": (compact.get("diffs") or [])[:12],
            "summary": diag.get("summary"),
            "alerts": (diag.get("alerts") or [])[:12],
            "recent_runs": (diag.get("recent_runs") or [])[:1],
        }
        text = json.dumps(safe_fallback, ensure_ascii=False)
    return text


def _fold_tool_content_to_digest(content: str) -> str:
    """层 2 上下文保护：将早期轮次的冗长工具 JSON 折叠成 1 行摘要。"""
    if len(content) <= 280 or content.startswith("[已折叠]"):
        return content
    try:
        obj = json.loads(content)
        if isinstance(obj, dict):
            summary = obj.get("summary") or (obj.get("diagnosis") or {}).get("summary") or {}
            parts = []
            for k in ("ok", "applied", "backup_id", "health", "route_id", "map_id"):
                if k in obj:
                    parts.append(f"{k}={obj[k]}")
            for k in ("valid", "error_count", "warning_count", "audit_count", "min_cruise_agl_m", "min_boundary_clr_m"):
                if k in summary:
                    parts.append(f"{k}={summary[k]}")
            if obj.get("guard_errors"):
                parts.append(f"guard_errors={len(obj['guard_errors'])}")
            if obj.get("diffs"):
                parts.append(f"diffs={len(obj['diffs'])}")
            if parts:
                return "[已折叠旧工具结果] " + ", ".join(parts)
    except Exception:
        pass
    return "[已折叠旧工具结果] " + content[:200] + "..."


def _find_safe_compact_split(llm_messages: list[dict[str, Any]], keep_recent: int = AUTO_COMPACT_KEEP_RECENT) -> int:
    """在保留最近 keep_recent 条的前提下，找到一个安全切分点，绝不把 assistant(tool_calls) 与其 tool 结果拆开。"""
    n = len(llm_messages)
    if n <= keep_recent + 2:
        return 0
    split = n - keep_recent
    # 向前挪动直到 split 不落在 role == "tool" 上，且前一条不是未配对的 assistant(tool_calls)
    while split > 0 and llm_messages[split].get("role") == "tool":
        split -= 1
    while split > 0 and llm_messages[split - 1].get("role") == "assistant" and llm_messages[split - 1].get("tool_calls"):
        split -= 1
    return split


def _deterministic_compact_fallback(prev_summary: str, older_msgs: list[dict[str, Any]]) -> str:
    """当模型摘要调用失败时的确定性兜底压缩，保证永不中断主对话。"""
    lines: list[str] = []
    if prev_summary.strip():
        lines.append(prev_summary.strip()[:900])
    for m in older_msgs:
        role = m.get("role")
        content = str(m.get("content") or "").strip()
        if role == "user" and content:
            lines.append(f"- 用户：{content.splitlines()[-1][:140]}")
        elif role == "tool" and content:
            lines.append(f"- 工具：{_fold_tool_content_to_digest(content)[:160]}")
        elif role == "assistant" and content:
            lines.append(f"- 助手：{content.replace(chr(10), ' ')[:160]}")
    merged = "\n".join(lines[-24:])
    return merged[:2400]


def compact_messages_for_context(messages: list[dict[str, Any]]) -> list[dict[str, Any]]:
    """保留系统提示词与最近对话；更早的工具结果自动折叠为 1 行摘要，确保完整保留 assistant/tool 配对。"""
    total_chars = sum(len(str(m.get("content") or "")) for m in messages)
    if len(messages) <= 1 + RECENT_KEEP_MESSAGES and total_chars <= MAX_CONTEXT_CHARS_SOFT:
        return messages

    cutoff = max(1, len(messages) - RECENT_KEEP_MESSAGES)
    compacted: list[dict[str, Any]] = []
    for idx, msg in enumerate(messages):
        if idx < cutoff and msg.get("role") == "tool" and isinstance(msg.get("content"), str):
            cloned = dict(msg)
            cloned["content"] = _fold_tool_content_to_digest(msg["content"])
            compacted.append(cloned)
        else:
            compacted.append(msg)
    return compacted


def default_openai_chat_completions(
    *,
    api_format: str = "openai_chat",
    base_url: str,
    api_key: str,
    model: str,
    messages: list[dict[str, Any]],
    tools: list[dict[str, Any]],
    reasoning_effort: str = "default",
    timeout_s: float = 90.0,
) -> dict[str, Any]:
    """统一委托到多协议原生适配层（支持 Chat Completions / Responses / Anthropic / Gemini）。"""
    return call_llm(
        api_format=api_format,
        base_url=base_url,
        api_key=api_key,
        model=model,
        messages=messages,
        tools=tools,
        reasoning_effort=reasoning_effort,
        timeout_s=timeout_s,
    )


def _summarize_tool_badge(name: str, args: dict[str, Any], result: dict[str, Any]) -> tuple[str, bool]:
    ok = result.get("ok", True) is not False and not result.get("error") and not result.get("guard_errors")
    rid = args.get("route_id") or ""
    mid = args.get("map_id") or ""
    if name == "inspect_environment_and_logs":
        failed = len(result.get("failed_gates") or [])
        return (f"检查环境与日志（{failed} 项门禁异常）" if failed else "检查环境与日志（门禁正常）"), ok and failed == 0
    if name == "list_routes":
        cnt = len(result.get("routes") or [])
        return f"读取路线列表 {mid}（{cnt} 条）", ok
    if name == "list_recent_runs":
        cnt = len(result.get("runs") or [])
        return f"读取最近巡航日志（{cnt} 条）", ok
    if name == "diagnose_route":
        health = result.get("health") or ""
        return f"体检 {rid}（{health}）", ok
    if name == "simulate_patch":
        diffs = len(result.get("diffs") or [])
        return f"模拟补丁 {rid}（{diffs} 处改动）", ok
    if name == "apply_patch":
        bak = result.get("backup_id") or ""
        return f"备份并保存 {rid}" + (f" · {bak[:15]}" if bak else ""), ok
    if name == "rollback_route":
        return f"回滚路线 {rid}", ok
    if name == "list_backups":
        cnt = len(result.get("backups") or [])
        return f"查看备份 {rid}（{cnt} 份）", ok
    if name == "run_single_route_test":
        el = result.get("elapsed_s")
        return f"实飞验证 {rid}" + (f"（{el}s）" if el else ""), ok
    if name == "run_batch_routes":
        total = result.get("total_routes") or 0
        el = result.get("elapsed_s")
        if result.get("waiting") is False and ok:
            return f"已启动批量巡航（{total} 条）", ok
        probs = len(result.get("problem_routes") or [])
        suffix = f"（{el}s，{probs} 条异常）" if el is not None else ""
        return f"批量巡航 {total} 条路线{suffix}", ok and probs == 0
    if name == "list_schedules":
        cnt = len(result.get("schedules") or [])
        return f"查看定时任务（{cnt} 个）", ok
    if name == "create_schedule":
        sch = result.get("schedule") or {}
        lbl = sch.get("trigger_label") or ""
        return f"创建定时任务 {lbl}".strip(), ok
    if name == "update_schedule":
        sch = result.get("schedule") or {}
        st = "启用" if sch.get("enabled") else "停用"
        return f"更新定时任务（{st}）", ok
    if name == "delete_schedule":
        return f"删除定时任务 {args.get('schedule_id') or ''}".strip(), ok
    if name == "get_daily_summary":
        return f"汇总每日战报" + (f"（{mid}）" if mid else "（全图）"), ok
    if name == "review_discovery":
        return f"标记发现状态（{args.get('status') or ''}）", ok
    if name == "generate_pending_route":
        cnt = result.get("generated_count", 0)
        return f"生成补扫路线 {mid}（{cnt} 条）", ok
    if name == "export_diagnostic_bundle":
        fn = result.get("filename") or ""
        return f"导出诊断包 {fn}".strip(), ok
    if name == "inspect_settings":
        warns = len(result.get("combination_warnings") or [])
        return f"检查 APAP 配置" + (f"（{warns} 项提醒）" if warns else "（正常）"), ok
    if name == "update_setting":
        if isinstance(args.get("updates"), list) and args["updates"]:
            n_ok = result.get("applied_count", 0)
            n_tot = result.get("total_count", len(args["updates"]))
            return f"批量更新配置（{n_ok}/{n_tot} 项）", ok
        if args.get("reset"):
            return f"恢复默认配置 {args.get('key') or ''}", ok
        return f"更新配置 {args.get('key') or ''}={args.get('value')}", ok
    if name == "check_updates_and_route_diff":
        upd = result.get("update") or {}
        tag = "有新版" if upd.get("has_update") else "版本与基线对比"
        return f"检查更新与路线差异（{tag}）", ok
    if name == "reset_route_to_official":
        return f"备份并重置官方路线 {rid}", ok
    return f"调用 {name}", ok


@dataclass
class ChatTurnState:
    chat_id: str
    title: str = "新对话"
    created_at: str = field(default_factory=lambda: datetime.now(timezone.utc).isoformat())
    updated_at: str = field(default_factory=lambda: datetime.now(timezone.utc).isoformat())
    status: str = "idle"  # idle | running | error
    error: str = ""
    current_action: str = ""
    routes_mutated_maps: list[str] = field(default_factory=list)
    context_summary: str = ""
    compaction_count: int = 0
    usage: dict[str, int] = field(default_factory=lambda: {"prompt_tokens": 0, "completion_tokens": 0, "total_tokens": 0})
    # 前端展示用的干净对话列表（user / assistant，每条 assistant 附带折叠后的 tool_steps）
    ui_messages: list[dict[str, Any]] = field(default_factory=list)
    # 模型内部完整 OpenAI messages（不含 system，每轮动态拼最新 system）
    llm_messages: list[dict[str, Any]] = field(default_factory=list)
    cancel_event: threading.Event = field(default_factory=threading.Event)

    def to_dict(self) -> dict[str, Any]:
        return {
            "chat_id": self.chat_id,
            "title": self.title,
            "created_at": self.created_at,
            "updated_at": self.updated_at,
            "status": self.status,
            "error": self.error,
            "current_action": self.current_action,
            "routes_mutated_maps": list(self.routes_mutated_maps),
            "compaction_count": self.compaction_count,
            "usage": dict(self.usage),
            "messages": copy.deepcopy(self.ui_messages),
        }

    def to_storage_dict(self) -> dict[str, Any]:
        # 持久化时清理 pending 标记，防止异常退出后重启卡在 loading
        clean_ui = []
        for m in self.ui_messages:
            cm = dict(m)
            cm["pending"] = False
            clean_ui.append(cm)
        return {
            "chat_id": self.chat_id,
            "title": self.title,
            "created_at": self.created_at,
            "updated_at": self.updated_at,
            "context_summary": self.context_summary,
            "compaction_count": self.compaction_count,
            "usage": dict(self.usage),
            "ui_messages": clean_ui,
            "llm_messages": copy.deepcopy(self.llm_messages),
        }

    @classmethod
    def from_storage_dict(cls, data: dict[str, Any]) -> "ChatTurnState":
        return cls(
            chat_id=str(data.get("chat_id") or "default"),
            title=str(data.get("title") or "历史对话"),
            created_at=str(data.get("created_at") or datetime.now(timezone.utc).isoformat()),
            updated_at=str(data.get("updated_at") or datetime.now(timezone.utc).isoformat()),
            context_summary=str(data.get("context_summary") or ""),
            compaction_count=int(data.get("compaction_count") or 0),
            usage={
                "prompt_tokens": int((data.get("usage") or {}).get("prompt_tokens") or 0),
                "completion_tokens": int((data.get("usage") or {}).get("completion_tokens") or 0),
                "total_tokens": int((data.get("usage") or {}).get("total_tokens") or 0),
            },
            ui_messages=list(data.get("ui_messages") or []),
            llm_messages=list(data.get("llm_messages") or []),
        )


def _safe_chat_id(chat_id: str) -> str:
    cleaned = "".join(c for c in (chat_id or "") if c.isalnum() or c in ("_", "-"))[:48]
    return cleaned or "default"


class RouteDoctorService:
    """多轮对话式 APAP AI 助手服务（支持本地历史会话持久化 + 单条体检、备份与回滚）。"""

    def __init__(
        self,
        *,
        api: Any,
        data_root: Path,
        resource_root: Path,
        readonly: bool = False,
        llm_client: Callable[..., dict[str, Any]] | None = None,
        on_routes_changed: Callable[[str], None] | None = None,
    ):
        self.api = api
        self.data_root = Path(data_root)
        self.resource_root = Path(resource_root)
        self.readonly = readonly
        self.config_store = RouteDoctorConfigStore(self.data_root, readonly=readonly)
        self.llm_client = llm_client or default_openai_chat_completions
        self.on_routes_changed = on_routes_changed
        self._lock = threading.RLock()
        self._chats_dir = self.data_root / "configs" / "ai_chats"
        self._chats: dict[str, ChatTurnState] = {}
        self._load_persisted_chats()

    def _chat_file(self, chat_id: str) -> Path:
        return self._chats_dir / f"{_safe_chat_id(chat_id)}.json"

    def _load_persisted_chats(self) -> None:
        if self._chats_dir.is_dir():
            for fp in sorted(self._chats_dir.glob("*.json"), key=lambda p: p.stat().st_mtime, reverse=True)[:40]:
                try:
                    raw = json.loads(fp.read_text(encoding="utf-8"))
                    if isinstance(raw, dict):
                        st = ChatTurnState.from_storage_dict(raw)
                        self._chats[st.chat_id] = st
                except Exception:
                    continue
        if not self._chats:
            self._chats["default"] = ChatTurnState(chat_id="default")

    def _save_chat(self, chat: ChatTurnState) -> None:
        if self.readonly:
            return
        with self._lock:
            # 防止已被删除或重置的旧 worker 写回复活旧会话
            if self._chats.get(chat.chat_id) is not chat:
                return
            payload = chat.to_storage_dict()
        try:
            self._chats_dir.mkdir(parents=True, exist_ok=True)
            fp = self._chat_file(chat.chat_id)
            tmp = fp.with_suffix(".json.tmp")
            tmp.write_text(json.dumps(payload, ensure_ascii=False, indent=2), encoding="utf-8")
            tmp.replace(fp)
        except Exception:
            pass

    def shutdown(self) -> None:
        """优雅关闭：向所有活跃会话发出取消信号。"""
        with self._lock:
            for c in self._chats.values():
                c.cancel_event.set()

    def _get_route(self, map_id: str, route_id: str) -> dict[str, Any]:
        store = self.api.route_store(map_id)
        routes = (store.get("route_store") or {}).get("routes") or store.get("routes") or []
        for r in routes:
            if (r.get("id") or r.get("route_id")) == route_id:
                return copy.deepcopy(r)
        raise KeyError(f"找不到航线：{map_id}/{route_id}")

    def _validate_fn(self, map_id: str, route: dict[str, Any]) -> dict[str, Any]:
        return self.api.inspect_route(map_id, route)

    def diagnose(self, map_id: str, route_id: str, *, include_logs: bool = True) -> dict[str, Any]:
        route = self._get_route(map_id, route_id)
        return diagnose_route(
            route,
            map_id,
            resource_root=self.resource_root,
            data_root=self.data_root,
            server_validate_fn=self._validate_fn,
            include_logs=include_logs,
        )

    def inspect_environment_and_logs(self, *, max_log_lines: int = 40) -> dict[str, Any]:
        """只读采集实时门禁（含分辨率/权限/窗口/素材）、运行时快照、资源状态与精简报错日志。"""
        limit = max(10, min(80, int(max_log_lines or 40)))
        gates_rows: list[dict[str, Any]] = []
        failed_gates: list[dict[str, Any]] = []
        if callable(getattr(self.api, "gates", None)):
            try:
                g = self.api.gates() or {}
                for row in g.get("rows") or []:
                    if isinstance(row, dict):
                        item = {"name": row.get("name"), "ok": bool(row.get("ok")), "text": row.get("text")}
                        gates_rows.append(item)
                        if not item["ok"]:
                            failed_gates.append(item)
            except Exception as exc:
                failed_gates.append({"name": "gates_error", "ok": False, "text": str(exc)})

        snapshot_summary: dict[str, Any] = {}
        runtime = getattr(self.api, "runtime", None)
        if runtime is not None and callable(getattr(runtime, "snapshot", None)):
            try:
                snap = runtime.snapshot() or {}
                info = snap.get("info") if isinstance(snap.get("info"), dict) else {}
                keep_info = {
                    k: info[k]
                    for k in ("截图后端", "截图等待(ms)", "截图帧龄(ms)", "截图回退原因", "面板速度", "饱食度", "当前航线", "当前航点", "WASD")
                    if k in info
                }
                snapshot_summary = {
                    "phase": snap.get("phase"),
                    "running": bool(snap.get("running")),
                    "paused": bool(snap.get("paused")),
                    "boot_error": snap.get("boot_error") or "",
                    "recovery_reason": snap.get("recovery_reason") or "",
                    "info": keep_info,
                }
            except Exception:
                pass

        missing_resources: list[dict[str, Any]] = []
        if callable(getattr(self.api, "environment", None)):
            try:
                env = self.api.environment() or {}
                for res in env.get("resources") or []:
                    if isinstance(res, dict) and res.get("status") not in ("ok", "ready", "present", True):
                        missing_resources.append({
                            "key": res.get("key"),
                            "label": res.get("label"),
                            "status": res.get("status"),
                        })
            except Exception:
                pass

        error_lines: list[str] = []
        tail_lines: list[str] = []
        if callable(getattr(self.api, "logs", None)):
            try:
                lr = self.api.logs() or {}
                text = str(((lr.get("data") or {}).get("text")) or "")
                all_lines = [ln.strip() for ln in text.splitlines() if ln.strip()]
                keywords = ("error", "warning", "exception", "traceback", "navigationerror", "分辨率", "dpi", "失焦", "焦点", "中断", "失败", "缺失", "拒绝", "超时")
                for ln in all_lines:
                    low = ln.lower()
                    if any(k in low for k in keywords):
                        error_lines.append(_sanitize_error_text(ln, 240))
                error_lines = error_lines[-(limit // 2):]
                tail_lines = [_sanitize_error_text(ln, 240) for ln in all_lines[-(limit // 2):]]
            except Exception:
                pass

        return {
            "ok": True,
            "gates": gates_rows,
            "failed_gates": failed_gates,
            "snapshot": snapshot_summary,
            "missing_resources": missing_resources[:12],
            "error_log_lines": error_lines,
            "recent_log_tail": tail_lines,
        }

    def list_routes_summary(self, map_id: str, *, quick_scan_only: bool = True) -> dict[str, Any]:
        from src.map.smooth_geometry_audit import audit_route_smooth_geometry
        store = self.api.route_store(map_id)
        routes = (store.get("route_store") or {}).get("routes") or store.get("routes") or []
        out = []
        for r in routes:
            rid = str(r.get("id") or r.get("route_id") or "")
            if quick_scan_only and not rid.startswith("qs-"):
                continue
            fds = audit_route_smooth_geometry(r)
            out.append({
                "id": rid,
                "name": r.get("name", ""),
                "waypoints": len(r.get("waypoints") or []),
                "format": "actions_v1" if r.get("actions_version") == 1 else "legacy",
                "audit_warnings": len(fds),
            })
        return {"ok": True, "map_id": map_id, "routes": out}

    def list_recent_runs(self, *, map_id: str | None = None, limit: int = 5) -> dict[str, Any]:
        ckpt_root = self.data_root / "checkpoints" / "short_full_patrol"
        if not ckpt_root.is_dir():
            return {"ok": True, "runs": []}
        limit = max(1, min(10, int(limit or 5)))
        dirs = []
        for d in ckpt_root.iterdir():
            sp = d / "summary.json"
            if d.is_dir() and sp.is_file():
                try:
                    dirs.append((sp.stat().st_mtime, d))
                except OSError:
                    continue
        dirs.sort(key=lambda item: item[0], reverse=True)
        runs = []
        for _, d in dirs[:25]:
            if len(runs) >= limit:
                break
            try:
                sm = json.loads((d / "summary.json").read_text(encoding="utf-8"))
            except Exception:
                continue
            mid = sm.get("map_id")
            if map_id and mid != map_id:
                continue
            status_str = str(sm.get("status") or "")
            is_abnormal = "complete" not in status_str.lower()
            cur_route = sm.get("current_route") if isinstance(sm.get("current_route"), dict) else {}
            route_source = sm.get("route_source") if isinstance(sm.get("route_source"), dict) else {}
            sel_routes = (
                (sm.get("task_config") or {}).get("selected_routes")
                or route_source.get("route_ids")
                or []
            )
            failed_rows = [
                {"route_id": r.get("route_id"), "status": r.get("status")}
                for r in (sm.get("routes_failed") or [])
                if isinstance(r, dict)
            ]
            row: dict[str, Any] = {
                "run_id": d.name,
                "map_id": mid,
                "finished_at": _format_local_time(sm.get("finished_at")),
                "status": status_str,
                "stage": sm.get("stage"),
                "current_route": cur_route.get("route_id"),
                "minimap_icon_mask": sm.get("minimap_icon_mask"),
                "selected_routes": sel_routes,
                "routes_failed": failed_rows,
                "skipped_routes": sm.get("skipped_routes") or [],
                "special_discoveries": len(sm.get("special_discoveries") or []),
            }
            if is_abnormal:
                raw_tp = sm.get("tp_character_heading_evidence")
                if isinstance(raw_tp, dict):
                    row["tp_heading_evidence"] = {
                        k: raw_tp.get(k)
                        for k in ("heading", "score", "direction_margin", "source", "reason", "method")
                        if k in raw_tp
                    }
                res_pf = sm.get("resolution_preflight")
                if isinstance(res_pf, dict):
                    row["resolution_preflight"] = {"actual": res_pf.get("actual"), "ok": res_pf.get("ok")}
            runs.append(row)
        return {"ok": True, "runs": runs}

    def list_backups(self, map_id: str, route_id: str) -> list[dict[str, Any]]:
        return list_route_backups(self.data_root, map_id, route_id)

    def rollback(self, map_id: str, route_id: str, backup_id: str | None = None) -> dict[str, Any]:
        if self.readonly:
            raise RuntimeError("只读模拟模式下不支持写入/回滚路线")
        if not backup_id:
            items = list_route_backups(self.data_root, map_id, route_id, limit=1)
            if not items:
                raise FileNotFoundError(f"找不到 {route_id} 的可回滚备份")
            backup_id = items[0]["backup_id"]
        restored = load_route_backup(self.data_root, map_id, route_id, backup_id)
        save_res = self.api.save_routes(map_id, restored, activate=True)
        if isinstance(save_res, dict) and save_res.get("ok") is False:
            raise RuntimeError(str(save_res.get("error") or "保存回滚路线失败"))
        if self.on_routes_changed:
            try:
                self.on_routes_changed(map_id)
            except Exception:
                pass
        diag = diagnose_route(
            restored,
            map_id,
            resource_root=self.resource_root,
            data_root=self.data_root,
            server_validate_fn=self._validate_fn,
            include_logs=False,
        )
        return {"ok": True, "backup_id": backup_id, "diagnosis": diag}

    # ── 多轮对话 API（持久化到 <data_root>/configs/ai_chats/）───

    def list_chats(self) -> list[dict[str, Any]]:
        with self._lock:
            items = sorted(self._chats.values(), key=lambda c: c.updated_at, reverse=True)
            return [
                {
                    "chat_id": c.chat_id,
                    "title": c.title,
                    "updated_at": c.updated_at,
                    "message_count": len(c.ui_messages),
                    "status": c.status,
                }
                for c in items
            ]

    def create_chat(self) -> dict[str, Any]:
        with self._lock:
            cid = f"chat-{datetime.now(timezone.utc).strftime('%Y%m%d-%H%M%S')}-{uuid4().hex[:4]}"
            chat = ChatTurnState(chat_id=cid)
            self._chats[cid] = chat
            self._save_chat(chat)
            return chat.to_dict()

    def delete_chat(self, chat_id: str) -> dict[str, Any]:
        cid = _safe_chat_id(chat_id)
        with self._lock:
            old = self._chats.pop(cid, None)
            if old is not None:
                old.cancel_event.set()
            fp = self._chat_file(cid)
            if not self.readonly and fp.is_file():
                try:
                    fp.unlink()
                except OSError:
                    pass
            if not self._chats:
                self._chats["default"] = ChatTurnState(chat_id="default")
            latest = sorted(self._chats.values(), key=lambda c: c.updated_at, reverse=True)[0]
            return latest.to_dict()

    def get_chat(self, chat_id: str = "") -> dict[str, Any]:
        with self._lock:
            if not chat_id or chat_id == "latest":
                latest = sorted(self._chats.values(), key=lambda c: c.updated_at, reverse=True)[0]
                return latest.to_dict()
            cid = _safe_chat_id(chat_id)
            chat = self._chats.get(cid)
            if chat is None:
                if cid == "default":
                    chat = ChatTurnState(chat_id=cid)
                    self._chats[cid] = chat
                else:
                    raise KeyError(cid)
            return chat.to_dict()

    def reset_chat(self, chat_id: str = "default") -> dict[str, Any]:
        cid = _safe_chat_id(chat_id)
        with self._lock:
            old = self._chats.get(cid)
            if old is not None:
                old.cancel_event.set()
            fresh = ChatTurnState(chat_id=cid)
            self._chats[cid] = fresh
            self._save_chat(fresh)
            return fresh.to_dict()

    def cancel_chat(self, chat_id: str = "default") -> dict[str, Any]:
        cid = _safe_chat_id(chat_id)
        with self._lock:
            chat = self._chats.get(cid)
            if chat is None:
                raise KeyError(cid)
            chat.cancel_event.set()
            if chat.status == "running":
                chat.current_action = "正在中止…"
            return chat.to_dict()

    def list_available_models(self) -> list[str]:
        cfg = self.config_store.load()
        return fetch_available_models(
            base_url=str(cfg.get("base_url") or ""),
            api_key=str(cfg.get("api_key") or ""),
            api_format=str(cfg.get("api_format") or "openai_chat"),
        )

    def send_message(
        self,
        text: str,
        *,
        chat_id: str = "default",
        context_map_id: str = "",
        context_route_id: str = "",
        model_override: str = "",
        reasoning_effort_override: str = "",
        sync: bool = False,
    ) -> dict[str, Any]:
        msg_text = (text or "").strip()
        if not msg_text:
            raise ValueError("请输入你想让 AI 处理的内容。")

        cfg = self.config_store.load()
        if model_override.strip():
            cfg["model"] = model_override.strip()
        if reasoning_effort_override.strip() in VALID_REASONING_EFFORTS:
            cfg["reasoning_effort"] = reasoning_effort_override.strip()
        base_url = str(cfg.get("base_url") or "").strip()
        api_key = str(cfg.get("api_key") or "").strip()
        is_local = base_url.startswith("http://127.0.0.1") or base_url.startswith("http://localhost")
        if not api_key and not is_local and self.llm_client is default_openai_chat_completions:
            raise ValueError("请先点击右上角「API 配置」填入你的 API Key。")

        cid = _safe_chat_id(chat_id)
        with self._lock:
            chat = self._chats.get(cid)
            if chat is None:
                chat = ChatTurnState(chat_id=cid)
                self._chats[cid] = chat
            if chat.status == "running":
                raise RuntimeError("AI 正在处理上一条指令，请等待完成或先点击停止。")
            chat.cancel_event.clear()
            chat.status = "running"
            chat.error = ""
            chat.current_action = "正在思考…"
            chat.routes_mutated_maps = []
            now_iso = datetime.now(timezone.utc).isoformat()
            if not chat.ui_messages:
                chat.title = msg_text.replace("\n", " ")[:28]
            chat.updated_at = now_iso
            chat.ui_messages.append({
                "id": uuid4().hex[:10],
                "role": "user",
                "content": msg_text,
                "at": now_iso,
            })
            # 附带当前界面所在地图/选中路线上下文提示，方便用户直接说「修当前这条」
            llm_user_text = msg_text
            if context_map_id or context_route_id:
                ctx_bits = []
                if context_map_id:
                    ctx_bits.append(f"当前地图={context_map_id}")
                if context_route_id:
                    ctx_bits.append(f"当前选中路线={context_route_id}")
                llm_user_text = f"[界面上下文: {', '.join(ctx_bits)}]\n{msg_text}"
            chat.llm_messages.append({"role": "user", "content": llm_user_text})

            assistant_ui = {
                "id": uuid4().hex[:10],
                "role": "assistant",
                "content": "",
                "tools": [],
                "at": now_iso,
                "pending": True,
            }
            chat.ui_messages.append(assistant_ui)
            self._save_chat(chat)

        if sync:
            self._run_turn(chat, assistant_ui, cfg)
        else:
            t = threading.Thread(
                target=self._run_turn,
                args=(chat, assistant_ui, cfg),
                daemon=True,
                name=f"apap-ai-{chat_id}",
            )
            t.start()
        return chat.to_dict()

    def _run_live_test(self, chat: ChatTurnState, map_id: str, route_id: str, timeout_seconds: int) -> dict[str, Any]:
        runtime = getattr(self.api, "runtime", None)
        if runtime is None:
            return {"ok": False, "error": "当前运行时不支持实飞验证"}
        snap = runtime.snapshot()
        if snap.get("running") or snap.get("preparing"):
            return {"ok": False, "error": "当前已有巡航任务在运行，无法启动实飞验证"}

        timeout_s = max(120, min(600, int(timeout_seconds or 420)))
        poll_s = float(getattr(self, "_poll_interval_s", 3.0))
        chat.current_action = f"正在实飞验证 {route_id}…"

        sel_res = self.api.config_set("地图", map_id, patrol_routes=[route_id])
        if not sel_res.get("ok"):
            return {"ok": False, "error": f"切图/选线失败：{sel_res.get('error')}"}
        # 隔离多图选择，避免单条验证跑完误切到另一张图
        multi_res = self.api.config_set("_多图巡航航线", {map_id: [route_id]})
        if isinstance(multi_res, dict) and multi_res.get("ok") is False:
            return {"ok": False, "error": f"写入单图选择失败：{multi_res.get('error')}"}
        start_res = self.api.command("start", expected_patrol=(map_id, [route_id]))
        if not start_res.get("ok"):
            return {"ok": False, "error": f"启动实飞失败：{start_res.get('error')}"}

        started = False
        timed_out = False
        run_start_wall = time.time()
        t0 = time.monotonic()
        while time.monotonic() - t0 < timeout_s:
            if chat.cancel_event.is_set():
                try:
                    self.api.command("stop")
                except Exception:
                    pass
                return {"ok": False, "cancelled": True, "error": "用户已停止对话，已发送巡航停止指令"}
            time.sleep(poll_s)
            cur = runtime.snapshot()
            info = cur.get("info") or {}
            wp = info.get("当前航点") or ""
            chat.current_action = f"实飞验证 {route_id}（{wp} · {int(time.monotonic() - t0)}s）"
            if cur.get("running") or cur.get("preparing"):
                started = True
            elif started or (time.monotonic() - t0) >= max(poll_s * 3.0, 15.0):
                break
        else:
            timed_out = True

        elapsed = round(time.monotonic() - t0, 1)
        runs = summarize_latest_route_runs(
            self.data_root,
            map_id,
            route_id,
            resource_root=self.resource_root,
            max_runs=1,
            min_mtime=run_start_wall - 2.0,
        )
        ok_flag = not timed_out and (started or bool(runs))
        out: dict[str, Any] = {
            "ok": ok_flag,
            "started": started,
            "timed_out": timed_out,
            "elapsed_s": elapsed,
            "latest_run": runs[0] if runs else None,
        }
        if timed_out:
            out["error"] = f"单条实飞等待超时（{timeout_s}s）"
        elif not ok_flag:
            out["error"] = "未检测到实飞进入运行状态，请检查门禁或巡航日志"
        return out

    def _resolve_batch_plan(self, args: dict[str, Any]) -> list[tuple[str, list[str]]]:
        raw_plan = args.get("plan")
        items: list[dict[str, Any]] = []
        if isinstance(raw_plan, list) and raw_plan:
            for entry in raw_plan:
                if isinstance(entry, dict) and entry.get("map_id"):
                    items.append(entry)
        elif args.get("map_id"):
            items.append({"map_id": args.get("map_id"), "route_ids": args.get("route_ids")})

        if not items:
            raise ValueError("请提供 plan 或 map_id 指定要批量执行的地图与路线")

        resolved: list[tuple[str, list[str]]] = []
        seen_maps: set[str] = set()
        for entry in items:
            mid = str(entry.get("map_id") or "").strip()
            if mid not in ("sprout_valley", "felis"):
                raise ValueError(f"不支持的地图 ID：{mid}")
            if mid in seen_maps:
                continue
            seen_maps.add(mid)

            store = self.api.route_store(mid)
            routes = (store.get("route_store") or {}).get("routes") or store.get("routes") or []
            all_ids = [str(r.get("id") or r.get("route_id") or "") for r in routes]
            all_id_set = set(all_ids)
            qs_ids = [rid for rid in all_ids if rid.startswith("qs-")]

            req_rids = entry.get("route_ids")
            if isinstance(req_rids, list) and req_rids:
                rids = [str(r).strip() for r in req_rids if isinstance(r, str) and str(r).strip()]
                missing = [r for r in rids if r not in all_id_set]
                if missing:
                    raise ValueError(f"地图 {mid} 中不存在以下路线：{', '.join(missing)}")
            else:
                rids = qs_ids or all_ids
            if not rids:
                raise ValueError(f"地图 {mid} 下没有可执行的路线")
            resolved.append((mid, rids))
        return resolved

    def _run_batch_routes(self, chat: ChatTurnState, args: dict[str, Any]) -> dict[str, Any]:
        runtime = getattr(self.api, "runtime", None)
        if runtime is None:
            return {"ok": False, "error": "当前运行时不支持批量实飞"}
        snap = runtime.snapshot()
        if snap.get("running") or snap.get("preparing"):
            return {"ok": False, "error": "当前已有巡航任务在运行，请先停止后再发起批量巡航"}

        resolved_plan = self._resolve_batch_plan(args)
        total_routes = sum(len(rids) for _, rids in resolved_plan)
        first_mid, first_rids = resolved_plan[0]
        multi_sel = {mid: list(rids) for mid, rids in resolved_plan}

        wait_flag = args.get("wait_for_completion")
        wait_for_completion = True if wait_flag is None else bool(wait_flag)
        default_timeout = max(600, min(5400, total_routes * 360))
        timeout_s = max(180, min(7200, int(args.get("timeout_seconds") or default_timeout)))
        poll_s = float(getattr(self, "_poll_interval_s", 3.0))

        plan_summary = [{"map_id": mid, "route_ids": rids, "count": len(rids)} for mid, rids in resolved_plan]
        chat.current_action = f"正在启动批量巡航（{len(resolved_plan)} 张图 · 共 {total_routes} 条路线）…"

        sel_res = self.api.config_set("地图", first_mid, patrol_routes=first_rids)
        if not sel_res.get("ok"):
            return {"ok": False, "error": f"切图/选线失败：{sel_res.get('error')}"}
        multi_res = self.api.config_set("_多图巡航航线", multi_sel)
        if isinstance(multi_res, dict) and multi_res.get("ok") is False:
            return {"ok": False, "error": f"设置多图巡航航线失败：{multi_res.get('error')}"}

        start_res = self.api.command("start", expected_patrol=(first_mid, first_rids))
        if not start_res.get("ok"):
            return {"ok": False, "error": f"启动批量巡航失败：{start_res.get('error')}"}

        if not wait_for_completion:
            # 确认任务已进入 running/preparing 即返回，不阻塞对话
            t_wait = time.monotonic()
            confirm_window = min(12.0, max(poll_s * 3.0, 0.05))
            launched = False
            while time.monotonic() - t_wait < confirm_window:
                cur = runtime.snapshot()
                if cur.get("running") or cur.get("preparing"):
                    launched = True
                    break
                time.sleep(min(poll_s, 1.0))
            return {
                "ok": True,
                "launched": launched,
                "waiting": False,
                "cross_map": len(resolved_plan) >= 2,
                "total_routes": total_routes,
                "plan": plan_summary,
                "message": "已启动批量巡航，任务在后台继续执行；完成后可让我复核本次日志。",
            }

        started = False
        timed_out = False
        run_start_wall = time.time()
        t0 = time.monotonic()
        while time.monotonic() - t0 < timeout_s:
            if chat.cancel_event.is_set():
                try:
                    self.api.command("stop")
                except Exception:
                    pass
                return {
                    "ok": False,
                    "cancelled": True,
                    "total_routes": total_routes,
                    "elapsed_s": round(time.monotonic() - t0, 1),
                    "error": "用户已停止对话，已发送巡航停止指令",
                }
            time.sleep(poll_s)
            cur = runtime.snapshot()
            info = cur.get("info") or {}
            prog = info.get("航线进度") or ""
            wp = info.get("当前航点") or ""
            cur_map = (cur.get("config") or {}).get("地图") or first_mid
            progress_bits = " · ".join(x for x in (str(cur_map), str(prog), str(wp)) if x)
            chat.current_action = f"批量巡航中（{progress_bits} · {int(time.monotonic() - t0)}s）"
            if cur.get("running") or cur.get("preparing"):
                started = True
            elif started or (time.monotonic() - t0) >= max(poll_s * 3.0, 15.0):
                break
        else:
            timed_out = True

        elapsed = round(time.monotonic() - t0, 1)
        per_route: list[dict[str, Any]] = []
        problem_routes: list[str] = []
        for mid, rids in resolved_plan:
            for rid in rids:
                runs = summarize_latest_route_runs(
                    self.data_root,
                    mid,
                    rid,
                    resource_root=self.resource_root,
                    max_runs=1,
                    min_mtime=run_start_wall - 2.0,
                )
                latest = runs[0] if runs else None
                attempts = (latest or {}).get("attempts") or []
                att = attempts[-1] if attempts else None
                skip_reason = (latest or {}).get("skipped_route_reason")
                failed_status = (latest or {}).get("failed_route_status")
                pre_takeoff_fail = bool((latest or {}).get("pre_takeoff_failure"))
                stucks = (att or {}).get("stucks") or []
                vstucks = (att or {}).get("vertical_stucks") or []
                skips = (att or {}).get("skipped_waypoints") or []
                abn_anchors = (att or {}).get("abnormal_anchors") or []
                incomplete = bool((att or {}).get("incomplete")) if att else True
                has_issue = bool(
                    skip_reason or failed_status or pre_takeoff_fail or stucks or vstucks or skips or abn_anchors or incomplete
                )
                if has_issue:
                    problem_routes.append(f"{mid}/{rid}")
                row: dict[str, Any] = {
                    "map_id": mid,
                    "route_id": rid,
                    "ran": att is not None or pre_takeoff_fail,
                    "run_id": (latest or {}).get("run_id"),
                    "passed": (att or {}).get("passed_waypoints", 0) if att else 0,
                    "total": (att or {}).get("total_waypoints", 0) if att else 0,
                    "duration_s": (att or {}).get("duration_s", 0.0) if att else 0.0,
                    "ok": not has_issue,
                }
                if pre_takeoff_fail:
                    row["pre_takeoff_error"] = (latest or {}).get("batch_status")
                    if (latest or {}).get("tp_heading_evidence"):
                        row["tp_heading_evidence"] = (latest or {}).get("tp_heading_evidence")
                if failed_status:
                    row["failed_route_status"] = failed_status
                if skip_reason:
                    row["skipped_route_reason"] = skip_reason
                if stucks:
                    row["stucks"] = stucks[:3]
                if vstucks:
                    row["vertical_stucks"] = vstucks[:3]
                if skips:
                    row["skipped_waypoints"] = skips[:3]
                if abn_anchors:
                    row["abnormal_anchors"] = abn_anchors[:3]
                per_route.append(row)

        return {
            "ok": not timed_out,
            "timed_out": timed_out,
            "waiting": True,
            "cross_map": len(resolved_plan) >= 2,
            "total_routes": total_routes,
            "elapsed_s": elapsed,
            "plan": plan_summary,
            "problem_routes": problem_routes,
            "results": per_route,
        }

    def _maybe_auto_compact(
        self,
        chat: ChatTurnState,
        cfg: dict[str, Any],
        *,
        assistant_ui: dict[str, Any] | None = None,
        force: bool = False,
        trigger_messages: int = AUTO_COMPACT_TRIGGER_MESSAGES,
        trigger_chars: int = AUTO_COMPACT_TRIGGER_CHARS,
    ) -> bool:
        """长对话自动滚动摘要压缩：在安全边界压缩旧历史为精简中文摘要，绝不拆散 tool_calls 配对。"""
        total_chars = sum(len(str(m.get("content") or "")) for m in chat.llm_messages)
        if not force and len(chat.llm_messages) < trigger_messages and total_chars < trigger_chars:
            return False

        split = _find_safe_compact_split(chat.llm_messages, keep_recent=AUTO_COMPACT_KEEP_RECENT)
        if split < 2:
            return False

        older = chat.llm_messages[:split]
        recent = chat.llm_messages[split:]
        chat.current_action = "正在自动压缩历史上下文…"

        # 把旧消息整理成干净的纯文本喂给摘要模型（绝不带 tools，避免再次触发工具调用）
        transcript_lines: list[str] = []
        if chat.context_summary.strip():
            transcript_lines.append(f"【既有历史摘要】\n{chat.context_summary.strip()}\n")
        transcript_lines.append("【新增待压缩对话】")
        for m in older:
            role = m.get("role")
            content = str(m.get("content") or "").strip()
            if role == "user":
                transcript_lines.append(f"用户: {content[:500]}")
            elif role == "assistant":
                tcs = [((tc.get("function") or {}).get("name") or "") for tc in (m.get("tool_calls") or [])]
                suffix = f" [调用工具: {', '.join(tcs)}]" if tcs else ""
                transcript_lines.append(f"助手: {content[:500]}{suffix}")
            elif role == "tool":
                transcript_lines.append(f"工具返回: {_fold_tool_content_to_digest(content)[:400]}")
        digest_input = "\n".join(transcript_lines)[:16000]

        new_summary = ""
        try:
            resp = self.llm_client(
                api_format=str(cfg.get("api_format") or "openai_chat"),
                base_url=str(cfg.get("base_url") or DEFAULT_CONFIG["base_url"]),
                api_key=str(cfg.get("api_key") or ""),
                model=str(cfg.get("model") or DEFAULT_CONFIG["model"]),
                messages=[
                    {"role": "system", "content": COMPACTION_SYSTEM_PROMPT},
                    {"role": "user", "content": digest_input},
                ],
                tools=[],
                reasoning_effort="none",
            )
            usage = resp.get("usage") or {}
            for k in ("prompt_tokens", "completion_tokens", "total_tokens"):
                if isinstance(usage.get(k), int):
                    chat.usage[k] += int(usage[k])
            choices = resp.get("choices") or []
            if choices:
                new_summary = str((choices[0].get("message") or {}).get("content") or "").strip()
        except Exception:
            new_summary = ""

        if not new_summary:
            new_summary = _deterministic_compact_fallback(chat.context_summary, older)

        chat.context_summary = new_summary[:3000]
        chat.llm_messages = recent
        chat.compaction_count += 1
        self._save_chat(chat)
        if assistant_ui is not None:
            assistant_ui.setdefault("tools", []).append({
                "name": "auto_compact",
                "label": f"自动压缩上下文（压缩 {split} 条旧消息）",
                "ok": True,
            })
        return True

    def compact_chat_now(self, chat_id: str = "default") -> dict[str, Any]:
        cid = _safe_chat_id(chat_id)
        with self._lock:
            chat = self._chats.get(cid)
            if chat is None:
                raise KeyError(cid)
            if chat.status == "running":
                raise RuntimeError("AI 正在回复中，请稍后再压缩。")
            chat.status = "running"
            chat.current_action = "正在手动压缩历史上下文…"
        try:
            cfg = self.config_store.load()
            compacted = self._maybe_auto_compact(chat, cfg, force=True)
        finally:
            with self._lock:
                chat.current_action = ""
                if chat.status == "running":
                    chat.status = "idle"
        return {"ok": True, "compacted": compacted, "chat": chat.to_dict()}

    def list_tools(self) -> list[dict[str, Any]]:
        """返回完整工具 Schema 清单（供内置 AI 助手与外部 Agent 共用发现）。"""
        return _build_chat_tools(self.readonly)

    def execute_tool(
        self,
        name: str,
        args: dict[str, Any] | None = None,
        *,
        chat: ChatTurnState | None = None,
    ) -> dict[str, Any]:
        """统一受控工具分发器：内置 Agent 与外部 Agent HTTP 接口共用同一白名单与安全护栏。"""
        if not isinstance(args, dict):
            return {"ok": False, "error": "工具参数必须是 JSON 对象"}
        active_chat = chat if chat is not None else ChatTurnState(chat_id="external")

        if name == "inspect_environment_and_logs":
            return self.inspect_environment_and_logs(max_log_lines=int(args.get("max_log_lines") or 40))
        if name == "list_routes":
            return self.list_routes_summary(
                str(args.get("map_id") or "sprout_valley"),
                quick_scan_only=bool(args.get("quick_scan_only", True)),
            )
        if name == "list_recent_runs":
            return self.list_recent_runs(
                map_id=args.get("map_id"),
                limit=int(args.get("limit") or 5),
            )
        if name == "diagnose_route":
            return self.diagnose(
                str(args["map_id"]),
                str(args["route_id"]),
                include_logs=bool(args.get("include_logs", True)),
            )
        if name == "simulate_patch":
            mid, rid = str(args["map_id"]), str(args["route_id"])
            cur = self._get_route(mid, rid)
            patched, diffs, guard_errors = apply_patch_to_route_copy(
                cur, args, map_id=mid, resource_root=self.resource_root, allow_xy_nudge=True
            )
            diag = diagnose_route(
                patched,
                mid,
                resource_root=self.resource_root,
                data_root=self.data_root,
                server_validate_fn=self._validate_fn,
                include_logs=False,
            )
            return {
                "ok": not guard_errors and bool(diag["summary"]["valid"]),
                "guard_errors": guard_errors,
                "diffs": diffs,
                "diagnosis": diag,
            }
        if name == "apply_patch":
            if self.readonly:
                return {"ok": False, "applied": False, "error": "当前为只读模式，无法写入路线"}
            mid, rid = str(args["map_id"]), str(args["route_id"])
            cur = self._get_route(mid, rid)
            orig_diag = diagnose_route(
                cur,
                mid,
                resource_root=self.resource_root,
                data_root=self.data_root,
                server_validate_fn=self._validate_fn,
                include_logs=False,
            )
            patched, diffs, guard_errors = apply_patch_to_route_copy(
                cur, args, map_id=mid, resource_root=self.resource_root, allow_xy_nudge=True
            )
            if guard_errors:
                return {"ok": False, "applied": False, "guard_errors": guard_errors}
            diag = diagnose_route(
                patched,
                mid,
                resource_root=self.resource_root,
                data_root=self.data_root,
                server_validate_fn=self._validate_fn,
                include_logs=False,
            )
            if not diag["summary"]["valid"]:
                return {"ok": False, "applied": False, "error": "服务端校验未通过，拒绝保存", "diagnosis": diag}
            if diag["summary"]["error_count"] > orig_diag["summary"]["error_count"]:
                return {"ok": False, "applied": False, "error": "补丁引入了新的 3D 地形/边界严重错误，拒绝保存", "diagnosis": diag}
            if diag["summary"]["audit_count"] > orig_diag["summary"]["audit_count"]:
                return {"ok": False, "applied": False, "error": "补丁引入了新的平滑几何告警，拒绝保存", "diagnosis": diag}
            bak = backup_route(self.data_root, mid, cur, note=str(args.get("summary") or "AI 助手自动修复"))
            save_res = self.api.save_routes(mid, patched, activate=True)
            if isinstance(save_res, dict) and save_res.get("ok") is False:
                return {"ok": False, "applied": False, "error": str(save_res.get("error") or "保存路线失败")}
            if mid not in active_chat.routes_mutated_maps:
                active_chat.routes_mutated_maps.append(mid)
            if self.on_routes_changed:
                try:
                    self.on_routes_changed(mid)
                except Exception:
                    pass
            return {
                "ok": True,
                "applied": True,
                "backup_id": bak["backup_id"],
                "diffs": diffs,
                "diagnosis": diag,
            }
        if name == "list_backups":
            return {"ok": True, "backups": self.list_backups(str(args["map_id"]), str(args["route_id"]))}
        if name == "rollback_route":
            mid, rid = str(args["map_id"]), str(args["route_id"])
            res = self.rollback(mid, rid, args.get("backup_id"))
            if mid not in active_chat.routes_mutated_maps:
                active_chat.routes_mutated_maps.append(mid)
            return res
        if name == "run_single_route_test":
            if self.readonly:
                return {"ok": False, "error": "只读模式不支持实飞"}
            return self._run_live_test(
                active_chat,
                str(args["map_id"]),
                str(args["route_id"]),
                int(args.get("timeout_seconds") or 420),
            )
        if name == "run_batch_routes":
            if self.readonly:
                return {"ok": False, "error": "只读模式不支持实飞"}
            return self._run_batch_routes(active_chat, args)
        if name == "list_schedules":
            sched_fn = getattr(self.api, "patrol_scheduler", None)
            if not callable(sched_fn):
                return {"ok": False, "error": "定时调度服务未就绪"}
            return {
                "ok": True,
                "now": datetime.now().astimezone().strftime("%Y-%m-%d %H:%M:%S"),
                "schedules": sched_fn().list_schedules(),
            }
        if name == "create_schedule":
            if self.readonly:
                return {"ok": False, "error": "只读模式不支持创建定时任务"}
            sched_fn = getattr(self.api, "patrol_scheduler", None)
            if not callable(sched_fn):
                return {"ok": False, "error": "定时调度服务未就绪"}
            item = sched_fn().create_schedule(args)
            return {"ok": True, "schedule": item}
        if name == "update_schedule":
            if self.readonly:
                return {"ok": False, "error": "只读模式不支持修改定时任务"}
            sched_fn = getattr(self.api, "patrol_scheduler", None)
            if not callable(sched_fn):
                return {"ok": False, "error": "定时调度服务未就绪"}
            sid = str(args.get("schedule_id") or "")
            patch = {k: v for k, v in args.items() if k != "schedule_id"}
            item = sched_fn().update_schedule(sid, patch)
            return {"ok": True, "schedule": item}
        if name == "delete_schedule":
            if self.readonly:
                return {"ok": False, "error": "只读模式不支持删除定时任务"}
            sched_fn = getattr(self.api, "patrol_scheduler", None)
            if not callable(sched_fn):
                return {"ok": False, "error": "定时调度服务未就绪"}
            sid = str(args.get("schedule_id") or "")
            sched_fn().delete_schedule(sid)
            return {"ok": True, "deleted": sid}
        if name == "get_daily_summary":
            return get_daily_summary(self.api, map_id=args.get("map_id"))
        if name == "review_discovery":
            return review_discovery(
                self.api,
                map_id=str(args.get("map_id") or ""),
                key=str(args.get("key") or ""),
                status=str(args.get("status") or ""),
                readonly=self.readonly,
            )
        if name == "generate_pending_route":
            mid = str(args.get("map_id") or "")
            res = generate_pending_route(
                self.api,
                map_id=mid,
                save_and_activate=bool(args.get("save_and_activate", False)),
                readonly=self.readonly,
                on_routes_changed=self.on_routes_changed,
            )
            if res.get("saved_and_activated") and mid not in active_chat.routes_mutated_maps:
                active_chat.routes_mutated_maps.append(mid)
            return res
        if name == "export_diagnostic_bundle":
            return export_diagnostic_bundle_tool(
                self.api,
                self.data_root,
                run_id=args.get("run_id"),
                run_ids=args.get("run_ids"),
                open_folder=bool(args.get("open_folder", True)),
                readonly=self.readonly,
            )
        if name == "inspect_settings":
            return inspect_settings(
                self.api,
                category=args.get("category"),
                keyword=args.get("keyword"),
            )
        if name == "update_setting":
            return update_setting(
                self.api,
                key=args.get("key"),
                value=args.get("value"),
                domain=args.get("domain"),
                map_id=args.get("map_id"),
                reset=bool(args.get("reset", False)),
                updates=args.get("updates") if isinstance(args.get("updates"), list) else None,
                readonly=self.readonly,
            )
        if name == "check_updates_and_route_diff":
            return check_updates_and_route_diff(
                self.api,
                self.data_root,
                self.resource_root,
                map_id=args.get("map_id"),
                check_github=bool(args.get("check_github", True)),
            )
        if name == "reset_route_to_official":
            mid = str(args.get("map_id") or "")
            res = reset_route_to_official(
                self.api,
                self.data_root,
                map_id=mid,
                route_id=str(args.get("route_id") or ""),
                readonly=self.readonly,
                on_routes_changed=self.on_routes_changed,
            )
            if res.get("ok") and mid not in active_chat.routes_mutated_maps:
                active_chat.routes_mutated_maps.append(mid)
            return res
        return {"ok": False, "error": f"拒绝调用未授权工具：{name}"}

    def _run_turn(self, chat: ChatTurnState, assistant_ui: dict[str, Any], cfg: dict[str, Any]) -> None:
        live_tests_this_turn = 0
        try:
            custom_prompt = str(cfg.get("custom_prompt") or "").strip()
            system_prompt = DEFAULT_SYSTEM_PROMPT
            if custom_prompt:
                system_prompt += f"\n\n用户自定义补充规则：\n{custom_prompt}"

            tools = self.list_tools()

            def dispatch_tool(name: str, args: dict[str, Any]) -> dict[str, Any]:
                nonlocal live_tests_this_turn
                if name in ("run_single_route_test", "run_batch_routes"):
                    if live_tests_this_turn >= MAX_LIVE_TESTS_PER_TURN:
                        return {"ok": False, "error": f"本轮实飞次数已达上限（{MAX_LIVE_TESTS_PER_TURN} 次）"}
                    live_tests_this_turn += 1
                return self.execute_tool(name, args, chat=chat)

            for step_i in range(1, MAX_STEPS_PER_TURN + 1):
                if chat.cancel_event.is_set():
                    assistant_ui["content"] = (assistant_ui["content"] or "") + "\n\n（已停止）"
                    return

                chat.current_action = f"第 {step_i} 步推理中…"
                self._maybe_auto_compact(chat, cfg, assistant_ui=assistant_ui)
                eff_system = system_prompt
                if chat.context_summary.strip():
                    eff_system += f"\n\n【此前历史对话自动压缩摘要（第 {chat.compaction_count} 次压缩）】\n{chat.context_summary.strip()}"
                full_msgs = [{"role": "system", "content": eff_system}, *chat.llm_messages]
                trimmed = compact_messages_for_context(full_msgs)

                resp = self.llm_client(
                    api_format=str(cfg.get("api_format") or "openai_chat"),
                    base_url=str(cfg.get("base_url") or DEFAULT_CONFIG["base_url"]),
                    api_key=str(cfg.get("api_key") or ""),
                    model=str(cfg.get("model") or DEFAULT_CONFIG["model"]),
                    messages=trimmed,
                    tools=tools,
                    reasoning_effort=str(cfg.get("reasoning_effort") or "default"),
                )

                usage = resp.get("usage") or {}
                for k in ("prompt_tokens", "completion_tokens", "total_tokens"):
                    if isinstance(usage.get(k), int):
                        chat.usage[k] += int(usage[k])

                choices = resp.get("choices") or []
                if not choices:
                    raise RuntimeError("AI 接口未返回有效回复")
                msg = choices[0].get("message") or {}
                text_out = str(msg.get("content") or "")
                tool_calls = msg.get("tool_calls") or []

                llm_assistant: dict[str, Any] = {"role": "assistant", "content": text_out}
                if tool_calls:
                    llm_assistant["tool_calls"] = tool_calls
                chat.llm_messages.append(llm_assistant)

                if text_out.strip():
                    assistant_ui["content"] = text_out

                if not tool_calls:
                    return

                for tc_idx, tc in enumerate(tool_calls):
                    fn_info = tc.get("function") or {}
                    tname = str(fn_info.get("name") or "")
                    call_id = str(tc.get("id") or f"call_{step_i}_{tc_idx}_{tname}")
                    if chat.cancel_event.is_set():
                        # 为批次中尚未执行的剩余 tool_call 补齐 cancelled 结果，确保下一轮消息配对完整
                        for rem_i, rem_tc in enumerate(tool_calls[tc_idx:], start=tc_idx):
                            rem_fn = (rem_tc.get("function") or {}).get("name") or ""
                            rem_id = str(rem_tc.get("id") or f"call_{step_i}_{rem_i}_{rem_fn}")
                            chat.llm_messages.append({
                                "role": "tool",
                                "tool_call_id": rem_id,
                                "content": json.dumps({"ok": False, "cancelled": True, "error": "用户已中止"}, ensure_ascii=False),
                            })
                        assistant_ui["content"] = (assistant_ui["content"] or "") + "\n\n（已停止）"
                        return

                    raw_args = fn_info.get("arguments")
                    parsed_args: dict[str, Any] = {}
                    arg_error: str | None = None
                    if raw_args is None or raw_args == "":
                        parsed_args = {}
                    elif isinstance(raw_args, dict):
                        parsed_args = raw_args
                    elif isinstance(raw_args, str):
                        try:
                            decoded = json.loads(raw_args)
                            if isinstance(decoded, dict):
                                parsed_args = decoded
                            else:
                                arg_error = "工具参数必须是 JSON 对象"
                        except Exception as parse_exc:
                            arg_error = f"工具参数 JSON 解析失败：{parse_exc}"
                    else:
                        arg_error = "工具参数格式无效"

                    chat.current_action = f"正在执行 {tname}…"
                    if arg_error is not None:
                        result = {"ok": False, "error": arg_error}
                    else:
                        try:
                            result = dispatch_tool(tname, parsed_args)
                        except Exception as tool_exc:
                            result = {"ok": False, "error": str(tool_exc)}

                    label, ok_flag = _summarize_tool_badge(tname, parsed_args, result)
                    assistant_ui["tools"].append({"name": tname, "label": label, "ok": ok_flag})

                    serialized = _truncate_tool_payload(tname, result)
                    chat.llm_messages.append({
                        "role": "tool",
                        "tool_call_id": call_id,
                        "content": serialized,
                    })

            if not assistant_ui["content"]:
                assistant_ui["content"] = "已完成多步工具调用（达到单轮步数上限），可继续发消息让我接着处理。"
        except Exception as exc:
            chat.status = "error"
            chat.error = str(exc)
            if not assistant_ui["content"]:
                assistant_ui["content"] = f"执行出错：{exc}"
        finally:
            assistant_ui["pending"] = False
            chat.current_action = ""
            chat.updated_at = datetime.now(timezone.utc).isoformat()
            if chat.status == "running":
                chat.status = "idle"
            self._save_chat(chat)
