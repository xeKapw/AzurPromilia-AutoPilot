"""APAP 内置 AI 助手 —— 挂机大管家工具集（战报复盘/补扫/诊断导出/配置管家/更新与基线对比）。

全部委托到 APAP 现有后端接口，零侵入核心飞行链路，所有写操作均经过严格白名单与只读门控。
"""
from __future__ import annotations

import json
from datetime import datetime
from pathlib import Path
from typing import Any, Callable

from skibo.route_doctor import _format_local_time, backup_route

VALID_MAPS = ("sprout_valley", "felis")

APPEARANCE_KEYS = frozenset({"theme", "palette", "corner", "reduced_motion", "accent"})
UI_PREFERENCE_KEYS = frozenset({
    "last_map_id",
    "persistent_coordinates",
    "persistent_scan",
    "persistent_auto_refresh",
    "persistent_coverage",
    "special_icon_model",
})
GATHERING_CONFIG_KEYS = frozenset({
    "interact_roi",
    "loot_roi",
    "interact_key",
    "prompt_text",
    "default_gather_seconds",
    "prompt_wait_timeout",
    "loot_read_delay",
})
# 仅供内部结构化机制维护的字段（均有专属安全接口，不通过通用 config_set 覆写）
BLOCKED_INTERNAL_TASK_KEYS = frozenset({"_地图探索偏好", "_起飞方式已确认", "_多图巡航航线"})


def _fmt_epoch_local(ts: Any) -> str | None:
    if not isinstance(ts, (int, float)) or ts <= 0:
        return None
    try:
        return datetime.fromtimestamp(float(ts)).astimezone().strftime("%Y-%m-%d %H:%M:%S")
    except Exception:
        return None


def _compact_pos(raw: Any) -> list[float] | None:
    if isinstance(raw, (list, tuple)) and len(raw) >= 2:
        try:
            return [round(float(raw[0]), 1), round(float(raw[1]), 1)]
        except Exception:
            return None
    return None


def get_daily_summary(api: Any, *, map_id: str | None = None) -> dict[str, Any]:
    """汇总每日战报：最近巡航结果、特殊奇波/闪光发现、奇波蛋覆盖与漏扫、审核标记及采集统计。"""
    mids = [map_id] if (map_id in VALID_MAPS) else list(VALID_MAPS)
    maps_out: dict[str, Any] = {}

    for mid in mids:
        reviews_map: dict[str, Any] = {}
        if callable(getattr(api, "discovery_reviews", None)):
            try:
                rv = api.discovery_reviews(mid) or {}
                if isinstance(rv.get("reviews"), dict):
                    reviews_map = rv["reviews"]
            except Exception:
                pass

        # 1. 最近一次运行结果
        last_res_summary = None
        if callable(getattr(api, "last_result", None)):
            try:
                lr = api.last_result(mid) or {}
                r = lr.get("result")
                if isinstance(r, dict):
                    last_res_summary = {
                        "run_id": r.get("run_id"),
                        "status": r.get("status"),
                        "outcome": r.get("outcome"),
                        "reason": r.get("reason"),
                        "route_ids": r.get("route_ids") or [],
                        "elapsed_seconds": r.get("elapsed_seconds"),
                        "finished_at": _format_local_time(r.get("finished_at")),
                    }
            except Exception:
                pass

        # 2. 特殊奇波 / 闪光发现
        sightings_out: dict[str, Any] = {"group_count": 0, "active_unreviewed": 0, "items": []}
        if callable(getattr(api, "sightings", None)):
            try:
                sr = api.sightings(mid) or {}
                sd = sr.get("data") if isinstance(sr.get("data"), dict) else {}
                groups = list(sd.get("groups") or [])
                items = []
                unreviewed = 0
                for g in groups[:20]:
                    if not isinstance(g, dict):
                        continue
                    rkey = f"sightings:{g.get('group_id') or g.get('ref') or g.get('id')}"
                    rev = reviews_map.get(rkey)
                    rev_status = rev.get("status") if isinstance(rev, dict) else "active"
                    if rev_status == "active":
                        unreviewed += 1
                    items.append({
                        "review_key": rkey,
                        "site": g.get("fixed_site_label") or g.get("fixed_site_id") or "",
                        "position": _compact_pos(g.get("position") or g.get("estimated_position")),
                        "classification": g.get("classification"),
                        "suspected": bool(g.get("suspected") or g.get("boss_suspect")),
                        "review_status": rev_status,
                        "run_id": g.get("run_id"),
                        "last_seen": _fmt_epoch_local(g.get("last_seen")),
                    })
                sightings_out = {
                    "group_count": int(sd.get("group_count") or len(groups)),
                    "located_count": int(sd.get("located_count") or 0),
                    "active_unreviewed": unreviewed,
                    "items": items[:15],
                }
            except Exception:
                pass

        # 3. 奇波蛋发现与待补扫点
        eggs_out: dict[str, Any] = {"group_count": 0, "pending_count": 0, "active_unreviewed": 0, "items": []}
        if callable(getattr(api, "eggs", None)):
            try:
                er = api.eggs(mid) or {}
                ed = er.get("data") if isinstance(er.get("data"), dict) else {}
                groups = list(ed.get("groups") or [])
                pending = list(ed.get("pending") or [])
                items = []
                unreviewed = 0
                vanished = 0
                for g in groups:
                    if not isinstance(g, dict):
                        continue
                    rkey = f"eggs:{g.get('group_id') or g.get('ref') or g.get('id')}"
                    rev = reviews_map.get(rkey)
                    rev_status = rev.get("status") if isinstance(rev, dict) else "active"
                    if g.get("vanished"):
                        vanished += 1
                    if rev_status == "active":
                        unreviewed += 1
                        if len(items) < 12:
                            items.append({
                                "review_key": rkey,
                                "site": g.get("fixed_site_label") or g.get("fixed_site_id") or "",
                                "position": _compact_pos(g.get("position") or g.get("estimated_position")),
                                "vanished": bool(g.get("vanished")),
                                "run_id": g.get("run_id"),
                            })
                eggs_out = {
                    "group_count": int(ed.get("group_count") or len(groups)),
                    "located_count": int(ed.get("located_count") or 0),
                    "pending_count": int(ed.get("pending_count") or len(pending)),
                    "vanished_count": vanished,
                    "active_unreviewed": unreviewed,
                    "active_items_sample": items,
                }
            except Exception:
                pass

        maps_out[mid] = {
            "last_result": last_res_summary,
            "sightings": sightings_out,
            "eggs": eggs_out,
        }

    # 4. 采集统计（全局）
    gathering_summary = None
    if callable(getattr(api, "gathering_state", None)):
        try:
            gs = api.gathering_state(map_id) or {}
            sm = gs.get("summary")
            if isinstance(sm, dict):
                gathering_summary = {
                    "total_actions": sm.get("total_actions", 0),
                    "total_items": sm.get("total_items", 0),
                    "unique_items": sm.get("unique_items", 0),
                    "top_items": list((sm.get("by_item") or [])[:8]),
                }
        except Exception:
            pass

    return {
        "ok": True,
        "generated_at": datetime.now().astimezone().strftime("%Y-%m-%d %H:%M:%S"),
        "maps": maps_out,
        "gathering": gathering_summary,
    }


def review_discovery(api: Any, *, map_id: str, key: str, status: str, readonly: bool = False) -> dict[str, Any]:
    if readonly:
        return {"ok": False, "error": "只读模式下无法标记发现状态"}
    if map_id not in VALID_MAPS:
        return {"ok": False, "error": f"不支持的地图 ID：{map_id}"}
    if status not in ("captured", "false_positive", "active"):
        return {"ok": False, "error": "status 仅支持 captured / false_positive / active"}
    res = api.set_discovery_review(map_id, key, status)
    return {
        "ok": bool(res.get("ok")),
        "map_id": map_id,
        "key": key,
        "status": status,
        "error": res.get("error"),
    }


def generate_pending_route(
    api: Any,
    *,
    map_id: str,
    save_and_activate: bool = False,
    readonly: bool = False,
    on_routes_changed: Callable[[str], None] | None = None,
) -> dict[str, Any]:
    """为指定地图尚未覆盖/待补扫的点位生成补扫路线预览，可选直接保存并激活。"""
    if readonly:
        return {"ok": False, "error": "只读模式下无法生成补扫路线"}
    if map_id not in VALID_MAPS:
        return {"ok": False, "error": f"不支持的地图 ID：{map_id}"}

    res = api.generate_route_previews(map_id, scope="pending")
    raw_routes: list[dict[str, Any]] = []
    if isinstance(res.get("routes"), list):
        raw_routes = [r for r in res["routes"] if isinstance(r, dict)]
    elif isinstance(res.get("route"), dict):
        raw_routes = [res["route"]]

    saved_ids: list[str] = []
    save_errors: list[str] = []
    if save_and_activate and raw_routes:
        for r in raw_routes:
            save_res = api.save_routes(map_id, r, activate=True)
            rid = str(r.get("id") or r.get("route_id") or "")
            if isinstance(save_res, dict) and save_res.get("ok") is False:
                save_errors.append(f"{rid or 'route'}: {save_res.get('error') or '保存失败'}")
            elif rid:
                saved_ids.append(rid)
        if saved_ids and on_routes_changed:
            try:
                on_routes_changed(map_id)
            except Exception:
                pass

    previews = [
        {
            "id": r.get("id") or r.get("route_id"),
            "name": r.get("name"),
            "waypoints": len(r.get("waypoints") or []),
        }
        for r in raw_routes
    ]
    return {
        "ok": not save_errors,
        "map_id": map_id,
        "generated_count": len(previews),
        "saved_and_activated": bool(save_and_activate and saved_ids and not save_errors),
        "saved_ids": saved_ids,
        "save_errors": save_errors,
        "routes": previews,
        "message": res.get("message") or ("当前没有需要补扫的遗漏点位" if not previews else f"已生成 {len(previews)} 条补扫路线"),
    }


def export_diagnostic_bundle_tool(
    api: Any,
    data_root: Path,
    *,
    run_id: str | None = None,
    run_ids: list[str] | None = None,
    open_folder: bool = True,
    readonly: bool = False,
) -> dict[str, Any]:
    """一键导出官方 APAP 诊断包 zip（绝不包含本地 AI API Key 与聊天记录），便于用户直接反馈给作者。"""
    if readonly:
        return {"ok": False, "error": "只读模式下不可写出诊断包"}
    from skibo.diag_export import export_diagnostic_bundle

    env_info = None
    if callable(getattr(api, "environment", None)):
        try:
            env_info = api.environment()
        except Exception:
            env_info = None

    clean_ids = [str(x).strip() for x in (run_ids or []) if isinstance(x, str) and str(x).strip()] or None
    clean_id = str(run_id).strip() if isinstance(run_id, str) and run_id.strip() else None
    result = export_diagnostic_bundle(
        Path(data_root),
        run_id=clean_id,
        run_ids=clean_ids,
        environment=env_info,
        open_folder=bool(open_folder),
    )
    return {
        "ok": True,
        "filename": result.get("filename"),
        "size_bytes": result.get("size_bytes"),
        "file_count": result.get("file_count"),
        "run_id": result.get("run_id"),
        "run_ids": result.get("run_ids"),
        "run_count": result.get("run_count"),
        "opened_folder": result.get("opened_folder"),
        "export_dir": str(Path(data_root) / "diagnostics_exports"),
    }


def inspect_settings(
    api: Any,
    *,
    category: str | None = None,
    keyword: str | None = None,
) -> dict[str, Any]:
    """读取整个 APAP 软件全部配置（巡航任务全量参数/日志与诊断开关/速度/外观/常驻偏好/报警/探索度/采集）。"""
    schema = api.config_schema() if callable(getattr(api, "config_schema", None)) else {}
    cat_filter = str(category or "").strip().lower()
    kw_filter = str(keyword or "").strip().lower()
    filtered_mode = bool(cat_filter or kw_filter)

    task_by_category: dict[str, dict[str, Any]] = {}
    dropdown_options: dict[str, list[Any]] = {}
    matched_items: list[dict[str, Any]] = []
    warnings: list[str] = []

    for cat in schema.get("categories") or []:
        if not isinstance(cat, dict):
            continue
        cat_label = str(cat.get("label") or cat.get("id") or "其他")
        cat_id = str(cat.get("id") or "")
        cat_match = not cat_filter or (cat_filter in cat_label.lower() or cat_filter in cat_id.lower())
        for item in cat.get("items") or []:
            if not isinstance(item, dict):
                continue
            key = str(item.get("key") or "")
            if not key:
                continue
            app_info = item.get("applicability") if isinstance(item.get("applicability"), dict) else {}
            comb_reason = app_info.get("combination_reason")
            if comb_reason and comb_reason not in warnings:
                warnings.append(str(comb_reason))

            desc = str(item.get("description") or "")
            opts = item.get("options") if (item.get("options") and key != "巡航航线") else None

            if filtered_mode:
                kw_match = not kw_filter or (
                    kw_filter in key.lower() or kw_filter in desc.lower() or kw_filter in cat_label.lower()
                )
                if cat_match and kw_match:
                    row: dict[str, Any] = {
                        "category": cat_label,
                        "key": key,
                        "value": item.get("value"),
                        "default": item.get("default"),
                        "type": item.get("type"),
                        "description": desc[:160],
                    }
                    if opts:
                        row["options"] = opts
                    matched_items.append(row)
            else:
                if key == "巡航航线":
                    continue
                task_by_category.setdefault(cat_label, {})[key] = item.get("value")
                if opts:
                    dropdown_options[key] = opts

    # 外观设置
    appearance_cfg = None
    if callable(getattr(api, "appearance", None)):
        try:
            ap = api.appearance() or {}
            appearance_cfg = ap.get("settings") if isinstance(ap.get("settings"), dict) else None
        except Exception:
            pass

    # 界面与常驻扫描偏好
    ui_prefs = None
    if callable(getattr(api, "ui_preferences", None)):
        try:
            up = api.ui_preferences() or {}
            raw_up = up.get("preferences")
            if isinstance(raw_up, dict):
                ui_prefs = {k: raw_up.get(k) for k in UI_PREFERENCE_KEYS if k in raw_up}
        except Exception:
            pass

    # 特殊奇波报警
    alarm_info = None
    alarm_obj = getattr(api, "special_kibo_alarm", None)
    if alarm_obj is not None and callable(getattr(alarm_obj, "read", None)):
        try:
            a = alarm_obj.read() or {}
            alarm_info = {
                "enabled": a.get("enabled"),
                "custom_sound": a.get("custom_sound"),
                "filename": a.get("filename"),
            }
        except Exception:
            pass

    # 按地图探索度与遮罩偏好
    map_exploration: dict[str, Any] = {}
    if callable(getattr(api, "map_exploration", None)):
        for mid in VALID_MAPS:
            try:
                me = api.map_exploration(mid) or {}
                if me.get("ok") is not False:
                    map_exploration[mid] = {
                        "preference": me.get("preference"),
                        "mask": (me.get("preference") or {}).get("mask") if isinstance(me.get("preference"), dict) else None,
                    }
            except Exception:
                pass

    # 采集配置
    gathering_cfg = None
    if callable(getattr(api, "gathering_state", None)):
        try:
            gs = api.gathering_state() or {}
            if isinstance(gs.get("config"), dict):
                gathering_cfg = gs["config"]
        except Exception:
            pass

    out: dict[str, Any] = {
        "ok": True,
        "ready": bool(schema.get("ready", True)),
        "active_map_id": schema.get("map_id"),
        "map_route_selections": schema.get("map_route_selections") or {},
        "combination_warnings": warnings,
        "appearance": appearance_cfg,
        "ui_preferences": ui_prefs,
        "special_kibo_alarm": alarm_info,
        "map_exploration": map_exploration,
        "gathering_config": gathering_cfg,
    }
    if filtered_mode:
        out["filter"] = {"category": category, "keyword": keyword}
        out["matched_count"] = len(matched_items)
        out["matched_items"] = matched_items[:35]
    else:
        out["task_config"] = task_by_category
        out["dropdown_options"] = dropdown_options
    return out


def _apply_one_setting(
    api: Any,
    *,
    key: str,
    value: Any = None,
    domain: str | None = None,
    map_id: str | None = None,
    reset: bool = False,
    known_task_items: dict[str, dict[str, Any]],
) -> dict[str, Any]:
    k = str(key or "").strip()
    dom = str(domain or "").strip().lower()
    if not k:
        return {"ok": False, "error": "缺少配置项名称 key"}

    # 1. 特殊奇波报警
    if dom == "alarm" or k in ("特殊奇波报警", "special_kibo_alarm"):
        if not isinstance(value, bool):
            return {"ok": False, "key": k, "error": "特殊奇波报警必须是布尔值 true / false"}
        res = api.change_special_kibo_alarm(enabled=value)
        return {"ok": True, "domain": "alarm", "key": "特殊奇波报警", "value": bool(res.get("enabled", value))}

    # 2. 按地图探索度 / 小地图遮挡掩膜
    if dom == "exploration" or k in ("探索度偏好", "exploration_choice"):
        if map_id not in VALID_MAPS:
            return {"ok": False, "key": k, "error": "修改探索度偏好必须指定 map_id（sprout_valley 或 felis）"}
        choice = str(value or "").strip().lower()
        if choice not in ("high", "low"):
            return {"ok": False, "key": k, "error": "探索度偏好仅支持 high 或 low"}
        res = api.map_exploration(map_id, choice=choice)
        if isinstance(res, dict) and res.get("ok") is False:
            return {"ok": False, "domain": "exploration", "key": k, "error": res.get("error") or "设置探索度失败"}
        return {"ok": True, "domain": "exploration", "key": "探索度偏好", "map_id": map_id, "value": choice}

    if k == "小地图图标遮挡掩膜" and map_id in VALID_MAPS and callable(getattr(api, "map_exploration", None)):
        if not isinstance(value, bool):
            return {"ok": False, "key": k, "error": "小地图图标遮挡掩膜必须是布尔值 true / false"}
        res = api.map_exploration(map_id, mask=value)
        if isinstance(res, dict) and res.get("ok") is False:
            return {"ok": False, "domain": "exploration", "key": k, "error": res.get("error") or "设置掩膜失败"}
        return {"ok": True, "domain": "exploration", "key": k, "map_id": map_id, "value": value}

    # 3. 外观设置
    if dom == "appearance" or k in APPEARANCE_KEYS:
        if k not in APPEARANCE_KEYS:
            return {"ok": False, "key": k, "error": f"不支持的外观配置项：{k}"}
        res = api.set_appearance({k: value})
        if isinstance(res, dict) and res.get("ok") is False:
            return {"ok": False, "domain": "appearance", "key": k, "error": res.get("error") or "修改外观失败"}
        return {"ok": True, "domain": "appearance", "key": k, "value": (res.get("settings") or {}).get(k, value)}

    # 4. 界面与常驻扫描偏好
    if dom == "ui_preferences" or k in UI_PREFERENCE_KEYS:
        if k not in UI_PREFERENCE_KEYS:
            return {"ok": False, "key": k, "error": f"不支持的界面偏好项：{k}"}
        res = api.set_ui_preferences({k: value})
        if isinstance(res, dict) and res.get("ok") is False:
            return {"ok": False, "domain": "ui_preferences", "key": k, "error": res.get("error") or "修改界面偏好失败"}
        return {"ok": True, "domain": "ui_preferences", "key": k, "value": (res.get("preferences") or {}).get(k, value)}

    # 5. 采集配置
    if dom == "gathering" or k in GATHERING_CONFIG_KEYS:
        if k not in GATHERING_CONFIG_KEYS:
            return {"ok": False, "key": k, "error": f"不支持的采集配置项：{k}"}
        res = api.update_gathering_config({k: value})
        if isinstance(res, dict) and res.get("ok") is False:
            return {"ok": False, "domain": "gathering", "key": k, "error": res.get("error") or "修改采集配置失败"}
        return {"ok": True, "domain": "gathering", "key": k, "value": (res.get("config") or {}).get(k, value)}

    # 6. 巡航任务全量配置（覆盖速度、日志/调试/诊断开关、镜头、小地图、冲刺、快扫、热键、截图后端等全部配置）
    if k in BLOCKED_INTERNAL_TASK_KEYS:
        return {"ok": False, "key": k, "error": f"「{k}」为内部结构化字段，请使用对应的路线/定时/探索度工具操作"}

    if reset:
        res = api.config_reset(k)
        if isinstance(res, dict) and res.get("ok") is False:
            return {"ok": False, "domain": "task", "key": k, "error": res.get("error") or "恢复默认配置失败"}
        return {"ok": True, "domain": "task", "key": k, "reset": True, "value": res.get("value")}

    if known_task_items and k not in known_task_items:
        return {
            "ok": False,
            "domain": "task",
            "key": k,
            "error": f"未找到配置项「{k}」，请先调用 inspect_settings 核对准确键名",
        }

    # 按 schema 已有默认类型做温和数值对齐（例如 int 传给 float 项），绝不静默把字符串强转布尔
    meta = known_task_items.get(k) or {}
    cur_or_def = meta.get("default") if meta.get("default") is not None else meta.get("value")
    coerced = value
    if isinstance(cur_or_def, float) and isinstance(value, int) and type(value) is not bool:
        coerced = float(value)

    res = api.config_set(k, coerced)
    if not res.get("ok"):
        return {"ok": False, "domain": "task", "key": k, "error": res.get("error") or "修改配置失败"}
    return {
        "ok": True,
        "domain": "task",
        "key": k,
        "before": meta.get("value"),
        "value": res.get("value", coerced),
    }


def update_setting(
    api: Any,
    *,
    key: str | None = None,
    value: Any = None,
    domain: str | None = None,
    map_id: str | None = None,
    reset: bool = False,
    updates: list[dict[str, Any]] | None = None,
    readonly: bool = False,
) -> dict[str, Any]:
    """修改 APAP 任意配置项（支持单项或批量 updates，覆盖任务全量参数、日志/诊断开关、速度、外观、界面偏好、报警、探索度与采集）。"""
    if readonly:
        return {"ok": False, "error": "只读模式下无法修改配置"}

    known_task_items: dict[str, dict[str, Any]] = {}
    if callable(getattr(api, "config_schema", None)):
        try:
            schema = api.config_schema() or {}
            for cat in schema.get("categories") or []:
                for item in (cat or {}).get("items") or []:
                    if isinstance(item, dict) and item.get("key"):
                        known_task_items[str(item["key"])] = item
        except Exception:
            pass

    if isinstance(updates, list) and updates:
        results: list[dict[str, Any]] = []
        errors: list[str] = []
        for entry in updates:
            if not isinstance(entry, dict):
                errors.append("无效的配置项条目")
                continue
            r = _apply_one_setting(
                api,
                key=str(entry.get("key") or ""),
                value=entry.get("value"),
                domain=entry.get("domain"),
                map_id=entry.get("map_id") or map_id,
                reset=bool(entry.get("reset", False)),
                known_task_items=known_task_items,
            )
            results.append(r)
            if not r.get("ok"):
                errors.append(f"{entry.get('key')}: {r.get('error')}")
        return {
            "ok": not errors,
            "applied_count": sum(1 for r in results if r.get("ok")),
            "total_count": len(results),
            "results": results,
            "errors": errors,
        }

    return _apply_one_setting(
        api,
        key=str(key or ""),
        value=value,
        domain=domain,
        map_id=map_id,
        reset=bool(reset),
        known_task_items=known_task_items,
    )


def _load_baseline_routes(data_root: Path, resource_root: Path) -> dict[str, dict[str, dict[str, Any]]]:
    for cand in (
        Path(resource_root) / "special_kibo_outputs" / "patrol_routes_baseline.json",
        Path(data_root) / "special_kibo_outputs" / "patrol_routes_baseline.json",
    ):
        if cand.is_file():
            try:
                raw = json.loads(cand.read_text(encoding="utf-8"))
                maps = raw.get("maps") if isinstance(raw, dict) else {}
                out: dict[str, dict[str, dict[str, Any]]] = {}
                if isinstance(maps, dict):
                    for mid, block in maps.items():
                        routes = (block or {}).get("routes") if isinstance(block, dict) else []
                        if isinstance(routes, dict):
                            out[str(mid)] = {
                                str(r.get("id") or r.get("route_id") or rk): r
                                for rk, r in routes.items()
                                if isinstance(r, dict)
                            }
                        elif isinstance(routes, list):
                            out[str(mid)] = {
                                str(r.get("id") or r.get("route_id") or ""): r
                                for r in routes
                                if isinstance(r, dict) and (r.get("id") or r.get("route_id"))
                            }
                return out
            except Exception:
                continue
    return {}


def _diff_two_routes(local_r: dict[str, Any], base_r: dict[str, Any]) -> list[str]:
    lwps = local_r.get("waypoints") or []
    bwps = base_r.get("waypoints") or []
    diffs: list[str] = []
    if len(lwps) != len(bwps):
        diffs.append(f"航点数不同(本地 {len(lwps)} vs 官方 {len(bwps)})")
    for idx in range(min(len(lwps), len(bwps))):
        lw, bw = lwps[idx], bwps[idx]
        bits = []
        if abs(float(lw.get("x", 0)) - float(bw.get("x", 0))) > 0.2 or abs(float(lw.get("y", 0)) - float(bw.get("y", 0))) > 0.2:
            bits.append("XY")
        if lw.get("actions") != bw.get("actions"):
            bits.append("actions")
        if lw.get("altitude_seconds") != bw.get("altitude_seconds") or lw.get("altitude_mode") != bw.get("altitude_mode"):
            bits.append("altitude")
        if bool(lw.get("must_reach")) != bool(bw.get("must_reach")):
            bits.append("must_reach")
        if bits:
            diffs.append(f"w{idx:02d}({'+'.join(bits)})")
    return diffs


def check_updates_and_route_diff(
    api: Any,
    data_root: Path,
    resource_root: Path,
    *,
    map_id: str | None = None,
    check_github: bool = True,
) -> dict[str, Any]:
    """检查 APAP 最新 GitHub 版本，并对比本地路线与官方基线的逐航点差异。"""
    from skibo.github_update import CURRENT_VERSION, check_github_updates

    current_ver = CURRENT_VERSION
    ident = getattr(api, "identity", None)
    if ident is not None and callable(getattr(ident, "summary", None)):
        try:
            current_ver = str((ident.summary() or {}).get("app_version") or CURRENT_VERSION)
        except Exception:
            pass

    update_info: dict[str, Any] = {"current_version": current_ver, "checked": False}
    if check_github:
        try:
            upd = check_github_updates(current_ver, timeout=10.0)
            update_info = {
                "checked": True,
                "current_version": upd.get("current_version", current_ver),
                "latest_version": upd.get("latest_version"),
                "has_update": bool(upd.get("has_update")),
                "release_name": upd.get("release_name") or upd.get("name"),
                "published_at": _format_local_time(upd.get("published_at")),
                "release_url": upd.get("html_url") or upd.get("release_url"),
                "notes_preview": str(upd.get("body") or upd.get("notes") or "")[:500],
            }
        except Exception as exc:
            update_info = {
                "checked": False,
                "current_version": current_ver,
                "error": f"检查 GitHub 更新失败：{exc}",
            }

    baseline_by_map = _load_baseline_routes(data_root, resource_root)
    mids = [map_id] if (map_id in VALID_MAPS) else list(VALID_MAPS)
    diffs_by_map: dict[str, Any] = {}

    for mid in mids:
        store = api.route_store(mid) if callable(getattr(api, "route_store", None)) else {}
        local_list = (store.get("route_store") or {}).get("routes") or store.get("routes") or []
        local_map = {
            str(r.get("id") or r.get("route_id") or ""): r
            for r in local_list
            if isinstance(r, dict) and (r.get("id") or r.get("route_id"))
        }
        base_map = baseline_by_map.get(mid) or {}

        identical = 0
        modified: list[dict[str, Any]] = []
        custom_only: list[str] = []
        baseline_only = [rid for rid in base_map if rid not in local_map]

        for rid, lr in local_map.items():
            if rid not in base_map:
                custom_only.append(rid)
                continue
            d = _diff_two_routes(lr, base_map[rid])
            if not d:
                identical += 1
            else:
                modified.append({
                    "route_id": rid,
                    "name": lr.get("name") or "",
                    "diff_count": len(d),
                    "diffs": d[:12],
                })

        diffs_by_map[mid] = {
            "baseline_loaded": bool(base_map),
            "identical_count": identical,
            "modified_routes": modified,
            "custom_only_routes": custom_only,
            "baseline_only_routes": baseline_only,
        }

    return {
        "ok": True,
        "update": update_info,
        "route_diffs": diffs_by_map,
    }


def reset_route_to_official(
    api: Any,
    data_root: Path,
    *,
    map_id: str,
    route_id: str,
    readonly: bool = False,
    on_routes_changed: Callable[[str], None] | None = None,
) -> dict[str, Any]:
    """先自动备份本地路线，再重置指定路线为官方基线版本（可随时用 rollback_route 恢复）。"""
    if readonly:
        return {"ok": False, "error": "只读模式下无法重置路线"}
    if map_id not in VALID_MAPS:
        return {"ok": False, "error": f"不支持的地图 ID：{map_id}"}
    store = api.route_store(map_id)
    routes = (store.get("route_store") or {}).get("routes") or store.get("routes") or []
    cur = next((r for r in routes if (r.get("id") or r.get("route_id")) == route_id), None)
    bak_id = None
    if cur is not None:
        bak = backup_route(Path(data_root), map_id, cur, note="重置为官方基线前自动备份")
        bak_id = bak.get("backup_id")
    rst_res = api.reset_routes(map_id, route_id)
    if isinstance(rst_res, dict) and rst_res.get("ok") is False:
        return {"ok": False, "map_id": map_id, "route_id": route_id, "error": rst_res.get("error") or "重置路线失败"}
    if on_routes_changed:
        try:
            on_routes_changed(map_id)
        except Exception:
            pass
    return {
        "ok": True,
        "map_id": map_id,
        "route_id": route_id,
        "backup_id": bak_id,
        "message": f"已将 {route_id} 重置为官方基线（重置前原版本已自动备份：{bak_id}）",
    }
