"""离线单元测试：AI 路线医生（确定性体检 + 格式护栏 + 备份回滚 + 三层上下文保护 + 受控 Agent 闭环）。"""
from __future__ import annotations

import copy
import json
import math
import tempfile
import unittest
from pathlib import Path

from skibo.route_doctor import (
    apply_patch_to_route_copy,
    backup_route,
    diagnose_route,
    list_route_backups,
    load_route_backup,
)
from skibo.route_doctor_agent import (
    RouteDoctorConfigStore,
    RouteDoctorService,
    _truncate_tool_payload,
    compact_messages_for_context,
)

REPO_ROOT = Path(__file__).resolve().parent.parent
BASELINE_PATH = REPO_ROOT / "special_kibo_outputs" / "patrol_routes_baseline.json"


class _FakeApi:
    """最小内存假 Api，隔离测试 Agent 闭环与备份回滚，绝不碰真实磁盘路线。"""

    def __init__(self, map_id: str, route: dict):
        self.map_id = map_id
        self.routes = {route["id"]: copy.deepcopy(route)}
        self.saved_count = 0

    def route_store(self, mid: str):
        return {"ok": True, "route_store": {"routes": [copy.deepcopy(r) for r in self.routes.values()]}}

    def inspect_route(self, mid: str, route: dict):
        # 校验基本结构：legacy 0 秒不带 altitude_mode；v1 有 actions
        issues = []
        if route.get("actions_version") is None:
            for i, wp in enumerate(route.get("waypoints") or []):
                if wp.get("altitude_seconds", 0) == 0 and wp.get("altitude_mode") is not None:
                    issues.append({"code": "altitude_mode_value", "waypoint_index": i, "message": "0 秒时须省略 altitude_mode"})
        return {"ok": True, "valid": not issues, "issues": issues}

    def save_routes(self, mid: str, route: dict, activate: bool = False):
        self.routes[route["id"]] = copy.deepcopy(route)
        self.saved_count += 1
        return {"ok": True, "route": copy.deepcopy(route)}

    def gates(self):
        return {
            "ok": True,
            "rows": [
                {"name": "管理员权限", "ok": True, "text": "已获得"},
                {"name": "游戏画面 1920×1080", "ok": False, "text": "当前 1600×900，请切回 1920×1080"},
            ],
        }

    def environment(self):
        return {"resources": [{"key": "map_felis", "label": "弗里斯底图", "status": "missing"}]}

    def logs(self):
        return {"ok": True, "data": {"text": "INFO boot ok\nERROR NavigationError: 画面分辨率 1600x900 不匹配 1920x1080\nINFO idle"}}


class RouteDoctorDeterministicTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.baseline = json.loads(BASELINE_PATH.read_text(encoding="utf-8"))

    def test_diagnose_catches_felis_003_boundary_and_audit(self):
        r3 = copy.deepcopy(self.baseline["maps"]["felis"]["routes"]["qs-felis-003"])
        diag = diagnose_route(r3, "felis", resource_root=REPO_ROOT, include_logs=False)
        self.assertEqual(diag["health"], "error")
        self.assertGreaterEqual(diag["summary"]["audit_count"], 2)
        self.assertIsNotNone(diag["summary"]["min_boundary_clr_m"])
        self.assertLess(diag["summary"]["min_boundary_clr_m"], 2.0)
        codes = {a["code"] for a in diag["alerts"]}
        self.assertIn("envelope_geometry_risk", codes)

    def test_diagnose_catches_felis_006_ridge_collision(self):
        r6 = copy.deepcopy(self.baseline["maps"]["felis"]["routes"]["qs-felis-006"])
        diag = diagnose_route(r6, "felis", resource_root=REPO_ROOT, include_logs=False)
        self.assertEqual(diag["health"], "error")
        self.assertLess(diag["summary"]["min_cruise_agl_m"], 10.0)
        codes = {a["code"] for a in diag["alerts"]}
        self.assertIn("terrain_collision_risk", codes)

    def test_structural_and_format_guardrails(self):
        r6 = copy.deepcopy(self.baseline["maps"]["felis"]["routes"]["qs-felis-006"])
        orig_snapshot = copy.deepcopy(r6)

        # 1) v1 路线禁止混写 legacy 字段
        _, _, errs = apply_patch_to_route_copy(
            r6, {"waypoints": [{"index": 3, "altitude_seconds": 5.0, "altitude_mode": "stop"}]},
            map_id="felis", resource_root=REPO_ROOT,
        )
        self.assertTrue(any("actions_version=1" in e for e in errs))
        self.assertEqual(r6, orig_snapshot)

        # 2) 禁止越界索引（防止增删点）
        _, _, errs = apply_patch_to_route_copy(
            r6, {"waypoints": [{"index": 99, "actions": []}]},
            map_id="felis", resource_root=REPO_ROOT,
        )
        self.assertTrue(any("越界" in e for e in errs))

        # 3) w0 自动保留 takeoff
        patched, _, errs = apply_patch_to_route_copy(
            r6, {"waypoints": [{"index": 0, "actions": [{"kind": "ascend", "seconds": 4.0, "mode": "stop"}]}]},
            map_id="felis", resource_root=REPO_ROOT,
        )
        self.assertEqual(errs, [])
        self.assertEqual(patched["waypoints"][0]["actions"][0]["kind"], "takeoff")

        # 4) legacy 路线禁止写 actions，且 0 秒自动清掉 altitude_mode
        r3 = copy.deepcopy(self.baseline["maps"]["felis"]["routes"]["qs-felis-003"])
        _, _, errs = apply_patch_to_route_copy(
            r3, {"waypoints": [{"index": 4, "actions": []}]},
            map_id="felis", resource_root=REPO_ROOT,
        )
        self.assertTrue(any("legacy" in e for e in errs))

        patched3, _, errs3 = apply_patch_to_route_copy(
            r3, {"waypoints": [{"index": 6, "altitude_seconds": 0}]},
            map_id="felis", resource_root=REPO_ROOT,
        )
        self.assertEqual(errs3, [])
        self.assertNotIn("altitude_mode", patched3["waypoints"][6])

    def test_geometry_thresholds_and_non_finite(self):
        r3 = copy.deepcopy(self.baseline["maps"]["felis"]["routes"]["qs-felis-003"])
        w4 = r3["waypoints"][4]

        # 非有限数值拦截
        _, _, errs = apply_patch_to_route_copy(
            r3, {"waypoints": [{"index": 4, "x": float("nan"), "y": w4["y"]}]},
            map_id="felis", resource_root=REPO_ROOT,
        )
        self.assertTrue(any("有限数值" in e for e in errs))

        # 禁止 XY 微调时拦截
        _, _, errs = apply_patch_to_route_copy(
            r3, {"waypoints": [{"index": 4, "x": w4["x"] + 20.0, "y": w4["y"]}]},
            map_id="felis", resource_root=REPO_ROOT, allow_xy_nudge=False,
        )
        self.assertTrue(any("禁止修改 XY" in e for e in errs))

        # 超过 60m 上限拦截
        _, _, errs = apply_patch_to_route_copy(
            r3, {"waypoints": [{"index": 4, "x": w4["x"] + 300.0, "y": w4["y"]}]},
            map_id="felis", resource_root=REPO_ROOT, allow_xy_nudge=True,
        )
        self.assertTrue(any("超过安全上限" in e for e in errs))

    def test_backup_isolation_and_traversal_rejection(self):
        r6 = copy.deepcopy(self.baseline["maps"]["felis"]["routes"]["qs-felis-006"])
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            b1 = backup_route(root, "felis", r6, note="first")
            b2 = backup_route(root, "felis", r6, note="second")
            self.assertNotEqual(b1["backup_id"], b2["backup_id"])
            items = list_route_backups(root, "felis", "qs-felis-006")
            self.assertEqual(len(items), 2)
            loaded = load_route_backup(root, "felis", "qs-felis-006", b1["backup_id"])
            self.assertEqual(loaded, r6)
            with self.assertRaises((ValueError, FileNotFoundError)):
                load_route_backup(root, "felis", "qs-felis-006", "../escape")


class RouteDoctorAgentTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.baseline = json.loads(BASELINE_PATH.read_text(encoding="utf-8"))

    def test_config_store_masks_secret_and_preserves_key(self):
        with tempfile.TemporaryDirectory() as tmp:
            store = RouteDoctorConfigStore(Path(tmp))
            pub = store.save({"base_url": "https://api.deepseek.com/v1", "api_key": "sk-test-secret-9988", "model": "deepseek-chat"})
            self.assertTrue(pub["has_api_key"])
            self.assertNotIn("secret", pub["api_key_masked"])
            self.assertTrue(pub["api_key_masked"].endswith("9988"))

            # 空 api_key 补丁不得误清已有密钥
            pub2 = store.save({"model": "deepseek-reasoner", "api_key": ""})
            self.assertTrue(pub2["has_api_key"])
            self.assertEqual(store.load()["api_key"], "sk-test-secret-9988")

            # 非法 URL 拒绝
            with self.assertRaises(ValueError):
                store.save({"base_url": "file:///etc/passwd"})

            pub3 = store.save({"clear_api_key": True})
            self.assertFalse(pub3["has_api_key"])

    def test_context_compaction_and_valid_json_truncation(self):
        big_payload = {
            "ok": True,
            "summary": {"valid": True, "error_count": 1, "min_cruise_agl_m": 6.7},
            "alerts": [{"severity": "error", "code": "low", "message": "x" * 200} for _ in range(40)],
            "waypoints": [{"index": i, "action": "-", "leg_agl_min": 35.0, "leg_clr_min_m": 40.0} for i in range(60)],
        }
        truncated = _truncate_tool_payload("diagnose_route", big_payload)
        parsed = json.loads(truncated)  # 必须永远是合法 JSON
        self.assertIsInstance(parsed, dict)

        msgs = [
            {"role": "system", "content": "sys"},
            {"role": "user", "content": "fix"},
        ]
        for i in range(12):
            msgs.append({"role": "assistant", "content": f"step {i}"})
            msgs.append({"role": "tool", "tool_call_id": f"c{i}", "content": json.dumps({"ok": True, "summary": {"valid": True, "error_count": 0}, "pad": "a" * 500})})
        compacted = compact_messages_for_context(msgs)
        self.assertEqual(compacted[0]["content"], "sys")
        self.assertTrue(compacted[3]["content"].startswith("[已折叠旧工具结果]"))
        self.assertFalse(compacted[-1]["content"].startswith("[已折叠旧工具结果]"))

    def test_offline_agent_loop_patch_apply_unknown_tool_and_rollback(self):
        r6 = copy.deepcopy(self.baseline["maps"]["felis"]["routes"]["qs-felis-006"])
        fake_api = _FakeApi("felis", r6)

        scripted_responses = [
            # Turn 1 Step 1: diagnose + 尝试调用非法 shell 工具（必须被白名单拒绝）
            {
                "usage": {"prompt_tokens": 100, "completion_tokens": 20, "total_tokens": 120},
                "choices": [{
                    "message": {
                        "role": "assistant",
                        "content": "",
                        "tool_calls": [
                            {"id": "t1", "type": "function", "function": {"name": "diagnose_route", "arguments": '{"map_id": "felis", "route_id": "qs-felis-006", "include_logs": false}'}},
                            {"id": "t2", "type": "function", "function": {"name": "run_shell", "arguments": '{"cmd": "rm -rf /"}'}},
                        ],
                    }
                }],
            },
            # Turn 1 Step 2: simulate_patch
            {
                "usage": {"prompt_tokens": 150, "completion_tokens": 40, "total_tokens": 190},
                "choices": [{
                    "message": {
                        "role": "assistant",
                        "content": "",
                        "tool_calls": [{
                            "id": "t3",
                            "type": "function",
                            "function": {
                                "name": "simulate_patch",
                                "arguments": json.dumps({
                                    "map_id": "felis",
                                    "route_id": "qs-felis-006",
                                    "waypoints": [
                                        {"index": 3, "actions": [{"kind": "ascend", "seconds": 5.6, "mode": "stop"}]},
                                        {"index": 4, "actions": [{"kind": "descend", "seconds": 4.5, "mode": "stop"}]},
                                        {"index": 5, "actions": []},
                                        {"index": 6, "actions": [{"kind": "descend", "seconds": 6.62, "mode": "stop"}]},
                                    ],
                                }),
                            },
                        }],
                    }
                }],
            },
            # Turn 1 Step 3: apply_patch
            {
                "usage": {"prompt_tokens": 160, "completion_tokens": 40, "total_tokens": 200},
                "choices": [{
                    "message": {
                        "role": "assistant",
                        "content": "",
                        "tool_calls": [{
                            "id": "t4",
                            "type": "function",
                            "function": {
                                "name": "apply_patch",
                                "arguments": json.dumps({
                                    "map_id": "felis",
                                    "route_id": "qs-felis-006",
                                    "summary": "抬升 w03 过脊高度",
                                    "waypoints": [
                                        {"index": 3, "actions": [{"kind": "ascend", "seconds": 5.6, "mode": "stop"}]},
                                        {"index": 4, "actions": [{"kind": "descend", "seconds": 4.5, "mode": "stop"}]},
                                        {"index": 5, "actions": []},
                                        {"index": 6, "actions": [{"kind": "descend", "seconds": 6.62, "mode": "stop"}]},
                                    ],
                                }),
                            },
                        }],
                    }
                }],
            },
            # Turn 1 Step 4: finish
            {
                "usage": {"prompt_tokens": 140, "completion_tokens": 30, "total_tokens": 170},
                "choices": [{"message": {"role": "assistant", "content": "已完成 qs-felis-006 修复，过脊离地提升至 29.4m。"}}],
            },
            # Turn 2: 用户说「帮我回滚」-> 调用 rollback_route
            {
                "usage": {"prompt_tokens": 120, "completion_tokens": 20, "total_tokens": 140},
                "choices": [{
                    "message": {
                        "role": "assistant",
                        "content": "",
                        "tool_calls": [{
                            "id": "t5",
                            "type": "function",
                            "function": {"name": "rollback_route", "arguments": '{"map_id": "felis", "route_id": "qs-felis-006"}'},
                        }],
                    }
                }],
            },
            {
                "usage": {"prompt_tokens": 130, "completion_tokens": 20, "total_tokens": 150},
                "choices": [{"message": {"role": "assistant", "content": "已帮你回滚到修改前备份。"}}],
            },
        ]
        call_idx = {"i": 0}

        def fake_llm(**kwargs):
            idx = call_idx["i"]
            call_idx["i"] += 1
            return scripted_responses[idx]

        with tempfile.TemporaryDirectory() as tmp:
            svc = RouteDoctorService(
                api=fake_api,
                data_root=Path(tmp),
                resource_root=REPO_ROOT,
                readonly=False,
                llm_client=fake_llm,
            )
            chat = svc.send_message("帮我修复 felis 的 qs-felis-006", context_map_id="felis", sync=True)
            self.assertEqual(chat["status"], "idle")
            self.assertEqual(fake_api.saved_count, 1)
            self.assertEqual(chat["usage"]["total_tokens"], 680)
            self.assertIn("felis", chat["routes_mutated_maps"])
            last_msg = chat["messages"][-1]
            self.assertIn("29.4m", last_msg["content"])
            # 确认非法 shell 工具被拒绝（ok=False）
            shell_steps = [t for t in last_msg["tools"] if t["name"] == "run_shell"]
            self.assertTrue(shell_steps and shell_steps[0]["ok"] is False)
            self.assertEqual(fake_api.routes["qs-felis-006"]["waypoints"][3]["actions"][0]["seconds"], 5.6)

            # 第二轮多轮对话：用户直接自然语言要求回滚
            chat2 = svc.send_message("改差了，帮我回滚", context_map_id="felis", sync=True)
            self.assertEqual(chat2["status"], "idle")
            self.assertEqual(fake_api.routes["qs-felis-006"]["waypoints"][3]["actions"][0]["seconds"], 3.0)
            self.assertEqual(len(chat2["messages"]), 4)

            # 验证重启后历史会话自动恢复
            svc2 = RouteDoctorService(
                api=fake_api,
                data_root=Path(tmp),
                resource_root=REPO_ROOT,
                readonly=False,
                llm_client=fake_llm,
            )
            reloaded = svc2.get_chat("default")
            self.assertEqual(len(reloaded["messages"]), 4)
            self.assertIn("qs-felis-006", reloaded["title"])

            # 新建会话保留旧会话，删除会话清理磁盘
            created = svc2.create_chat()
            self.assertEqual(len(svc2.list_chats()), 2)
            svc2.delete_chat(created["chat_id"])
            self.assertEqual(len(svc2.list_chats()), 1)

            # 验证非路线环境与日志排障工具（分辨率异常 / 缺失资源 / 报错日志）
            env_diag = svc2.inspect_environment_and_logs()
            self.assertTrue(env_diag["ok"])
            self.assertEqual(len(env_diag["failed_gates"]), 1)
            self.assertIn("1600×900", env_diag["failed_gates"][0]["text"])
            self.assertEqual(len(env_diag["missing_resources"]), 1)
            self.assertTrue(any("1600x900" in ln for ln in env_diag["error_log_lines"]))

            # 验证自动上下文压缩（含安全切分不拆散 tool_calls 配对 + 模型摘要 + 失败兜底 + 持久化）
            chat_obj = svc2._chats["default"]
            chat_obj.llm_messages = []
            for k in range(12):
                chat_obj.llm_messages.append({"role": "user", "content": f"第 {k} 轮请求：" + ("测试上下文" * 60)})
                chat_obj.llm_messages.append({
                    "role": "assistant",
                    "content": "",
                    "tool_calls": [{"id": f"tc_{k}", "type": "function", "function": {"name": "diagnose_route", "arguments": '{"map_id":"felis","route_id":"qs-felis-006"}'}}],
                })
                chat_obj.llm_messages.append({"role": "tool", "tool_call_id": f"tc_{k}", "content": json.dumps({"ok": True, "summary": {"error_count": 0}, "pad": "x" * 600})})
                chat_obj.llm_messages.append({"role": "assistant", "content": f"第 {k} 轮完成，已记录 backup_id=bak_{k}"})

            def summary_llm(**kwargs):
                self.assertEqual(kwargs.get("tools"), [])
                return {
                    "usage": {"prompt_tokens": 50, "completion_tokens": 25, "total_tokens": 75},
                    "choices": [{"message": {"role": "assistant", "content": "已压缩摘要：保留了 qs-felis-006 修复与 bak_11 备份信息。"}}],
                }

            svc2.llm_client = summary_llm
            ui_stub = {"tools": []}
            did_compact = svc2._maybe_auto_compact(chat_obj, svc2.config_store.load(), assistant_ui=ui_stub)
            self.assertTrue(did_compact)
            self.assertEqual(chat_obj.compaction_count, 1)
            self.assertIn("bak_11", chat_obj.context_summary)
            # 切分后首条绝不能是孤立的 role == "tool"
            self.assertNotEqual(chat_obj.llm_messages[0].get("role"), "tool")
            self.assertLessEqual(len(chat_obj.llm_messages), 10)
            self.assertTrue(any(t["name"] == "auto_compact" for t in ui_stub["tools"]))

            # 重启后摘要与压缩次数自动持久化恢复
            svc3 = RouteDoctorService(api=fake_api, data_root=Path(tmp), resource_root=REPO_ROOT, readonly=False, llm_client=summary_llm)
            self.assertEqual(svc3._chats["default"].compaction_count, 1)
            self.assertIn("bak_11", svc3._chats["default"].context_summary)

            # 模型摘要报错时走确定性兜底，绝不崩溃
            def failing_llm(**kwargs):
                raise RuntimeError("timeout")
            svc3.llm_client = failing_llm
            for k in range(12, 20):
                svc3._chats["default"].llm_messages.append({"role": "user", "content": f"追加第 {k} 轮"})
                svc3._chats["default"].llm_messages.append({"role": "assistant", "content": f"回复 {k}"})
            did_fallback = svc3._maybe_auto_compact(svc3._chats["default"], svc3.config_store.load())
            self.assertTrue(did_fallback)
            self.assertEqual(svc3._chats["default"].compaction_count, 2)

            # 重置对话清空历史
            cleared = svc3.reset_chat("default")
            self.assertEqual(cleared["messages"], [])


class AiProviderAdapterTests(unittest.TestCase):
    def test_all_four_protocol_builders_parsers_and_sse_fallback(self):
        from skibo.ai_providers import (
            _parse_sse_to_response,
            build_anthropic_request,
            build_gemini_request,
            build_openai_chat_request,
            build_openai_responses_request,
            parse_anthropic_response,
            parse_gemini_response,
            parse_openai_responses_response,
        )

        tools = [{
            "type": "function",
            "function": {
                "name": "diagnose_route",
                "description": "体检路线",
                "parameters": {"type": "object", "properties": {"map_id": {"type": "string"}}, "required": ["map_id"]},
            },
        }]
        msgs = [
            {"role": "system", "content": "sys prompt"},
            {"role": "user", "content": "check felis"},
            {"role": "assistant", "content": "", "tool_calls": [{"id": "c1", "type": "function", "function": {"name": "diagnose_route", "arguments": '{"map_id":"felis"}'}}]},
            {"role": "tool", "tool_call_id": "c1", "content": '{"ok":true}'},
        ]

        # 1. OpenAI Chat（含裸域名自动补 /v1 与 reasoning_effort）
        u1, h1, p1 = build_openai_chat_request(base_url="http://43.153.137.46:43000", api_key="k1", model="deepseek-chat", messages=msgs, tools=tools, reasoning_effort="high")
        self.assertEqual(u1, "http://43.153.137.46:43000/v1/chat/completions")
        self.assertEqual(h1["Authorization"], "Bearer k1")
        self.assertFalse(p1["stream"])
        self.assertEqual(p1["reasoning_effort"], "high")

        # 2. OpenAI Responses API（含裸域名自动补 /v1 与 reasoning.effort）
        u2, h2, p2 = build_openai_responses_request(base_url="http://43.153.137.46:43000", api_key="k2", model="gpt-5", messages=msgs, tools=tools, reasoning_effort="medium")
        self.assertEqual(u2, "http://43.153.137.46:43000/v1/responses")
        self.assertEqual(p2["instructions"], "sys prompt")
        self.assertEqual(p2["reasoning"], {"effort": "medium"})
        self.assertEqual(p2["tools"][0]["name"], "diagnose_route")
        parsed2 = parse_openai_responses_response({
            "output": [{"type": "function_call", "call_id": "fc_1", "name": "diagnose_route", "arguments": '{"map_id":"felis"}'}],
            "usage": {"input_tokens": 10, "output_tokens": 5},
        })
        self.assertEqual(parsed2["choices"][0]["message"]["tool_calls"][0]["function"]["name"], "diagnose_route")

        # 3. Anthropic Messages（含 thinking budget）
        u3, h3, p3 = build_anthropic_request(base_url="https://api.anthropic.com", api_key="k3", model="claude-sonnet-4-5", messages=msgs, tools=tools, reasoning_effort="high")
        self.assertTrue(u3.endswith("/v1/messages"))
        self.assertEqual(h3["x-api-key"], "k3")
        self.assertEqual(p3["system"], "sys prompt")
        self.assertEqual(p3["thinking"], {"type": "enabled", "budget_tokens": 16384})
        self.assertNotIn("temperature", p3)
        self.assertEqual(p3["tools"][0]["input_schema"]["type"], "object")
        parsed3 = parse_anthropic_response({
            "content": [{"type": "text", "text": "好的"}, {"type": "tool_use", "id": "tu_1", "name": "diagnose_route", "input": {"map_id": "felis"}}],
            "usage": {"input_tokens": 12, "output_tokens": 8},
        })
        self.assertEqual(parsed3["choices"][0]["message"]["content"], "好的")
        self.assertEqual(parsed3["choices"][0]["message"]["tool_calls"][0]["id"], "tu_1")

        # 4. Gemini Native generateContent (+ thoughtSignature + thinkingConfig)
        u4, h4, p4 = build_gemini_request(base_url="https://generativelanguage.googleapis.com/v1beta", api_key="k4", model="gemini-2.5-pro", messages=msgs, tools=tools, reasoning_effort="low")
        self.assertIn("/models/gemini-2.5-pro:generateContent", u4)
        self.assertEqual(h4["x-goog-api-key"], "k4")
        self.assertEqual(p4["generationConfig"]["thinkingConfig"], {"thinkingBudget": 2048})
        self.assertEqual(p4["tools"][0]["functionDeclarations"][0]["name"], "diagnose_route")
        parsed4 = parse_gemini_response({
            "candidates": [{"content": {"parts": [
                {"text": "hidden thought", "thought": True},
                {"functionCall": {"name": "diagnose_route", "args": {"map_id": "felis"}}, "thoughtSignature": "sig_xyz"},
            ]}}],
            "usageMetadata": {"promptTokenCount": 20, "candidatesTokenCount": 6, "totalTokenCount": 26},
        })
        self.assertEqual(parsed4["choices"][0]["message"]["content"], "")
        self.assertEqual(parsed4["choices"][0]["message"]["tool_calls"][0]["_thought_signature"], "sig_xyz")

        # 5. SSE fallback parsing (OpenAI Chat & Responses)
        sse_chat = 'data: {"choices":[{"delta":{"content":"你"}}]}\n\ndata: {"choices":[{"delta":{"content":"好"}}]}\n\ndata: [DONE]\n'
        res_sse_chat = _parse_sse_to_response(sse_chat, "openai_chat")
        self.assertEqual(res_sse_chat["choices"][0]["message"]["content"], "你好")

        sse_resp = 'event: response.completed\ndata: {"type":"response.completed","response":{"output":[{"type":"message","content":[{"type":"output_text","text":"完成"}]}],"usage":{"input_tokens":5,"output_tokens":3}}}\n'
        res_sse_resp = parse_openai_responses_response(_parse_sse_to_response(sse_resp, "openai_responses"))
        self.assertEqual(res_sse_resp["choices"][0]["message"]["content"], "完成")

    def test_batch_routes_single_and_cross_map_and_single_isolation(self):
        from skibo.route_doctor_agent import ChatTurnState
        with tempfile.TemporaryDirectory() as td:
            data_root = Path(td)

            class FakeRuntime:
                def __init__(self):
                    self.calls = 0
                    self.running = False

                def snapshot(self):
                    self.calls += 1
                    if self.running and self.calls >= 3:
                        self.running = False
                    return {
                        "running": self.running,
                        "preparing": False,
                        "info": {"航线进度": "1/2", "当前航点": "w01"},
                        "config": {"地图": "新芽山谷"},
                    }

            class BatchFakeApi:
                def __init__(self):
                    self.runtime = FakeRuntime()
                    self.config_calls = []
                    self.command_calls = []
                    self.routes = {
                        "sprout_valley": [
                            {"id": "qs-sv-001", "name": "SV1", "waypoints": []},
                            {"id": "qs-sv-002", "name": "SV2", "waypoints": []},
                            {"id": "custom-sv", "name": "Custom", "waypoints": []},
                        ],
                        "felis": [
                            {"id": "qs-felis-001", "name": "F1", "waypoints": []},
                            {"id": "qs-felis-002", "name": "F2", "waypoints": []},
                        ],
                    }

                def route_store(self, mid):
                    return {"route_store": {"routes": self.routes[mid]}}

                def config_set(self, key, value, patrol_routes=None):
                    self.config_calls.append((key, value, patrol_routes))
                    return {"ok": True}

                def command(self, action, expected_patrol=None):
                    self.command_calls.append((action, expected_patrol))
                    if action == "start":
                        self.runtime.calls = 0
                        self.runtime.running = True
                        # 写入一条本次刚完成的 checkpoint（qs-sv-001 完整，qs-sv-002 有卡点）
                        run_dir = data_root / "checkpoints" / "short_full_patrol" / "run_batch_now"
                        (run_dir / "autopilot" / "route_qs-sv-001_1").mkdir(parents=True, exist_ok=True)
                        (run_dir / "autopilot" / "route_qs-sv-002_1").mkdir(parents=True, exist_ok=True)
                        (run_dir / "summary.json").write_text(
                            json.dumps({"map_id": "sprout_valley", "status": "completed", "skipped_routes": []}),
                            encoding="utf-8",
                        )
                        (run_dir / "autopilot" / "route_qs-sv-001_1" / "trace.jsonl").write_text(
                            "\n".join([
                                json.dumps({"type": "meta", "waypoints": [{"id": "w0"}, {"id": "w1"}]}),
                                json.dumps({"type": "tick", "t": 1.0}),
                                json.dumps({"type": "event", "at": 5.0, "event": "waypoint_passed", "point_id": "w1"}),
                            ]),
                            encoding="utf-8",
                        )
                        (run_dir / "autopilot" / "route_qs-sv-002_1" / "trace.jsonl").write_text(
                            "\n".join([
                                json.dumps({"type": "meta", "waypoints": [{"id": "w0"}, {"id": "w1"}]}),
                                json.dumps({"type": "tick", "t": 1.0}),
                                json.dumps({"type": "event", "at": 4.0, "event": "stuck", "cursor": 1, "reason": "stuck"}),
                                json.dumps({"type": "event", "at": 8.0, "event": "waypoint_passed", "point_id": "w1"}),
                            ]),
                            encoding="utf-8",
                        )
                    return {"ok": True}

            api = BatchFakeApi()
            svc = RouteDoctorService(api=api, data_root=data_root, resource_root=REPO_ROOT)
            svc._poll_interval_s = 0.01
            chat = ChatTurnState(chat_id="batch-test")

            # 1. 跨图批量（不传 route_ids 时自动全选每张图的 qs-* 路线，且保留新芽山谷 -> 弗利斯顺序）
            res = svc._run_batch_routes(
                chat,
                {"plan": [{"map_id": "sprout_valley"}, {"map_id": "felis"}], "wait_for_completion": True},
            )
            self.assertTrue(res["ok"])
            self.assertTrue(res["cross_map"])
            self.assertEqual(res["total_routes"], 4)
            self.assertEqual(api.config_calls[0], ("地图", "sprout_valley", ["qs-sv-001", "qs-sv-002"]))
            self.assertEqual(
                api.config_calls[1],
                ("_多图巡航航线", {"sprout_valley": ["qs-sv-001", "qs-sv-002"], "felis": ["qs-felis-001", "qs-felis-002"]}, None),
            )
            self.assertEqual(api.command_calls[0], ("start", ("sprout_valley", ["qs-sv-001", "qs-sv-002"])))
            # qs-sv-001 通过，qs-sv-002 识别出卡点，felis 无本次日志标为 ran=False
            by_id = {(r["map_id"], r["route_id"]): r for r in res["results"]}
            self.assertTrue(by_id[("sprout_valley", "qs-sv-001")]["ok"])
            self.assertFalse(by_id[("sprout_valley", "qs-sv-002")]["ok"])
            self.assertEqual(len(by_id[("sprout_valley", "qs-sv-002")]["stucks"]), 1)
            self.assertFalse(by_id[("felis", "qs-felis-001")]["ran"])

            # 2. 异步启动模式（wait_for_completion=False）
            api.config_calls.clear()
            api.command_calls.clear()
            res_async = svc._run_batch_routes(
                chat,
                {"map_id": "sprout_valley", "wait_for_completion": False},
            )
            self.assertTrue(res_async["ok"])
            self.assertFalse(res_async["waiting"])
            self.assertEqual(res_async["total_routes"], 2)
            self.assertEqual(api.config_calls[1], ("_多图巡航航线", {"sprout_valley": ["qs-sv-001", "qs-sv-002"]}, None))

            # 3. 单条验证必须隔离 _多图巡航航线，防止跑完串图
            api.runtime.running = False
            api.config_calls.clear()
            svc._run_live_test(chat, "sprout_valley", "qs-sv-001", 120)
            self.assertEqual(api.config_calls[1], ("_多图巡航航线", {"sprout_valley": ["qs-sv-001"]}, None))

    def test_cross_map_override_predicate_matches_waypoint_patrol_mode(self):
        src_text = (REPO_ROOT / "src" / "tasks" / "onetime" / "special_kibo_scan_task.py").read_text(encoding="utf-8")
        self.assertNotIn('self.config.get("扫描方式") != "航线巡航"', src_text)
        self.assertIn('"奇波" in str(self.config.get("扫描方式", "航点位巡航"))', src_text)

    def test_pre_takeoff_and_runtime_failure_visibility(self):
        from skibo.route_doctor import summarize_latest_route_runs

        with tempfile.TemporaryDirectory() as td:
            data_root = Path(td)
            # 1. 起飞前失败（无 autopilot/ 目录）：多次重试后仍无法确定 TP 落地朝向；不起飞
            r1 = data_root / "checkpoints" / "short_full_patrol" / "9ccc78_pre_takeoff"
            r1.mkdir(parents=True, exist_ok=True)
            (r1 / "summary.json").write_text(
                json.dumps({
                    "map_id": "sprout_valley",
                    "status": "NavigationError: 多次重试后仍无法确定 TP 落地朝向；不起飞",
                    "stage": "TP 落地朝向识别",
                    "current_route": {"index": 0, "route_id": "qs-sv-004", "name": "004"},
                    "route_source": {"kind": "full_map", "route_ids": ["qs-sv-004", "qs-sv-005"]},
                    "minimap_icon_mask": False,
                    "tp_character_heading_evidence": {"score": 0.12, "reason": "低置信度"},
                    "resolution_preflight": {"actual": [1920, 1080], "ok": True},
                    "skipped_routes": [],
                }),
                encoding="utf-8",
            )
            # 2. 存在已派发或结果不明动作，禁止自动重传
            r2 = data_root / "checkpoints" / "short_full_patrol" / "05261b_ambiguous"
            r2.mkdir(parents=True, exist_ok=True)
            (r2 / "summary.json").write_text(
                json.dumps({
                    "map_id": "sprout_valley",
                    "status": "NavigationError: 航线 qs-sv-004 存在已派发或结果不明的动作，禁止自动重传：守卫拒绝",
                    "stage": "推荐导航：执行中",
                    "current_route": {"index": 0, "route_id": "qs-sv-004", "name": "004"},
                    "routes_failed": [{"route_id": "qs-sv-004", "status": "守卫拒绝"}],
                    "minimap_icon_mask": False,
                    "skipped_routes": [],
                }),
                encoding="utf-8",
            )

            runs = summarize_latest_route_runs(data_root, "sprout_valley", "qs-sv-004", max_runs=3)
            self.assertEqual(len(runs), 2)
            by_id = {x["run_id"]: x for x in runs}
            self.assertTrue(by_id["9ccc78_pre_takeoff"]["pre_takeoff_failure"])
            self.assertEqual(by_id["9ccc78_pre_takeoff"]["tp_heading_evidence"]["reason"], "低置信度")
            self.assertEqual(by_id["9ccc78_pre_takeoff"]["minimap_icon_mask"], False)
            self.assertEqual(by_id["05261b_ambiguous"]["failed_route_status"], "守卫拒绝")

            svc = RouteDoctorService(api=object(), data_root=data_root, resource_root=REPO_ROOT)
            recent = svc.list_recent_runs(map_id="sprout_valley", limit=5)["runs"]
            self.assertEqual(len(recent), 2)
            rec_by_id = {x["run_id"]: x for x in recent}
            self.assertEqual(rec_by_id["9ccc78_pre_takeoff"]["current_route"], "qs-sv-004")
            self.assertEqual(rec_by_id["9ccc78_pre_takeoff"]["tp_heading_evidence"]["score"], 0.12)
            self.assertEqual(rec_by_id["05261b_ambiguous"]["routes_failed"][0]["status"], "守卫拒绝")

    def test_patrol_scheduler_persistence_firing_skip_and_agent_tools(self):
        from datetime import datetime, timedelta
        from skibo.patrol_scheduler import PatrolSchedulerService

        with tempfile.TemporaryDirectory() as td:
            data_root = Path(td)

            class SchedRuntime:
                def __init__(self):
                    self.running = False

                def snapshot(self):
                    return {"running": self.running, "preparing": False, "paused": False, "recording_active": False}

            class SchedFakeApi:
                def __init__(self):
                    self.runtime = SchedRuntime()
                    self.config_calls = []
                    self.command_calls = []
                    self.routes = {
                        "sprout_valley": [{"id": "qs-sv-001"}, {"id": "qs-sv-002"}],
                        "felis": [{"id": "qs-felis-001"}],
                    }
                    self._sched = None

                def route_store(self, mid):
                    return {"route_store": {"routes": self.routes[mid]}}

                def config_set(self, key, value, patrol_routes=None):
                    self.config_calls.append((key, value, patrol_routes))
                    return {"ok": True}

                def command(self, action, expected_patrol=None):
                    self.command_calls.append((action, expected_patrol))
                    return {"ok": True}

                def patrol_scheduler(self):
                    if self._sched is None:
                        self._sched = PatrolSchedulerService(api=self, data_root=data_root)
                    return self._sched

            api = SchedFakeApi()
            sched = api.patrol_scheduler()
            base_now = datetime(2099, 12, 5, 13, 0, 0).astimezone()

            # 1. 创建每天 04:05 跨图联跑 + 30 分钟后单次预约
            daily = sched.create_schedule(
                {
                    "kind": "daily",
                    "time_of_day": "04:05",
                    "plan_mode": "explicit",
                    "plan": [{"map_id": "sprout_valley"}, {"map_id": "felis"}],
                },
                now=base_now,
            )
            once = sched.create_schedule(
                {
                    "kind": "once",
                    "delay_minutes": 30,
                    "plan_mode": "explicit",
                    "plan": [{"map_id": "sprout_valley"}],
                },
                now=base_now,
            )
            self.assertEqual(daily["next_run_at"], "2099-12-06 04:05")
            self.assertEqual(once["next_run_at"], "2099-12-05 13:30")

            # 2. 重启持久化恢复
            sched2 = PatrolSchedulerService(api=api, data_root=data_root)
            api._sched = sched2
            self.assertEqual(len(sched2.list_schedules()), 2)

            # 3. 正在运行时到点应优雅跳过，不抢占
            api.runtime.running = True
            fired_skip = sched2.tick(now=base_now + timedelta(minutes=31))
            self.assertEqual(len(fired_skip), 1)
            self.assertEqual(fired_skip[0]["status"], "skipped")
            self.assertEqual(api.command_calls, [])
            # once 触发一次后自动停用
            once_after = next(x for x in sched2.list_schedules() if x["id"] == once["id"])
            self.assertFalse(once_after["enabled"])

            # 4. 空闲时触发每天 04:05 跨图任务 -> 写入 _多图巡航航线 并启动，顺延至次日 04:05
            api.runtime.running = False
            fired_daily = sched2.tick(now=datetime(2099, 12, 6, 4, 5, 5).astimezone())
            self.assertEqual(len(fired_daily), 1)
            self.assertEqual(fired_daily[0]["status"], "triggered")
            self.assertEqual(
                api.config_calls[1],
                ("_多图巡航航线", {"sprout_valley": ["qs-sv-001", "qs-sv-002"], "felis": ["qs-felis-001"]}, None),
            )
            self.assertEqual(api.command_calls[0], ("start", ("sprout_valley", ["qs-sv-001", "qs-sv-002"])))
            daily_after = next(x for x in sched2.list_schedules() if x["id"] == daily["id"])
            self.assertEqual(daily_after["next_run_at"], "2099-12-07 04:05")

            # 5. AI Agent 通过工具链共享读写同一调度器（create -> list -> update -> delete）
            step = {"n": 0}
            created_id = {"id": ""}

            def fake_llm(**kwargs):
                step["n"] += 1
                if step["n"] == 1:
                    return {
                        "choices": [{
                            "message": {
                                "role": "assistant",
                                "content": "",
                                "tool_calls": [{
                                    "id": "c1",
                                    "type": "function",
                                    "function": {
                                        "name": "create_schedule",
                                        "arguments": json.dumps({
                                            "kind": "interval",
                                            "interval_minutes": 120,
                                            "plan_mode": "explicit",
                                            "plan": [{"map_id": "felis"}],
                                        }),
                                    },
                                }],
                            }
                        }]
                    }
                if step["n"] == 2:
                    tool_out = json.loads(kwargs["messages"][-1]["content"])
                    created_id["id"] = tool_out["schedule"]["id"]
                    return {
                        "choices": [{
                            "message": {
                                "role": "assistant",
                                "content": "",
                                "tool_calls": [{
                                    "id": "c2",
                                    "type": "function",
                                    "function": {
                                        "name": "update_schedule",
                                        "arguments": json.dumps({"schedule_id": created_id["id"], "enabled": False}),
                                    },
                                }],
                            }
                        }]
                    }
                return {"choices": [{"message": {"role": "assistant", "content": "已为你设置并同步到巡航工作台。"}}]}

            svc = RouteDoctorService(api=api, data_root=data_root, resource_root=REPO_ROOT, llm_client=fake_llm)
            svc.config_store.save({"api_key": "sk-test-sched"})
            chat = svc.send_message("每 2 小时跑一遍弗利斯", chat_id="sched-ai", sync=True)
            self.assertEqual(chat["status"], "idle")
            self.assertTrue(created_id["id"])
            all_ids = {s["id"]: s for s in sched2.list_schedules()}
            self.assertIn(created_id["id"], all_ids)
            self.assertFalse(all_ids[created_id["id"]]["enabled"])

    def test_housekeeper_tools_daily_settings_updates_export_and_reset(self):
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

        with tempfile.TemporaryDirectory() as td:
            data_root = Path(td)
            # 创建一条最小 checkpoint 供 export_diagnostic_bundle 打包测试
            rdir = data_root / "checkpoints" / "short_full_patrol" / "run_hk_1"
            rdir.mkdir(parents=True, exist_ok=True)
            (rdir / "summary.json").write_text(json.dumps({"map_id": "sprout_valley", "status": "ok"}), encoding="utf-8")

            class FakeAlarm:
                def __init__(self):
                    self.enabled = False

                def read(self):
                    return {"enabled": self.enabled, "custom_sound": False, "filename": None}

            class FakeHousekeeperApi:
                def __init__(self):
                    self.special_kibo_alarm = FakeAlarm()
                    self.config_writes = []
                    self.exploration_writes = []
                    self.saved_routes = []
                    self.reset_calls = []
                    self.reviews = {}

                def discovery_reviews(self, mid):
                    return {"ok": True, "reviews": self.reviews.get(mid, {})}

                def set_discovery_review(self, mid, key, status):
                    self.reviews.setdefault(mid, {})[key] = {"status": status, "updated_at": 1.0}
                    return {"ok": True, "key": key, "status": status}

                def last_result(self, mid):
                    return {"ok": True, "result": {"run_id": "run_hk_1", "status": "complete", "finished_at": "2026-12-05T05:00:00+00:00"}}

                def sightings(self, mid):
                    return {
                        "ok": True,
                        "data": {
                            "group_count": 1,
                            "located_count": 1,
                            "groups": [{"group_id": "g1", "fixed_site_label": "闪光点", "position": [10.0, 20.0], "classification": "special", "run_id": "run_hk_1"}],
                        },
                    }

                def eggs(self, mid):
                    return {
                        "ok": True,
                        "data": {"group_count": 2, "located_count": 2, "pending_count": 1, "pending": [{"ref": "p1"}], "groups": [{"group_id": "e1", "position": [1.0, 2.0]}]},
                    }

                def gathering_state(self, map_id=None):
                    return {
                        "ok": True,
                        "config": {"interact_key": "f", "default_gather_seconds": 2.0},
                        "summary": {"total_actions": 5, "total_items": 12, "unique_items": 3, "by_item": []},
                    }

                def update_gathering_config(self, patch):
                    self.config_writes.append(("gathering", patch))
                    return {"ok": True, "config": patch}

                def appearance(self):
                    return {"ok": True, "settings": {"theme": "light", "accent": "purple"}}

                def set_appearance(self, patch):
                    self.config_writes.append(("appearance", patch))
                    return {"ok": True, "settings": patch}

                def ui_preferences(self):
                    return {"ok": True, "preferences": {"persistent_scan": False, "persistent_coordinates": False}}

                def set_ui_preferences(self, patch):
                    self.config_writes.append(("ui_preferences", patch))
                    return {"ok": True, "preferences": patch}

                def generate_route_previews(self, mid, scope="pending"):
                    return {"ok": True, "routes": [{"id": "pending-1", "name": "补扫1", "waypoints": [{"x": 1, "y": 2}]}]}

                def save_routes(self, mid, route, activate=False):
                    self.saved_routes.append((mid, route["id"], activate))
                    return {"ok": True}

                def config_schema(self):
                    return {
                        "ready": True,
                        "map_id": "sprout_valley",
                        "map_route_selections": {"sprout_valley": ["qs-sv-001"]},
                        "categories": [
                            {
                                "id": "base",
                                "label": "基础与速度",
                                "items": [
                                    {"key": "快速扫描刷新", "value": True, "default": True, "description": "78m", "applicability": {}},
                                    {"key": "飞行速度(单位)", "value": 900, "default": 900, "description": "面板飞行速度", "applicability": {}},
                                    {"key": "航线失败处理", "value": "", "default": "", "description": "失败策略", "applicability": {}},
                                ],
                            },
                            {
                                "id": "debug",
                                "label": "诊断与日志",
                                "items": [
                                    {"key": "诊断模式", "value": False, "default": False, "description": "输出详细诊断日志", "applicability": {}},
                                    {"key": "输出标注图", "value": True, "default": True, "description": "保存标注截图", "applicability": {}},
                                ],
                            },
                        ],
                    }

                def config_set(self, key, value):
                    self.config_writes.append((key, value))
                    return {"ok": True, "value": value}

                def config_reset(self, key=None):
                    self.config_writes.append(("reset", key))
                    return {"ok": True, "value": 900}

                def change_special_kibo_alarm(self, *, enabled=None, **_kw):
                    self.special_kibo_alarm.enabled = bool(enabled)
                    return {"enabled": self.special_kibo_alarm.enabled}

                def map_exploration(self, mid, choice=None, mask=None):
                    self.exploration_writes.append((mid, choice, mask))
                    return {"ok": True}

                def route_store(self, mid):
                    # 模拟一条改动过的官方路线 + 一条自定义路线
                    return {
                        "route_store": {
                            "routes": [
                                {"id": "qs-sv-001", "name": "SV1", "waypoints": [{"x": 9999.0, "y": 9999.0}]},
                                {"id": "my-custom", "name": "自定义", "waypoints": [{"x": 0.0, "y": 0.0}]},
                            ]
                        }
                    }

                def reset_routes(self, mid, route_id=None):
                    self.reset_calls.append((mid, route_id))
                    return {"ok": True}

            api = FakeHousekeeperApi()

            # 1. 每日战报 + 标记发现 + 补扫生成
            summary = get_daily_summary(api, map_id="sprout_valley")
            self.assertTrue(summary["ok"])
            self.assertEqual(summary["maps"]["sprout_valley"]["sightings"]["active_unreviewed"], 1)
            self.assertEqual(summary["maps"]["sprout_valley"]["eggs"]["pending_count"], 1)
            rkey = summary["maps"]["sprout_valley"]["sightings"]["items"][0]["review_key"]
            self.assertEqual(rkey, "sightings:g1")
            rv = review_discovery(api, map_id="sprout_valley", key=rkey, status="captured")
            self.assertTrue(rv["ok"])
            gen = generate_pending_route(api, map_id="sprout_valley", save_and_activate=True)
            self.assertEqual(gen["generated_count"], 1)
            self.assertEqual(api.saved_routes, [("sprout_valley", "pending-1", True)])

            # 2. 全软件 6 域配置检查（速度/诊断日志/外观/常驻偏好/报警/探索度/采集）+ 单项/批量/重置修改
            cfg_view = inspect_settings(api)
            self.assertTrue(cfg_view["ok"])
            self.assertEqual(cfg_view["task_config"]["基础与速度"]["飞行速度(单位)"], 900)
            self.assertEqual(cfg_view["task_config"]["诊断与日志"]["诊断模式"], False)
            self.assertEqual(cfg_view["appearance"]["theme"], "light")
            self.assertEqual(cfg_view["ui_preferences"]["persistent_scan"], False)
            self.assertEqual(cfg_view["gathering_config"]["interact_key"], "f")
            # 按关键词过滤详情
            speed_view = inspect_settings(api, keyword="飞行速度")
            self.assertEqual(speed_view["matched_count"], 1)
            self.assertEqual(speed_view["matched_items"][0]["key"], "飞行速度(单位)")

            # 批量跨多域修改（速度 + 诊断开关 + 外观 + 常驻扫描 + 采集 + 报警）
            batch_res = update_setting(
                api,
                updates=[
                    {"key": "飞行速度(单位)", "value": 990},
                    {"key": "诊断模式", "value": True},
                    {"key": "theme", "value": "dark"},
                    {"key": "persistent_scan", "value": True},
                    {"key": "default_gather_seconds", "value": 3.0},
                    {"key": "特殊奇波报警", "value": True},
                ],
            )
            self.assertTrue(batch_res["ok"])
            self.assertEqual(batch_res["applied_count"], 6)
            self.assertTrue(api.special_kibo_alarm.enabled)
            self.assertTrue(update_setting(api, key="飞行速度(单位)", reset=True)["ok"])
            self.assertTrue(update_setting(api, key="小地图图标遮挡掩膜", value=True, map_id="felis")["ok"])
            self.assertEqual(api.exploration_writes[-1], ("felis", None, True))
            self.assertFalse(update_setting(api, key="未知危险配置", value=123)["ok"])
            self.assertFalse(update_setting(api, key="_地图探索偏好", value={})["ok"])

            # 3. 诊断包导出（绝不包含 AI 敏感文件）
            exp = export_diagnostic_bundle_tool(api, data_root, run_id="run_hk_1", open_folder=False)
            self.assertTrue(exp["ok"])
            self.assertTrue(str(exp["filename"]).endswith(".zip"))

            # 4. 路线与官方基线对比 + 先备份再重置
            diff = check_updates_and_route_diff(api, data_root, REPO_ROOT, map_id="sprout_valley", check_github=False)
            self.assertTrue(diff["route_diffs"]["sprout_valley"]["baseline_loaded"])
            self.assertEqual(diff["route_diffs"]["sprout_valley"]["custom_only_routes"], ["my-custom"])
            mod_ids = [m["route_id"] for m in diff["route_diffs"]["sprout_valley"]["modified_routes"]]
            self.assertIn("qs-sv-001", mod_ids)

            rst = reset_route_to_official(api, data_root, map_id="sprout_valley", route_id="qs-sv-001")
            self.assertTrue(rst["ok"])
            self.assertTrue(rst["backup_id"])
            self.assertEqual(api.reset_calls, [("sprout_valley", "qs-sv-001")])

    def test_gpt_review_security_and_hardening_regressions(self):
        import asyncio
        from datetime import datetime
        from skibo.patrol_scheduler import PatrolSchedulerService
        from skibo.server.app import create_app

        async def asgi_get(app, path: str, query: str = "", token: str | None = None) -> int:
            headers = [(b"host", b"127.0.0.1")]
            if token is not None:
                headers.append((b"x-kibo-token", token.encode("utf-8")))
            scope = {
                "type": "http",
                "asgi": {"version": "3.0"},
                "http_version": "1.1",
                "method": "GET",
                "scheme": "http",
                "path": path,
                "raw_path": path.encode("utf-8"),
                "query_string": query.encode("utf-8"),
                "headers": headers,
                "client": ("127.0.0.1", 12345),
                "server": ("127.0.0.1", 80),
            }
            status_holder = {"code": 0}

            async def receive():
                return {"type": "http.request", "body": b"", "more_body": False}

            async def send(msg):
                if msg.get("type") == "http.response.start":
                    status_holder["code"] = int(msg["status"])

            await app(scope, receive, send)
            return status_holder["code"]

        with tempfile.TemporaryDirectory() as td:
            data_root = Path(td)
            # 1. 切换服务商域名且未提供新 Key 时自动清空旧 Key，禁止内嵌凭据 URL
            store = RouteDoctorConfigStore(data_root)
            store.save({"base_url": "https://api.deepseek.com/v1", "api_key": "sk-old-secret-1234"})
            self.assertTrue(store.public_dict()["has_api_key"])
            store.save({"base_url": "https://api.openai.com/v1"})
            self.assertFalse(store.public_dict()["has_api_key"])
            with self.assertRaises(ValueError):
                store.save({"base_url": "https://user:pass@example.com/v1"})

            # 2. 同航点重复 XY 补丁仍受相对于原始坐标 60m 上限约束
            base_route = {
                "id": "qs-dup-test",
                "name": "Dup",
                "actions_version": 1,
                "waypoints": [{"id": "w0", "x": 0.0, "y": 0.0, "actions": [{"kind": "takeoff"}]}],
            }
            _, _, errs = apply_patch_to_route_copy(
                base_route,
                {"waypoints": [{"index": 0, "x": 150.0, "y": 0.0}, {"index": 0, "x": 300.0, "y": 0.0}]},
                map_id="sprout_valley",
                resource_root=REPO_ROOT,
                allow_xy_nudge=True,
            )
            self.assertTrue(any("超过安全上限" in e for e in errs))

            # 3. 定时任务更新校验失败不污染内存
            sched = PatrolSchedulerService(api=object(), data_root=data_root)
            t0 = datetime(2099, 12, 5, 10, 0, 0).astimezone()
            item = sched.create_schedule({"kind": "daily", "time_of_day": "04:05"}, now=t0)
            with self.assertRaises(ValueError):
                sched.update_schedule(item["id"], {"kind": "interval", "time_of_day": "05:00", "interval_minutes": 1}, now=t0)
            unchanged = sched.list_schedules()[0]
            self.assertEqual(unchanged["kind"], "daily")
            self.assertEqual(unchanged["time_of_day"], "04:05")

            # 4. 私有 GET 端点（含外置 Agent 工具清单/全量配置/每日战报）必须校验 X-Kibo-Token 且未知 chat_id 返回 404
            app = create_app(None, data_root, token="secret-tok")
            for ep, qs in (
                ("/api/ai/config", ""),
                ("/api/ai/chats", ""),
                ("/api/ai/chat", "chat_id=latest"),
                ("/api/ai/tools", ""),
                ("/api/settings/all", ""),
                ("/api/daily-summary", ""),
                ("/api/schedules", ""),
            ):
                self.assertEqual(asyncio.run(asgi_get(app, ep, qs, None)), 401, ep)
                self.assertEqual(asyncio.run(asgi_get(app, ep, qs, "secret-tok")), 200, ep)
            self.assertEqual(
                asyncio.run(asgi_get(app, "/api/ai/chat", "chat_id=does-not-exist", "secret-tok")),
                404,
            )


if __name__ == "__main__":
    unittest.main()
