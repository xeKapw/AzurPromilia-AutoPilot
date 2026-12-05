"""多协议原生 AI 接口适配层（零外部依赖，纯 Python stdlib urllib）。

原生支持 4 种上游格式（对齐 cc-switch / 官方 / 主流中转站）：
1. ``openai_chat``      — OpenAI Chat Completions (``/chat/completions``)
2. ``openai_responses`` — OpenAI Responses API (``/responses``)
3. ``anthropic``        — Anthropic Messages 原生 (``/v1/messages``)
4. ``gemini``           — Gemini Native generateContent (``/v1beta/models/{model}:generateContent``)

对外统一返回 OpenAI Chat Completions 风格的 dict：
``{"choices": [{"message": {"role": "assistant", "content": ..., "tool_calls": [...]}}], "usage": {...}}``
以便上层 Agent 循环无需感知协议差异。
"""
from __future__ import annotations

import json
import re
import time
import urllib.error
import urllib.parse
import urllib.request
from typing import Any


class _SameOriginRedirectHandler(urllib.request.HTTPRedirectHandler):
    """禁止跨源重定向转发鉴权头（防止中转站重定向泄露 API Key）。"""

    def redirect_request(self, req, fp, code, msg, headers, newurl):
        orig = urllib.parse.urlsplit(req.full_url)
        dest = urllib.parse.urlsplit(urllib.parse.urljoin(req.full_url, newurl))
        if (orig.scheme.lower(), orig.netloc.lower()) != (dest.scheme.lower(), dest.netloc.lower()):
            raise urllib.error.HTTPError(
                req.full_url, code, f"拒绝跨源重定向至 {dest.scheme}://{dest.netloc}", headers, fp
            )
        return super().redirect_request(req, fp, code, msg, headers, newurl)


_SAFE_OPENER = urllib.request.build_opener(_SameOriginRedirectHandler())
_SECRET_RE = re.compile(r"(Bearer\s+[A-Za-z0-9._\-]+|sk-[A-Za-z0-9._\-]{8,}|AIza[0-9A-Za-z\-_]{16,})")


def _safe_url_label(url: str) -> str:
    p = urllib.parse.urlsplit(url)
    host = p.hostname or ""
    if p.port:
        host = f"{host}:{p.port}"
    return f"{p.scheme}://{host}{p.path}"


def _sanitize_error_text(text: str, limit: int = 260) -> str:
    cleaned = _SECRET_RE.sub("[REDACTED]", str(text or "")).replace("\n", " ").strip()
    return cleaned[:limit]
from uuid import uuid4

VALID_API_FORMATS = (
    "openai_chat",
    "openai_responses",
    "anthropic",
    "gemini",
)

VALID_REASONING_EFFORTS = (
    "default",
    "none",
    "low",
    "medium",
    "high",
    "xhigh",
)

_ANTHROPIC_THINKING_BUDGETS = {
    "low": 2048,
    "medium": 8192,
    "high": 16384,
    "xhigh": 24576,
}

_GEMINI_THINKING_BUDGETS = {
    "none": 0,
    "low": 2048,
    "medium": 8192,
    "high": 16384,
    "xhigh": 24576,
}


def _normalize_openai_endpoint(base_url: str, leaf: str) -> str:
    """智能拼接 OpenAI 接口路径：裸域名自动补 `/v1/{leaf}`，已有路径（如 `/v1`）直接补 `/{leaf}`。"""
    url = base_url.strip().rstrip("/")
    suffix = f"/{leaf}"
    if url.endswith(suffix):
        return url
    parsed = urllib.parse.urlsplit(url)
    path = (parsed.path or "").rstrip("/")
    if not path:
        return f"{url}/v1{suffix}"
    return f"{url}{suffix}"


def fetch_available_models(*, base_url: str, api_key: str, api_format: str = "openai_chat", timeout_s: float = 10.0) -> list[str]:
    """尝试从上游拉取可用模型列表（支持 OpenAI `/v1/models`、Anthropic `/v1/models`、Gemini `/v1beta/models`）。"""
    url = base_url.strip().rstrip("/")
    if not url:
        return []
    parsed = urllib.parse.urlsplit(url)
    path = (parsed.path or "").rstrip("/")
    headers: dict[str, str] = {"Accept": "application/json", "User-Agent": "APAP-AiAssistant/1.0"}

    if api_format == "gemini":
        if url.endswith("/v1beta") or url.endswith("/v1"):
            models_url = f"{url}/models"
        else:
            models_url = f"{url}/v1beta/models"
        if api_key.strip():
            headers["x-goog-api-key"] = api_key.strip()
    else:
        # 剥掉末尾可能误填的 /chat/completions /responses /messages
        clean = url
        for tail in ("/chat/completions", "/responses", "/messages"):
            if clean.endswith(tail):
                clean = clean[: -len(tail)]
        clean_path = (urllib.parse.urlsplit(clean).path or "").rstrip("/")
        models_url = f"{clean}/v1/models" if not clean_path else f"{clean}/models"
        if api_format == "anthropic":
            headers["anthropic-version"] = "2023-06-01"
            if api_key.strip():
                headers["x-api-key"] = api_key.strip()
        elif api_key.strip():
            headers["Authorization"] = f"Bearer {api_key.strip()}"

    req = urllib.request.Request(models_url, method="GET", headers=headers)
    with _SAFE_OPENER.open(req, timeout=timeout_s) as resp:
        raw = resp.read().decode("utf-8", errors="replace").strip()
        data = json.loads(raw)

    ids: list[str] = []
    if isinstance(data, dict):
        rows = data.get("data") or data.get("models") or []
        for item in rows:
            if isinstance(item, dict):
                mid = str(item.get("id") or item.get("name") or "").strip()
                if mid.startswith("models/"):
                    mid = mid[7:]
                if mid:
                    ids.append(mid)
            elif isinstance(item, str) and item.strip():
                ids.append(item.strip())
    return sorted(set(ids))


def _parse_sse_to_response(raw: str, api_format: str) -> dict[str, Any] | None:
    """兼容强制返回 text/event-stream 的中转站/cc-switch（Chat / Responses / Anthropic）。"""
    events: list[dict[str, Any]] = []
    for line in raw.splitlines():
        s = line.strip()
        if not s.startswith("data:"):
            continue
        data_part = s[5:].strip()
        if not data_part or data_part == "[DONE]":
            continue
        try:
            obj = json.loads(data_part)
            if isinstance(obj, dict):
                events.append(obj)
        except Exception:
            continue
    if not events:
        return None

    # 1) OpenAI Responses API SSE: 优先取 response.completed 事件里的完整 response 对象
    if api_format == "openai_responses":
        for ev in events:
            if ev.get("type") in ("response.failed", "error"):
                err_msg = _sanitize_error_text(json.dumps(ev.get("error") or ev, ensure_ascii=False))
                raise RuntimeError(f"上游流式响应失败：{err_msg}")
        for ev in reversed(events):
            if ev.get("type") == "response.completed" and isinstance(ev.get("response"), dict):
                return ev["response"]
        # 退化拼装仅在未包含未完成 tool_call 时接受纯文本，避免截断流触发半成品工具调用
        texts: list[str] = []
        has_tool_call = False
        for ev in events:
            et = ev.get("type")
            if et == "response.output_text.delta" and ev.get("delta"):
                texts.append(str(ev["delta"]))
            elif et in ("response.output_item.added", "response.output_item.done") and isinstance(ev.get("item"), dict) and ev["item"].get("type") == "function_call":
                has_tool_call = True
        if has_tool_call:
            raise RuntimeError("上游 Responses 流式响应在工具调用完成前中断（未收到 response.completed）")
        if texts:
            return {"output": [{"type": "message", "content": [{"type": "output_text", "text": "".join(texts)}]}], "usage": {}}
        return None

    # 2) Anthropic Messages SSE
    if api_format == "anthropic":
        blocks: dict[int, dict[str, Any]] = {}
        usage: dict[str, int] = {"input_tokens": 0, "output_tokens": 0}
        saw_stop = False
        for ev in events:
            et = ev.get("type")
            if et == "error":
                raise RuntimeError(f"上游 Anthropic 流式响应失败：{_sanitize_error_text(json.dumps(ev, ensure_ascii=False))}")
            if et == "message_stop":
                saw_stop = True
            elif et == "message_start" and isinstance(ev.get("message"), dict):
                u = ev["message"].get("usage") or {}
                usage["input_tokens"] = int(u.get("input_tokens") or 0)
            elif et == "message_delta":
                u = ev.get("usage") or {}
                if u.get("output_tokens"):
                    usage["output_tokens"] = int(u["output_tokens"])
            elif et == "content_block_start" and isinstance(ev.get("content_block"), dict):
                idx = int(ev.get("index") or 0)
                cb = dict(ev["content_block"])
                if cb.get("type") == "tool_use":
                    cb["_args_buf"] = ""
                blocks[idx] = cb
            elif et == "content_block_delta" and isinstance(ev.get("delta"), dict):
                idx = int(ev.get("index") or 0)
                b = blocks.setdefault(idx, {"type": "text", "text": ""})
                d = ev["delta"]
                if d.get("type") == "text_delta":
                    b["text"] = str(b.get("text") or "") + str(d.get("text") or "")
                elif d.get("type") == "input_json_delta":
                    b["_args_buf"] = str(b.get("_args_buf") or "") + str(d.get("partial_json") or "")
        final_blocks: list[dict[str, Any]] = []
        has_tool_use = False
        for idx in sorted(blocks):
            b = blocks[idx]
            if b.get("type") == "tool_use":
                has_tool_use = True
                buf = str(b.pop("_args_buf", "") or "").strip()
                if buf:
                    try:
                        parsed_in = json.loads(buf)
                        if not isinstance(parsed_in, dict):
                            raise ValueError("tool input is not object")
                        b["input"] = parsed_in
                    except Exception as exc:
                        raise RuntimeError("上游 Anthropic 流式工具参数不完整") from exc
            final_blocks.append(b)
        if has_tool_use and not saw_stop:
            raise RuntimeError("上游 Anthropic 流式响应在工具调用完成前中断（未收到 message_stop）")
        return {"content": final_blocks, "usage": usage}

    # 3) OpenAI Chat Completions SSE
    text_parts: list[str] = []
    tc_map: dict[int, dict[str, Any]] = {}
    usage_out: dict[str, Any] = {}
    saw_done = "[DONE]" in raw
    saw_finish = False
    for ev in events:
        if isinstance(ev.get("error"), dict):
            raise RuntimeError(f"上游流式响应失败：{_sanitize_error_text(json.dumps(ev['error'], ensure_ascii=False))}")
        if isinstance(ev.get("usage"), dict):
            usage_out = ev["usage"]
        for ch in ev.get("choices") or []:
            if ch.get("finish_reason"):
                saw_finish = True
            delta = ch.get("delta") or {}
            if delta.get("content"):
                text_parts.append(str(delta["content"]))
            for tc in delta.get("tool_calls") or []:
                idx = int(tc.get("index") or 0)
                slot = tc_map.setdefault(idx, {"id": "", "type": "function", "function": {"name": "", "arguments": ""}})
                if tc.get("id"):
                    slot["id"] = str(tc["id"])
                fn = tc.get("function") or {}
                if fn.get("name"):
                    slot["function"]["name"] += str(fn["name"])
                if fn.get("arguments"):
                    slot["function"]["arguments"] += str(fn["arguments"])
    msg: dict[str, Any] = {"role": "assistant", "content": "".join(text_parts)}
    if tc_map:
        if not (saw_done or saw_finish):
            raise RuntimeError("上游流式响应在工具调用完成前中断")
        for slot in tc_map.values():
            raw_a = str(slot["function"].get("arguments") or "").strip() or "{}"
            try:
                parsed_a = json.loads(raw_a)
                if not isinstance(parsed_a, dict):
                    raise ValueError("not dict")
            except Exception as exc:
                raise RuntimeError("上游流式响应的工具参数 JSON 不完整") from exc
        msg["tool_calls"] = [tc_map[i] for i in sorted(tc_map)]
    return {"choices": [{"message": msg}], "usage": usage_out}


def _post_json(
    url: str,
    payload: dict[str, Any],
    headers: dict[str, str],
    *,
    api_format: str = "openai_chat",
    timeout_s: float = 90.0,
) -> dict[str, Any]:
    data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
    req_headers = {
        "Content-Type": "application/json; charset=utf-8",
        "Accept": "application/json, text/event-stream",
        "User-Agent": "APAP-AiAssistant/1.0",
        **headers,
    }
    safe_url = _safe_url_label(url)
    last_err: Exception | None = None
    for attempt in range(2):
        req = urllib.request.Request(url, data=data, method="POST", headers=req_headers)
        try:
            with _SAFE_OPENER.open(req, timeout=timeout_s) as resp:
                status = getattr(resp, "status", 200)
                ctype = str(resp.headers.get("Content-Type") or "")
                raw = resp.read().decode("utf-8", errors="replace").strip()
                if not raw:
                    raise RuntimeError(f"AI 接口返回空响应（HTTP {status}，URL={safe_url}），请检查协议格式与 Base URL 是否匹配。")
                if raw.startswith("{") or raw.startswith("["):
                    try:
                        parsed = json.loads(raw)
                        if isinstance(parsed, dict):
                            return parsed
                    except json.JSONDecodeError:
                        pass
                if "event-stream" in ctype.lower() or "data:" in raw[:200]:
                    sse_parsed = _parse_sse_to_response(raw, api_format)
                    if sse_parsed is not None:
                        return sse_parsed
                preview = _sanitize_error_text(raw, 160)
                raise RuntimeError(
                    f"AI 接口未返回有效 JSON（HTTP {status}, Content-Type={ctype or 'unknown'}）：{preview}"
                )
        except urllib.error.HTTPError as exc:
            body = ""
            try:
                body = _sanitize_error_text(exc.read().decode("utf-8", errors="replace"), 260)
            except Exception:
                pass
            if exc.code in (429, 500, 502, 503, 504) and attempt == 0:
                time.sleep(2.0)
                last_err = exc
                continue
            if exc.code == 401:
                raise RuntimeError("API Key 鉴权失败（401），请点右上角「API 配置」核对 Key 与协议格式。") from exc
            if exc.code == 404:
                raise RuntimeError(f"接口地址或模型不存在（404）：{safe_url}") from exc
            raise RuntimeError(f"AI 接口返回 HTTP {exc.code}：{body or exc.reason}") from exc
        except urllib.error.URLError as exc:
            raise RuntimeError(f"无法连接 AI 接口（{safe_url}）：{exc.reason}") from exc
        except TimeoutError as exc:
            raise RuntimeError("等待 AI 响应超时，请稍后重试。") from exc
    raise RuntimeError(f"AI 接口请求失败：{last_err}")


def _extract_system_and_convo(messages: list[dict[str, Any]]) -> tuple[str, list[dict[str, Any]]]:
    sys_parts: list[str] = []
    convo: list[dict[str, Any]] = []
    for m in messages:
        if m.get("role") == "system":
            if m.get("content"):
                sys_parts.append(str(m["content"]))
        else:
            convo.append(m)
    return "\n\n".join(sys_parts), convo


def _parse_json_object(raw: Any) -> dict[str, Any]:
    if isinstance(raw, dict):
        return raw
    if isinstance(raw, str):
        try:
            parsed = json.loads(raw)
            if isinstance(parsed, dict):
                return parsed
        except Exception:
            pass
    return {}


# ── 1. OpenAI Chat Completions ───────────────────────────────────────────────

def build_openai_chat_request(
    *,
    base_url: str,
    api_key: str,
    model: str,
    messages: list[dict[str, Any]],
    tools: list[dict[str, Any]],
    reasoning_effort: str = "default",
) -> tuple[str, dict[str, str], dict[str, Any]]:
    url = _normalize_openai_endpoint(base_url, "chat/completions")
    # 剥离可能存在的内部附加字段（如 _thought_signature）
    clean_msgs = []
    for m in messages:
        cm = {k: v for k, v in m.items() if not k.startswith("_")}
        if "tool_calls" in cm and isinstance(cm["tool_calls"], list):
            cm["tool_calls"] = [
                {k: v for k, v in tc.items() if not k.startswith("_")}
                for tc in cm["tool_calls"]
            ]
        clean_msgs.append(cm)
    payload: dict[str, Any] = {
        "model": model,
        "messages": clean_msgs,
        "temperature": 0.2,
        "stream": False,
    }
    if reasoning_effort in VALID_REASONING_EFFORTS and reasoning_effort != "default":
        payload["reasoning_effort"] = reasoning_effort
    if tools:
        payload["tools"] = tools
        payload["tool_choice"] = "auto"
    headers = {"Authorization": f"Bearer {api_key.strip()}"} if api_key.strip() else {}
    return url, headers, payload


# ── 2. OpenAI Responses API ──────────────────────────────────────────────────

def build_openai_responses_request(
    *,
    base_url: str,
    api_key: str,
    model: str,
    messages: list[dict[str, Any]],
    tools: list[dict[str, Any]],
    reasoning_effort: str = "default",
) -> tuple[str, dict[str, str], dict[str, Any]]:
    url = _normalize_openai_endpoint(base_url, "responses")
    instructions, convo = _extract_system_and_convo(messages)
    input_items: list[dict[str, Any]] = []
    for m in convo:
        role = m.get("role")
        content = str(m.get("content") or "")
        if role == "user":
            input_items.append({"role": "user", "content": content})
        elif role == "assistant":
            if content:
                input_items.append({"role": "assistant", "content": content})
            for tc in m.get("tool_calls") or []:
                fn = tc.get("function") or {}
                input_items.append({
                    "type": "function_call",
                    "call_id": str(tc.get("id") or f"call_{uuid4().hex[:8]}"),
                    "name": str(fn.get("name") or ""),
                    "arguments": fn.get("arguments") if isinstance(fn.get("arguments"), str) else json.dumps(fn.get("arguments") or {}, ensure_ascii=False),
                })
        elif role == "tool":
            input_items.append({
                "type": "function_call_output",
                "call_id": str(m.get("tool_call_id") or ""),
                "output": content,
            })

    resp_tools = []
    for t in tools:
        fn = t.get("function") or {}
        resp_tools.append({
            "type": "function",
            "name": str(fn.get("name") or ""),
            "description": str(fn.get("description") or ""),
            "parameters": fn.get("parameters") or {"type": "object", "properties": {}},
        })

    payload: dict[str, Any] = {
        "model": model,
        "input": input_items,
        "stream": False,
    }
    if reasoning_effort in VALID_REASONING_EFFORTS and reasoning_effort != "default":
        payload["reasoning"] = {"effort": reasoning_effort}
    if instructions:
        payload["instructions"] = instructions
    if resp_tools:
        payload["tools"] = resp_tools
        payload["tool_choice"] = "auto"

    headers = {"Authorization": f"Bearer {api_key.strip()}"} if api_key.strip() else {}
    return url, headers, payload


def parse_openai_responses_response(resp: dict[str, Any]) -> dict[str, Any]:
    texts: list[str] = []
    tool_calls: list[dict[str, Any]] = []
    for item in resp.get("output") or []:
        if not isinstance(item, dict):
            continue
        itype = item.get("type")
        if itype == "message":
            for part in item.get("content") or []:
                if isinstance(part, dict) and part.get("type") in ("output_text", "text") and part.get("text"):
                    texts.append(str(part["text"]))
        elif itype == "function_call":
            args = item.get("arguments")
            args_str = args if isinstance(args, str) else json.dumps(args or {}, ensure_ascii=False)
            tool_calls.append({
                "id": str(item.get("call_id") or item.get("id") or f"call_{uuid4().hex[:8]}"),
                "type": "function",
                "function": {
                    "name": str(item.get("name") or ""),
                    "arguments": args_str,
                },
            })

    text_out = "\n".join(texts).strip()
    if not text_out and isinstance(resp.get("output_text"), str):
        text_out = resp["output_text"]

    u = resp.get("usage") or {}
    pt = int(u.get("input_tokens") or 0)
    ct = int(u.get("output_tokens") or 0)
    tt = int(u.get("total_tokens") or (pt + ct))
    msg: dict[str, Any] = {"role": "assistant", "content": text_out}
    if tool_calls:
        msg["tool_calls"] = tool_calls
    return {
        "choices": [{"message": msg}],
        "usage": {"prompt_tokens": pt, "completion_tokens": ct, "total_tokens": tt},
    }


# ── 3. Anthropic Messages (原生) ──────────────────────────────────────────────

def build_anthropic_request(
    *,
    base_url: str,
    api_key: str,
    model: str,
    messages: list[dict[str, Any]],
    tools: list[dict[str, Any]],
    reasoning_effort: str = "default",
) -> tuple[str, dict[str, str], dict[str, Any]]:
    url = base_url.strip().rstrip("/")
    if not url.endswith("/messages"):
        url = f"{url}/messages" if url.endswith("/v1") else f"{url}/v1/messages"

    system_text, convo = _extract_system_and_convo(messages)
    anth_messages: list[dict[str, Any]] = []

    def _push(role: str, blocks: list[dict[str, Any]]) -> None:
        if not blocks:
            return
        if anth_messages and anth_messages[-1]["role"] == role:
            anth_messages[-1]["content"].extend(blocks)
        else:
            anth_messages.append({"role": role, "content": list(blocks)})

    for m in convo:
        role = m.get("role")
        content = str(m.get("content") or "")
        if role == "user":
            _push("user", [{"type": "text", "text": content}])
        elif role == "assistant":
            blocks: list[dict[str, Any]] = []
            if content:
                blocks.append({"type": "text", "text": content})
            for tc in m.get("tool_calls") or []:
                fn = tc.get("function") or {}
                blocks.append({
                    "type": "tool_use",
                    "id": str(tc.get("id") or f"toolu_{uuid4().hex[:8]}"),
                    "name": str(fn.get("name") or ""),
                    "input": _parse_json_object(fn.get("arguments")),
                })
            _push("assistant", blocks)
        elif role == "tool":
            _push("user", [{
                "type": "tool_result",
                "tool_use_id": str(m.get("tool_call_id") or ""),
                "content": content,
            }])

    anth_tools = []
    for t in tools:
        fn = t.get("function") or {}
        anth_tools.append({
            "name": str(fn.get("name") or ""),
            "description": str(fn.get("description") or ""),
            "input_schema": fn.get("parameters") or {"type": "object", "properties": {}},
        })

    payload: dict[str, Any] = {
        "model": model,
        "max_tokens": 4096,
        "stream": False,
        "messages": anth_messages,
    }
    if reasoning_effort in _ANTHROPIC_THINKING_BUDGETS:
        budget = _ANTHROPIC_THINKING_BUDGETS[reasoning_effort]
        payload["thinking"] = {"type": "enabled", "budget_tokens": budget}
        payload["max_tokens"] = budget + 4096
    else:
        payload["temperature"] = 0.2
        if reasoning_effort == "none":
            payload["thinking"] = {"type": "disabled"}
    if system_text:
        payload["system"] = system_text
    if anth_tools:
        payload["tools"] = anth_tools

    headers: dict[str, str] = {"anthropic-version": "2023-06-01"}
    if api_key.strip():
        headers["x-api-key"] = api_key.strip()
    return url, headers, payload


def parse_anthropic_response(resp: dict[str, Any]) -> dict[str, Any]:
    texts: list[str] = []
    tool_calls: list[dict[str, Any]] = []
    for block in resp.get("content") or []:
        if not isinstance(block, dict):
            continue
        btype = block.get("type")
        if btype == "text" and block.get("text"):
            texts.append(str(block["text"]))
        elif btype == "tool_use":
            tool_calls.append({
                "id": str(block.get("id") or f"toolu_{uuid4().hex[:8]}"),
                "type": "function",
                "function": {
                    "name": str(block.get("name") or ""),
                    "arguments": json.dumps(block.get("input") or {}, ensure_ascii=False),
                },
            })

    u = resp.get("usage") or {}
    pt = int(u.get("input_tokens") or 0)
    ct = int(u.get("output_tokens") or 0)
    msg: dict[str, Any] = {"role": "assistant", "content": "\n".join(texts).strip()}
    if tool_calls:
        msg["tool_calls"] = tool_calls
    return {
        "choices": [{"message": msg}],
        "usage": {"prompt_tokens": pt, "completion_tokens": ct, "total_tokens": pt + ct},
    }


# ── 4. Gemini Native generateContent ─────────────────────────────────────────

def _sanitize_gemini_schema(schema: Any) -> Any:
    if not isinstance(schema, dict):
        return schema
    allowed = ("type", "description", "enum", "properties", "required", "items")
    out: dict[str, Any] = {}
    for k in allowed:
        if k not in schema:
            continue
        v = schema[k]
        if k == "properties" and isinstance(v, dict):
            out[k] = {pk: _sanitize_gemini_schema(pv) for pk, pv in v.items()}
        elif k == "items" and isinstance(v, dict):
            out[k] = _sanitize_gemini_schema(v)
        else:
            out[k] = v
    return out


def build_gemini_request(
    *,
    base_url: str,
    api_key: str,
    model: str,
    messages: list[dict[str, Any]],
    tools: list[dict[str, Any]],
    reasoning_effort: str = "default",
) -> tuple[str, dict[str, str], dict[str, Any]]:
    url = base_url.strip().rstrip("/")
    encoded_model = urllib.parse.quote(model.strip(), safe="")
    if ":generateContent" not in url:
        if url.endswith("/v1beta") or url.endswith("/v1"):
            url = f"{url}/models/{encoded_model}:generateContent"
        else:
            url = f"{url}/v1beta/models/{encoded_model}:generateContent"

    system_text, convo = _extract_system_and_convo(messages)
    call_id_to_name: dict[str, str] = {}
    contents: list[dict[str, Any]] = []

    def _push(role: str, parts: list[dict[str, Any]]) -> None:
        if not parts:
            return
        if contents and contents[-1]["role"] == role:
            contents[-1]["parts"].extend(parts)
        else:
            contents.append({"role": role, "parts": list(parts)})

    for m in convo:
        role = m.get("role")
        content = str(m.get("content") or "")
        if role == "user":
            _push("user", [{"text": content}])
        elif role == "assistant":
            parts: list[dict[str, Any]] = []
            if content:
                parts.append({"text": content})
            for tc in m.get("tool_calls") or []:
                fn = tc.get("function") or {}
                cid = str(tc.get("id") or "")
                fname = str(fn.get("name") or "")
                if cid and fname:
                    call_id_to_name[cid] = fname
                part: dict[str, Any] = {
                    "functionCall": {
                        "name": fname,
                        "args": _parse_json_object(fn.get("arguments")),
                    }
                }
                if tc.get("_thought_signature"):
                    part["thoughtSignature"] = tc["_thought_signature"]
                parts.append(part)
            _push("model", parts)
        elif role == "tool":
            cid = str(m.get("tool_call_id") or "")
            fname = call_id_to_name.get(cid, "tool")
            try:
                parsed = json.loads(content)
                resp_obj = parsed if isinstance(parsed, dict) else {"result": parsed}
            except Exception:
                resp_obj = {"result": content}
            _push("user", [{
                "functionResponse": {
                    "name": fname,
                    "response": resp_obj,
                }
            }])

    gen_cfg: dict[str, Any] = {"temperature": 0.2}
    if reasoning_effort in _GEMINI_THINKING_BUDGETS:
        gen_cfg["thinkingConfig"] = {"thinkingBudget": _GEMINI_THINKING_BUDGETS[reasoning_effort]}
    payload: dict[str, Any] = {
        "contents": contents,
        "generationConfig": gen_cfg,
    }
    if system_text:
        payload["systemInstruction"] = {"parts": [{"text": system_text}]}
    if tools:
        decls = []
        for t in tools:
            fn = t.get("function") or {}
            decls.append({
                "name": str(fn.get("name") or ""),
                "description": str(fn.get("description") or ""),
                "parameters": _sanitize_gemini_schema(fn.get("parameters") or {"type": "object", "properties": {}}),
            })
        payload["tools"] = [{"functionDeclarations": decls}]

    headers: dict[str, str] = {}
    if api_key.strip():
        headers["x-goog-api-key"] = api_key.strip()
    return url, headers, payload


def parse_gemini_response(resp: dict[str, Any]) -> dict[str, Any]:
    candidates = resp.get("candidates") or []
    if not candidates:
        raise RuntimeError(f"Gemini 未返回候选回复：{json.dumps(resp, ensure_ascii=False)[:300]}")
    parts = ((candidates[0].get("content") or {}).get("parts")) or []
    texts: list[str] = []
    tool_calls: list[dict[str, Any]] = []
    for idx, part in enumerate(parts):
        if not isinstance(part, dict):
            continue
        if part.get("thought") is True:
            continue
        if part.get("text"):
            texts.append(str(part["text"]))
        if isinstance(part.get("functionCall"), dict):
            fc = part["functionCall"]
            fname = str(fc.get("name") or "")
            tc: dict[str, Any] = {
                "id": f"gemini_{idx}_{uuid4().hex[:6]}",
                "type": "function",
                "function": {
                    "name": fname,
                    "arguments": json.dumps(fc.get("args") or {}, ensure_ascii=False),
                },
            }
            if part.get("thoughtSignature"):
                tc["_thought_signature"] = part["thoughtSignature"]
            tool_calls.append(tc)

    u = resp.get("usageMetadata") or {}
    pt = int(u.get("promptTokenCount") or 0)
    ct = int(u.get("candidatesTokenCount") or 0)
    tt = int(u.get("totalTokenCount") or (pt + ct))
    msg: dict[str, Any] = {"role": "assistant", "content": "\n".join(texts).strip()}
    if tool_calls:
        msg["tool_calls"] = tool_calls
    return {
        "choices": [{"message": msg}],
        "usage": {"prompt_tokens": pt, "completion_tokens": ct, "total_tokens": tt},
    }


# ── Unified Dispatch ─────────────────────────────────────────────────────────

def call_llm(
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
    fmt = api_format if api_format in VALID_API_FORMATS else "openai_chat"
    eff = reasoning_effort if reasoning_effort in VALID_REASONING_EFFORTS else "default"
    if fmt == "openai_chat":
        url, headers, payload = build_openai_chat_request(
            base_url=base_url, api_key=api_key, model=model, messages=messages, tools=tools, reasoning_effort=eff
        )
        return _post_json(url, payload, headers, api_format=fmt, timeout_s=timeout_s)
    if fmt == "openai_responses":
        url, headers, payload = build_openai_responses_request(
            base_url=base_url, api_key=api_key, model=model, messages=messages, tools=tools, reasoning_effort=eff
        )
        return parse_openai_responses_response(_post_json(url, payload, headers, api_format=fmt, timeout_s=timeout_s))
    if fmt == "anthropic":
        url, headers, payload = build_anthropic_request(
            base_url=base_url, api_key=api_key, model=model, messages=messages, tools=tools, reasoning_effort=eff
        )
        return parse_anthropic_response(_post_json(url, payload, headers, api_format=fmt, timeout_s=timeout_s))
    if fmt == "gemini":
        url, headers, payload = build_gemini_request(
            base_url=base_url, api_key=api_key, model=model, messages=messages, tools=tools, reasoning_effort=eff
        )
        return parse_gemini_response(_post_json(url, payload, headers, api_format=fmt, timeout_s=timeout_s))
    raise ValueError(f"不支持的协议格式：{api_format}")
