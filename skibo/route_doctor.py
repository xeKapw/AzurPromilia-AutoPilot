"""AI 路线医生 —— 确定性诊断、3D/边界模拟、安全补丁护栏与备份回滚引擎。

本模块完全独立于核心飞行控制链路，只读取地图资产、运行日志与路线存储，
为前端「一键体检」和受控 AI 修复 Agent 提供精确、可复现的结构化数据。
"""
from __future__ import annotations

import copy
import json
import math
from dataclasses import asdict, is_dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

UNITS_PER_METER = 3.2768
CRUISE_SPEED_MPS_APPROX = 9.1
BOSS_CLEARANCE_MIN_M = 62.5
MAX_SINGLE_WP_XY_SHIFT_M = 60.0
MIN_SAFE_AGL_M = 18.0
MAX_IDEAL_SCAN_AGL_M = 59.2
MIN_SAFE_BOUNDARY_CLR_M = 15.0

NORMAL_ANCHOR_REASONS = frozenset({
    "must_reach_confirmation",
    "endpoint_confirmation",
    "route_end_confirmation",
    "initial_anchor",
    "teleport_arrival",
})


def _load_map_asset(resource_root: Path, map_id: str) -> dict[str, Any] | None:
    p = resource_root / "assets" / "map" / f"{map_id}.json"
    if not p.is_file():
        return None
    try:
        return json.loads(p.read_text(encoding="utf-8"))
    except Exception:
        return None


def _load_elevation(resource_root: Path, map_id: str):
    try:
        from src.autopilot import terrain_altitude as ta
        elev_path = resource_root / "assets" / "map" / "elevation" / f"{map_id}.json"
        if not elev_path.is_file():
            return None
        return ta.load_elevation_field(resource_root, map_id)
    except Exception:
        return None


def _build_boundary_controller(map_asset: dict[str, Any] | None):
    if not isinstance(map_asset, dict):
        return None
    raw_boundary = map_asset.get("boundary")
    if not isinstance(raw_boundary, list) or len(raw_boundary) < 3:
        return None
    try:
        from src.map.wasd_navigation import CruiseTestController
        boundary = [(float(pt[0]), float(pt[1])) for pt in raw_boundary]
        return CruiseTestController(boundary=boundary)
    except Exception:
        return None


def _format_local_time(raw: Any) -> str | None:
    if not isinstance(raw, str) or not raw.strip():
        return None
    s = raw.strip()
    try:
        dt = datetime.fromisoformat(s.replace("Z", "+00:00"))
        if dt.tzinfo is None:
            dt = dt.replace(tzinfo=timezone.utc)
        local_dt = dt.astimezone()
        return local_dt.strftime("%Y-%m-%d %H:%M:%S (UTC%z)")
    except Exception:
        return s


def _finding_to_dict(finding: Any) -> dict[str, Any]:
    if is_dataclass(finding):
        return asdict(finding)
    if isinstance(finding, dict):
        return dict(finding)
    return {"message": str(finding)}


def summarize_latest_route_runs(
    data_root: Path,
    map_id: str,
    route_id: str,
    *,
    resource_root: Path | None = None,
    max_runs: int = 2,
    min_mtime: float | None = None,
) -> list[dict[str, Any]]:
    """扫描最近包含目标路线的实飞 checkpoint，提炼 <1.5KB 的结构化卡点摘要。"""
    ckpt_root = data_root / "checkpoints" / "short_full_patrol"
    if not ckpt_root.is_dir():
        return []

    field = _load_elevation(resource_root, map_id) if resource_root is not None else None
    from src.autopilot import terrain_altitude as ta

    candidates: list[tuple[float, Path]] = []
    for d in ckpt_root.iterdir():
        if not d.is_dir():
            continue
        sp = d / "summary.json"
        if sp.is_file():
            try:
                mt = sp.stat().st_mtime
                if min_mtime is not None and mt < min_mtime:
                    continue
                candidates.append((mt, d))
            except OSError:
                continue
    candidates.sort(key=lambda item: item[0], reverse=True)

    results: list[dict[str, Any]] = []
    for _, run_dir in candidates[:30]:
        if len(results) >= max_runs:
            break
        try:
            summary = json.loads((run_dir / "summary.json").read_text(encoding="utf-8"))
        except Exception:
            continue
        if summary.get("map_id") != map_id:
            continue

        batch_status = str(summary.get("status") or "")
        batch_low = batch_status.lower()
        is_batch_failure = any(
            k in batch_low
            for k in ("navigationerror", "error", "fail", "exception", "中断", "停止", "不起飞", "禁止自动重传", "未确认")
        )
        cur_route_obj = summary.get("current_route") if isinstance(summary.get("current_route"), dict) else {}
        cur_route_id = str(cur_route_obj.get("route_id") or "")
        route_source = summary.get("route_source") if isinstance(summary.get("route_source"), dict) else {}
        selected_routes = (
            (summary.get("task_config") or {}).get("selected_routes")
            or route_source.get("route_ids")
            or []
        )

        skipped_route_reason = None
        for row in summary.get("skipped_routes") or []:
            if isinstance(row, dict) and row.get("route_id") == route_id:
                skipped_route_reason = row.get("reason")
                break

        failed_route_status = None
        for row in summary.get("routes_failed") or []:
            if isinstance(row, dict) and row.get("route_id") == route_id:
                failed_route_status = row.get("status")
                break

        ap_dir = run_dir / "autopilot"
        matching_dirs: list[Path] = []
        if ap_dir.is_dir():
            matching_dirs = sorted(
                [p for p in ap_dir.iterdir() if p.is_dir() and p.name.startswith(f"route_{route_id}_")],
                key=lambda p: p.stat().st_mtime,
            )

        route_mentioned_in_failure = (
            is_batch_failure
            and (
                cur_route_id == route_id
                or route_id in batch_status
                or (not cur_route_id and route_id in selected_routes)
            )
        )
        if not matching_dirs and not skipped_route_reason and not failed_route_status and not route_mentioned_in_failure:
            continue

        attempts: list[dict[str, Any]] = []
        for rd in matching_dirs[-2:]:
            tp = rd / "trace.jsonl"
            if not tp.is_file():
                continue
            total_wps = 0
            passed_ids: list[str] = []
            stucks: list[dict[str, Any]] = []
            vertical_stucks: list[dict[str, Any]] = []
            skipped_wps: list[dict[str, Any]] = []
            envelope_events: list[dict[str, Any]] = []
            guard_negatives: list[dict[str, Any]] = []
            abnormal_anchors: list[dict[str, Any]] = []
            normal_anchors = 0
            t_first: float | None = None
            t_last: float | None = None

            try:
                for raw_line in tp.read_text(encoding="utf-8", errors="ignore").splitlines():
                    if not raw_line.strip():
                        continue
                    ev = json.loads(raw_line)
                    etype = ev.get("type")
                    if etype == "meta":
                        total_wps = len(ev.get("waypoints") or [])
                    elif etype == "tick":
                        t = ev.get("t")
                        if isinstance(t, (int, float)):
                            if t_first is None:
                                t_first = float(t)
                            t_last = float(t)
                    elif etype == "event":
                        at = ev.get("at")
                        if isinstance(at, (int, float)):
                            if t_first is None:
                                t_first = float(at)
                            t_last = float(at)
                        en = str(ev.get("event") or "")
                        en_low = en.lower()
                        reason = ev.get("reason")
                        if en == "waypoint_passed":
                            passed_ids.append(str(ev.get("point_id") or ""))
                        elif en == "bigmap_anchor":
                            rsn = str(reason or "")
                            if rsn in NORMAL_ANCHOR_REASONS:
                                normal_anchors += 1
                            else:
                                ax, ay = ev.get("x"), ev.get("y")
                                ag = None
                                if field is not None and isinstance(ax, (int, float)) and isinstance(ay, (int, float)):
                                    try:
                                        ag = round(float(ta.sample_elevation(field, ax, ay)), 1)
                                    except Exception:
                                        ag = None
                                abnormal_anchors.append({
                                    "reason": rsn,
                                    "x": round(float(ax), 1) if isinstance(ax, (int, float)) else None,
                                    "y": round(float(ay), 1) if isinstance(ay, (int, float)) else None,
                                    "ground_z": ag,
                                    "error_u": round(float(ev.get("error") or 0), 1),
                                })
                        elif en == "envelope_geometry" or (en == "interrupt" and reason == "envelope_geometry"):
                            if len(envelope_events) < 8:
                                envelope_events.append({"cursor": ev.get("cursor"), "reason": reason})
                        elif en == "waypoint_skipped":
                            item = {"cursor": ev.get("cursor"), "reason": reason}
                            if item not in skipped_wps and len(skipped_wps) < 10:
                                skipped_wps.append(item)
                        elif "vertical" in en_low and "stuck" in en_low:
                            if len(vertical_stucks) < 8:
                                vertical_stucks.append({"event": en, "cursor": ev.get("cursor"), "reason": reason})
                        elif "stuck" in en_low or reason == "stuck":
                            if len(stucks) < 8:
                                stucks.append({"event": en, "cursor": ev.get("cursor"), "reason": reason})
                        elif en == "released" and isinstance(reason, str) and "guard" in reason:
                            if len(guard_negatives) < 8:
                                guard_negatives.append({"cursor": ev.get("cursor"), "reason": reason})
            except Exception:
                continue

            passed_count = len(passed_ids) + (1 if total_wps > 0 and passed_ids else 0)
            dur = round((t_last - t_first), 1) if (t_first is not None and t_last is not None) else 0.0
            attempts.append({
                "attempt_dir": rd.name,
                "duration_s": dur,
                "passed_waypoints": passed_count,
                "total_waypoints": total_wps,
                "incomplete": total_wps > 0 and passed_count < total_wps,
                "stucks": stucks,
                "vertical_stucks": vertical_stucks,
                "skipped_waypoints": skipped_wps,
                "envelope_geometry_events": envelope_events,
                "guard_releases": guard_negatives,
                "normal_anchors": normal_anchors,
                "abnormal_anchors": abnormal_anchors[:8],
            })

        if attempts or skipped_route_reason or failed_route_status or route_mentioned_in_failure:
            raw_tp_ev = summary.get("tp_character_heading_evidence")
            tp_heading_evidence = None
            if isinstance(raw_tp_ev, dict) and (is_batch_failure or not attempts):
                tp_heading_evidence = {
                    k: raw_tp_ev.get(k)
                    for k in ("heading", "score", "direction_margin", "source", "reason", "method", "uncertainty_deg")
                    if k in raw_tp_ev
                }
            takeoff_attempt = None
            for ta_row in reversed(summary.get("takeoff_attempts") or []):
                if isinstance(ta_row, dict) and ta_row.get("route_id") == route_id:
                    takeoff_attempt = {
                        k: ta_row.get(k)
                        for k in ("before_airborne", "after_airborne", "input_skipped", "reason", "error")
                        if k in ta_row
                    }
                    break
            entry: dict[str, Any] = {
                "run_id": run_dir.name,
                "finished_at": _format_local_time(summary.get("finished_at")),
                "batch_status": batch_status,
                "stage": summary.get("stage"),
                "current_route_id": cur_route_id or None,
                "minimap_icon_mask": summary.get("minimap_icon_mask"),
                "skipped_route_reason": skipped_route_reason,
                "failed_route_status": failed_route_status,
                "pre_takeoff_failure": bool(not attempts and (is_batch_failure or skipped_route_reason or failed_route_status)),
                "attempts": attempts,
            }
            if tp_heading_evidence is not None:
                entry["tp_heading_evidence"] = tp_heading_evidence
            if takeoff_attempt is not None:
                entry["takeoff_attempt"] = takeoff_attempt
            res_pf = summary.get("resolution_preflight")
            if isinstance(res_pf, dict) and (not res_pf.get("ok") or is_batch_failure):
                entry["resolution_preflight"] = {
                    "actual": res_pf.get("actual"),
                    "ok": res_pf.get("ok"),
                }
            results.append(entry)

    return results


def diagnose_route(
    route: dict[str, Any],
    map_id: str,
    *,
    resource_root: Path,
    data_root: Path | None = None,
    server_validate_fn=None,
    include_logs: bool = True,
) -> dict[str, Any]:
    """执行确定性综合体检：线性斜坡 3D AGL + 边界余量 + Boss 距离 + 平滑几何审计 + 服务端校验 + 实飞日志摘要。"""
    from src.autopilot import terrain_altitude as ta
    from src.map.smooth_geometry_audit import audit_route_smooth_geometry
    from src.map.wasd_navigation import Point

    route_id = str(route.get("id") or route.get("route_id") or "")
    av = route.get("actions_version")
    wps = route.get("waypoints") or []

    field = _load_elevation(resource_root, map_id)
    map_asset = _load_map_asset(resource_root, map_id)
    ctrl = _build_boundary_controller(map_asset)
    bosses = (map_asset or {}).get("bosses") or []

    # 1. Smooth geometry audit
    raw_findings = audit_route_smooth_geometry(route) if wps else []
    audit_findings = [_finding_to_dict(f) for f in raw_findings]

    # 2. Server validation (optional)
    validation_issues: list[dict[str, Any]] = []
    valid = True
    if server_validate_fn is not None:
        try:
            vres = server_validate_fn(map_id, route)
            valid = bool(vres.get("valid", True))
            validation_issues = list(vres.get("issues") or [])
        except Exception as exc:
            valid = False
            validation_issues = [{"code": "validate_error", "message": str(exc)}]

    # 3. Ramp-aware 3D AGL + boundary clearance + Boss distance
    waypoint_rows: list[dict[str, Any]] = []
    alerts: list[dict[str, Any]] = []

    z: float | None = None
    if field is not None and wps:
        z = float(ta.sample_elevation(field, wps[0]["x"], wps[0]["y"])) + float(ta.TAKEOFF_BASE_AGL)

    min_cruise_agl: float | None = None
    max_cruise_agl: float | None = None
    min_boundary_clr: float | None = None

    for i, wp in enumerate(wps):
        wx, wy = float(wp["x"]), float(wp["y"])
        g = round(float(ta.sample_elevation(field, wx, wy)), 1) if field is not None else None
        arr_agl = round(z - g, 1) if (z is not None and g is not None) else None

        stop_dz = 0.0
        smooth_dz = 0.0
        smooth_s = 0.0
        action_summary = ""

        if av == 1:
            acts = wp.get("actions") or []
            parts = []
            for act in acts:
                kind = act.get("kind")
                if kind == "takeoff":
                    parts.append("takeoff")
                elif kind in ("ascend", "descend"):
                    sec = float(act.get("seconds") or 0.0)
                    signed = sec if kind == "ascend" else -sec
                    mode = str(act.get("mode") or "stop")
                    parts.append(f"{kind} {sec:g}s {mode}")
                    if mode == "stop":
                        stop_dz += float(ta.vertical_delta_m(signed, mode="stop"))
                    else:
                        smooth_dz += float(ta.vertical_delta_m(signed, mode="smooth"))
                        smooth_s += abs(sec)
                elif kind:
                    parts.append(str(kind))
            action_summary = ", ".join(parts) if parts else "-"
        else:
            sec = float(wp.get("altitude_seconds") or 0.0)
            mode = str(wp.get("altitude_mode") or "stop")
            if sec:
                action_summary = f"{sec:+g}s {mode}"
                if mode == "stop":
                    stop_dz += float(ta.vertical_delta_m(sec, mode="stop"))
                else:
                    smooth_dz += float(ta.vertical_delta_m(sec, mode="smooth"))
                    smooth_s += abs(sec)
            else:
                action_summary = "-"

        if z is not None:
            z += stop_dz
        dep_agl = round(z - g, 1) if (z is not None and g is not None) else None

        # Boundary & Boss checks at waypoint
        wp_inside = ctrl.inside(Point(wx, wy)) if ctrl is not None else True
        wp_clr = round(float(ctrl.clearance(Point(wx, wy))) / UNITS_PER_METER, 1) if ctrl is not None else None
        if wp_clr is not None:
            min_boundary_clr = wp_clr if min_boundary_clr is None else min(min_boundary_clr, wp_clr)

        nearest_boss = None
        for b in bosses:
            bd = math.hypot(wx - float(b["x"]), wy - float(b["y"])) / UNITS_PER_METER
            if nearest_boss is None or bd < nearest_boss["dist_m"]:
                nearest_boss = {"name": b.get("name", "boss"), "dist_m": round(bd, 1)}
        if nearest_boss and nearest_boss["dist_m"] < BOSS_CLEARANCE_MIN_M:
            alerts.append({
                "severity": "error",
                "code": "boss_too_close",
                "waypoint_index": i,
                "message": f"w{i:02d} 距离 Boss「{nearest_boss['name']}」仅 {nearest_boss['dist_m']}m（需 ≥{BOSS_CLEARANCE_MIN_M}m）",
            })

        if not wp_inside:
            alerts.append({
                "severity": "error",
                "code": "outside_boundary",
                "waypoint_index": i,
                "message": f"w{i:02d} ({wx:.1f}, {wy:.1f}) 位于地图安全边界外",
            })
        elif wp_clr is not None and wp_clr < MIN_SAFE_BOUNDARY_CLR_M:
            alerts.append({
                "severity": "warning",
                "code": "tight_boundary_wp",
                "waypoint_index": i,
                "message": f"w{i:02d} 距离地图边界仅 {wp_clr}m（建议 ≥{MIN_SAFE_BOUNDARY_CLR_M}m）",
            })

        # Leg checks (w[i] -> w[i+1])
        leg_m = 0.0
        leg_g_min = g
        leg_g_max = g
        leg_agl_min = dep_agl
        leg_agl_max = dep_agl
        leg_clr_min = wp_clr
        leg_safe = True
        leg_tight_pt = None

        if i + 1 < len(wps):
            nx, ny = float(wps[i + 1]["x"]), float(wps[i + 1]["y"])
            leg_m = round(math.hypot(nx - wx, ny - wy) / UNITS_PER_METER, 1)
            if ctrl is not None:
                leg_safe = bool(ctrl.safe_leg(Point(wx, wy), Point(nx, ny)))

            ramp_m = smooth_s * CRUISE_SPEED_MPS_APPROX
            for k in range(1, 51):
                frac = k / 50.0
                px = wx + (nx - wx) * frac
                py = wy + (ny - wy) * frac

                if field is not None and z is not None:
                    rf = min(1.0, (frac * leg_m) / ramp_m) if ramp_m > 0 else 1.0
                    zk = z + smooth_dz * rf
                    gx = float(ta.sample_elevation(field, px, py))
                    agl_k = zk - gx
                    leg_g_min = gx if leg_g_min is None else min(leg_g_min, gx)
                    leg_g_max = gx if leg_g_max is None else max(leg_g_max, gx)
                    leg_agl_min = agl_k if leg_agl_min is None else min(leg_agl_min, agl_k)
                    leg_agl_max = agl_k if leg_agl_max is None else max(leg_agl_max, agl_k)

                if ctrl is not None:
                    ck = float(ctrl.clearance(Point(px, py))) / UNITS_PER_METER
                    if leg_clr_min is None or ck < leg_clr_min:
                        leg_clr_min = ck
                        leg_tight_pt = [round(px, 1), round(py, 1)]

            if z is not None:
                z += smooth_dz

            if leg_agl_min is not None:
                leg_agl_min = round(leg_agl_min, 1)
                leg_agl_max = round(leg_agl_max, 1)
                # Exclude takeoff ramp itself (w00 start at 4m) when tracking cruise minimum
                if i > 0:
                    min_cruise_agl = leg_agl_min if min_cruise_agl is None else min(min_cruise_agl, leg_agl_min)
                    max_cruise_agl = leg_agl_max if max_cruise_agl is None else max(max_cruise_agl, leg_agl_max)
                    if leg_agl_min < 10.0:
                        alerts.append({
                            "severity": "error",
                            "code": "terrain_collision_risk",
                            "waypoint_index": i,
                            "message": f"w{i:02d}→w{i+1:02d} 最低离地仅 {leg_agl_min}m（最高地形 {leg_g_max:.1f}m），极易触地/撞山脊",
                        })
                    elif leg_agl_min < MIN_SAFE_AGL_M:
                        alerts.append({
                            "severity": "warning",
                            "code": "low_agl",
                            "waypoint_index": i,
                            "message": f"w{i:02d}→w{i+1:02d} 最低离地 {leg_agl_min}m（低于 {MIN_SAFE_AGL_M}m 安全线，树冠/坡顶易擦碰）",
                        })

            if not leg_safe:
                alerts.append({
                    "severity": "error",
                    "code": "unsafe_boundary_leg",
                    "waypoint_index": i,
                    "message": f"w{i:02d}→w{i+1:02d} 航段穿越地图边界线，将触发 envelope_geometry 跳过",
                })
            elif leg_clr_min is not None:
                leg_clr_min = round(leg_clr_min, 1)
                min_boundary_clr = leg_clr_min if min_boundary_clr is None else min(min_boundary_clr, leg_clr_min)
                if leg_clr_min < 8.0:
                    alerts.append({
                        "severity": "error",
                        "code": "envelope_geometry_risk",
                        "waypoint_index": i,
                        "message": f"w{i:02d}→w{i+1:02d} 在 {leg_tight_pt} 处距边界仅 {leg_clr_min}m，极易触发 envelope_geometry 连跳",
                    })
                elif leg_clr_min < MIN_SAFE_BOUNDARY_CLR_M:
                    alerts.append({
                        "severity": "warning",
                        "code": "tight_boundary_leg",
                        "waypoint_index": i,
                        "message": f"w{i:02d}→w{i+1:02d} 在 {leg_tight_pt} 处距边界 {leg_clr_min}m（建议 ≥{MIN_SAFE_BOUNDARY_CLR_M}m）",
                    })

        waypoint_rows.append({
            "index": i,
            "id": wp.get("id"),
            "x": round(wx, 1),
            "y": round(wy, 1),
            "ground_z": g,
            "leg_m": leg_m,
            "leg_g_max": round(leg_g_max, 1) if leg_g_max is not None else None,
            "arr_agl": arr_agl,
            "dep_agl": dep_agl,
            "leg_agl_min": leg_agl_min,
            "leg_agl_max": leg_agl_max,
            "leg_clr_min_m": leg_clr_min,
            "leg_tight_pt": leg_tight_pt,
            "must_reach": bool(wp.get("must_reach", False)),
            "action": action_summary,
        })

    for fd in audit_findings:
        alerts.append({
            "severity": "error" if fd.get("severity") == "error" else "warning",
            "code": str(fd.get("code") or "smooth_geometry"),
            "waypoint_index": fd.get("waypoint_index"),
            "message": f"w{int(fd.get('waypoint_index', 0)):02d} 平滑几何: {fd.get('recommendation') or fd.get('code')}",
        })

    for iss in validation_issues:
        alerts.append({
            "severity": "error",
            "code": str(iss.get("code") or "validation_error"),
            "waypoint_index": iss.get("waypoint_index"),
            "message": str(iss.get("message") or iss.get("code")),
        })

    recent_runs = (
        summarize_latest_route_runs(data_root, map_id, route_id, resource_root=resource_root)
        if (include_logs and data_root is not None and route_id)
        else []
    )

    err_count = sum(1 for a in alerts if a["severity"] == "error")
    warn_count = sum(1 for a in alerts if a["severity"] == "warning")
    health = "healthy" if (err_count == 0 and warn_count == 0) else ("error" if err_count > 0 else "warning")

    return {
        "map_id": map_id,
        "route_id": route_id,
        "route_name": route.get("name", ""),
        "format": "actions_v1" if av == 1 else "legacy",
        "actions_version": av,
        "waypoint_count": len(wps),
        "health": health,
        "summary": {
            "valid": valid,
            "error_count": err_count,
            "warning_count": warn_count,
            "audit_count": len(audit_findings),
            "min_cruise_agl_m": min_cruise_agl,
            "max_cruise_agl_m": max_cruise_agl,
            "min_boundary_clr_m": min_boundary_clr,
            "has_elevation": field is not None,
            "has_boundary": ctrl is not None,
        },
        "alerts": alerts,
        "audit_findings": audit_findings,
        "validation_issues": validation_issues,
        "waypoints": waypoint_rows,
        "recent_runs": recent_runs,
    }


def apply_patch_to_route_copy(
    route: dict[str, Any],
    patch: dict[str, Any],
    *,
    map_id: str,
    resource_root: Path,
    allow_xy_nudge: bool = True,
) -> tuple[dict[str, Any], list[dict[str, Any]], list[str]]:
    """把结构化航点补丁安全应用到路线副本，执行严格格式与物理护栏。

    Returns:
        ``(patched_route, diffs, guard_errors)``
    """
    patched = copy.deepcopy(route)
    av = patched.get("actions_version")
    wps = patched.get("waypoints") or []
    guard_errors: list[str] = []
    diffs: list[dict[str, Any]] = []

    edits = patch.get("waypoints")
    if not isinstance(edits, list) or not edits:
        return patched, diffs, ["补丁必须包含非空的 waypoints 列表"]

    map_asset = _load_map_asset(resource_root, map_id)
    bosses = (map_asset or {}).get("bosses") or []
    rid = str(patched.get("id") or "route")

    for edit in edits:
        if not isinstance(edit, dict) or not isinstance(edit.get("index"), int):
            guard_errors.append(f"无效航点补丁项：{edit!r}")
            continue
        idx = edit["index"]
        if idx < 0 or idx >= len(wps):
            guard_errors.append(f"航点索引越界：index={idx}（总计 {len(wps)} 个航点，禁止增删航点）")
            continue

        wp = wps[idx]
        orig_wp = (route.get("waypoints") or [])[idx]
        before: dict[str, Any] = {}
        after: dict[str, Any] = {}

        # 1. Optional XY nudge
        if "x" in edit or "y" in edit:
            if not allow_xy_nudge:
                guard_errors.append(f"w{idx:02d}: 当前配置禁止修改 XY 坐标")
            else:
                new_x = float(edit.get("x", wp["x"]))
                new_y = float(edit.get("y", wp["y"]))
                if not (math.isfinite(new_x) and math.isfinite(new_y)):
                    guard_errors.append(f"w{idx:02d}: 坐标必须为有限数值")
                else:
                    # 始终相对于原路线坐标测算偏移，防止同航点多次重复编辑绕过上限
                    shift_m = math.hypot(new_x - float(orig_wp["x"]), new_y - float(orig_wp["y"])) / UNITS_PER_METER
                    if shift_m > MAX_SINGLE_WP_XY_SHIFT_M:
                        guard_errors.append(
                            f"w{idx:02d}: 单点 XY 偏移 {shift_m:.1f}m 超过安全上限 {MAX_SINGLE_WP_XY_SHIFT_M}m"
                        )
                    else:
                        boss_hit = False
                        for b in bosses:
                            bd = math.hypot(new_x - float(b["x"]), new_y - float(b["y"])) / UNITS_PER_METER
                            if bd < BOSS_CLEARANCE_MIN_M:
                                guard_errors.append(
                                    f"w{idx:02d}: 新坐标距 Boss「{b.get('name')}」仅 {bd:.1f}m（需 ≥{BOSS_CLEARANCE_MIN_M}m）"
                                )
                                boss_hit = True
                                break
                        if not boss_hit:
                            before["xy"] = [round(float(wp["x"]), 1), round(float(wp["y"]), 1)]
                            wp["x"] = round(new_x, 1)
                            wp["y"] = round(new_y, 1)
                            after["xy"] = [wp["x"], wp["y"]]

        # 2. Format-strict altitude edits
        if av == 1:
            if "altitude_seconds" in edit or "altitude_mode" in edit:
                guard_errors.append(f"w{idx:02d}: 本路线为 actions_version=1 格式，禁止写入旧版 altitude_seconds/altitude_mode")
            if "actions" in edit:
                raw_acts = edit["actions"]
                if not isinstance(raw_acts, list):
                    guard_errors.append(f"w{idx:02d}: actions 必须是数组")
                else:
                    norm_acts: list[dict[str, Any]] = []
                    for a_i, act in enumerate(raw_acts):
                        if not isinstance(act, dict):
                            guard_errors.append(f"w{idx:02d}: 无效动作项 {act!r}")
                            continue
                        kind = str(act.get("kind") or "")
                        if kind == "takeoff":
                            norm_acts.append({"id": act.get("id") or f"{rid}-w{idx}-a{a_i}-takeoff", "kind": "takeoff"})
                        elif kind in ("ascend", "descend"):
                            sec = round(float(act.get("seconds") or 0.0), 2)
                            mode = str(act.get("mode") or "stop")
                            if sec <= 0 or sec > 30:
                                guard_errors.append(f"w{idx:02d}: {kind} 秒数 {sec} 超出合理范围 (0, 30]")
                                continue
                            if mode not in ("stop", "smooth"):
                                guard_errors.append(f"w{idx:02d}: 模式须为 stop 或 smooth，收到 {mode!r}")
                                continue
                            norm_acts.append({
                                "id": act.get("id") or f"{rid}-w{idx}-a{a_i}-{kind}",
                                "kind": kind,
                                "seconds": sec,
                                "mode": mode,
                            })
                        elif kind == "land":
                            norm_acts.append({"id": act.get("id") or f"{rid}-w{idx}-a{a_i}-land", "kind": "land"})
                        else:
                            guard_errors.append(f"w{idx:02d}: 不支持的动作类型 {kind!r}")
                    if idx == 0 and not any(a.get("kind") == "takeoff" for a in norm_acts):
                        # Protect w0 takeoff automatically if original had takeoff
                        if any(a.get("kind") == "takeoff" for a in (wp.get("actions") or [])):
                            norm_acts.insert(0, {"id": f"{rid}-w0-a0-takeoff", "kind": "takeoff"})
                    before["actions"] = copy.deepcopy(wp.get("actions") or [])
                    wp["actions"] = norm_acts
                    after["actions"] = copy.deepcopy(norm_acts)
        else:
            if "actions" in edit:
                guard_errors.append(f"w{idx:02d}: 本路线为 legacy 格式，禁止写入 actions 数组")
            if "altitude_seconds" in edit or "altitude_mode" in edit:
                before["altitude_seconds"] = wp.get("altitude_seconds", 0.0)
                before["altitude_mode"] = wp.get("altitude_mode")
                sec = round(float(edit.get("altitude_seconds", wp.get("altitude_seconds") or 0.0)), 2)
                if abs(sec) > 30:
                    guard_errors.append(f"w{idx:02d}: altitude_seconds={sec} 超出合理范围 [-30, 30]")
                else:
                    wp["altitude_seconds"] = sec
                    if sec == 0.0:
                        wp.pop("altitude_mode", None)
                    else:
                        mode = edit.get("altitude_mode", wp.get("altitude_mode") or "stop")
                        if mode not in ("stop", "smooth"):
                            guard_errors.append(f"w{idx:02d}: altitude_mode 须为 stop 或 smooth，收到 {mode!r}")
                        else:
                            wp["altitude_mode"] = mode
                    after["altitude_seconds"] = wp.get("altitude_seconds")
                    after["altitude_mode"] = wp.get("altitude_mode")

        if before or after:
            diffs.append({"index": idx, "id": wp.get("id"), "before": before, "after": after})

    return patched, diffs, guard_errors


def _backup_dir(data_root: Path, map_id: str, route_id: str) -> Path:
    import hashlib
    safe_map = "".join(c for c in map_id if c.isalnum() or c in ("_", "-")) or "unknown"
    safe_rid = "".join(c for c in route_id if c.isalnum() or c in ("_", "-")) or "route"
    # 附带短哈希防止清洗字符后不同 route_id 碰撞到同一目录
    h = hashlib.sha256(f"{map_id}:{route_id}".encode("utf-8")).hexdigest()[:6]
    return data_root / "special_kibo_outputs" / "ai_route_backups" / safe_map / f"{safe_rid}_{h}"


def backup_route(data_root: Path, map_id: str, route: dict[str, Any], *, note: str = "") -> dict[str, Any]:
    """写入带时间戳与随机后缀的单条路线快照，用于一键回滚。"""
    from uuid import uuid4
    rid = str(route.get("id") or route.get("route_id") or "")
    safe_rid = "".join(c for c in rid if c.isalnum() or c in ("_", "-")) or "route"
    bdir = _backup_dir(data_root, map_id, rid)
    bdir.mkdir(parents=True, exist_ok=True)
    ts = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ")
    backup_id = f"{ts}_{uuid4().hex[:6]}_{safe_rid[:32]}"
    target = (bdir / f"{backup_id}.json").resolve()
    if bdir.resolve() not in target.parents:
        raise ValueError("非法备份目标路径")
    payload = {
        "backup_id": backup_id,
        "created_at": datetime.now(timezone.utc).isoformat(),
        "map_id": map_id,
        "route_id": rid,
        "note": note,
        "route": copy.deepcopy(route),
    }
    target.write_text(json.dumps(payload, ensure_ascii=False, indent=2), encoding="utf-8")
    return {
        "backup_id": backup_id,
        "created_at": payload["created_at"],
        "note": note,
        "path": str(target),
    }


def list_route_backups(data_root: Path, map_id: str, route_id: str, limit: int = 12) -> list[dict[str, Any]]:
    bdir = _backup_dir(data_root, map_id, route_id)
    if not bdir.is_dir():
        return []
    files = sorted(bdir.glob("*.json"), key=lambda p: p.stat().st_mtime, reverse=True)
    items: list[dict[str, Any]] = []
    for fp in files[:limit]:
        try:
            data = json.loads(fp.read_text(encoding="utf-8"))
            items.append({
                "backup_id": data.get("backup_id") or fp.stem,
                "created_at": data.get("created_at"),
                "note": data.get("note", ""),
            })
        except Exception:
            continue
    return items


def load_route_backup(data_root: Path, map_id: str, route_id: str, backup_id: str) -> dict[str, Any]:
    bdir = _backup_dir(data_root, map_id, route_id)
    clean_id = Path(backup_id).name
    if clean_id != backup_id and f"{backup_id}.json" != clean_id:
        raise ValueError(f"非法备份编号：{backup_id}")
    if not clean_id.endswith(".json"):
        clean_id += ".json"
    raw_fp = bdir / clean_id
    if raw_fp.is_symlink():
        raise ValueError("拒绝读取符号链接备份文件")
    fp = raw_fp.resolve()
    if bdir.resolve() not in fp.parents or not fp.is_file():
        raise FileNotFoundError(f"找不到备份：{backup_id}")
    data = json.loads(fp.read_text(encoding="utf-8"))
    if data.get("map_id") != map_id or data.get("route_id") != route_id:
        raise ValueError("备份元数据与目标地图/路线不匹配，拒绝恢复")
    route = data.get("route")
    if not isinstance(route, dict):
        raise ValueError("备份文件格式无效")
    return route
