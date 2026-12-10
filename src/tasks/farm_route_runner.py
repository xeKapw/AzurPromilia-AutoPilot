"""刷怪 / 刷闪线路独立执行引擎 v2（多据点电子围栏 + 配队打轴 + 角色技能 CD + 遇闪分级响应）。

核心能力：
1. 逐航点多电子围栏：支持在单条线路上串接多个刷怪/刷闪据点（每个据点独立围栏半径、驻留时长、无怪提前离开），
   未设围栏的航点自动作为赶路途经点；若未单独设点则兼容整线单围栏/多点闭环模式。
2. 真正配队打轴：支持 1/2/3 切人 + Q/E/R/普攻/Shift/F拾取/停顿(0.5s/1s) 任意编排，支持按角色配置 Q/E/R 冷却秒数
   （未填 CD 直接滚键盘，填了 CD 在冷却期间自动跳过或补普攻）。
3. 两种用途与两种线路循环：
   - shiny（刷闪）：双源监控（小地图 CNN v6 + 近距 3D 浮标 CNN/模板），确认命中立刻停手升空响铃停机。
   - farm（纯刷怪）：持续按轴清怪循环。
   - loop_mode='once'：跑完本线所有据点后干净交棒给巡航队列中的下一条线路（配合 10 分钟刷新冷却跨 TP 循环）。
"""
from __future__ import annotations

import json
import math
import time
from typing import Any

import cv2
import numpy as np


_VALID_ROTATION_TOKENS = frozenset(("lmb", "lmb_hold", "q", "e", "r", "shift", "f", "1", "2", "3", "wait05", "wait1"))


def _dispatch_lmb_hold(task, hold_s: float = 0.65, *, screen_guard=None) -> bool:
    """重击：长按鼠标左键（默认 0.65s）。"""
    if callable(screen_guard) and screen_guard() is False:
        return False
    try:
        import ctypes
        u32 = ctypes.windll.user32
        u32.mouse_event(0x0002, 0, 0, 0, 0)  # MOUSEEVENTF_LEFTDOWN
        time.sleep(max(0.25, min(2.0, float(hold_s))))
        return True
    except Exception:
        return False
    finally:
        try:
            import ctypes
            ctypes.windll.user32.mouse_event(0x0004, 0, 0, 0, 0)  # MOUSEEVENTF_LEFTUP
        except Exception:
            pass


def _play_shiny_chime(task) -> None:
    """严格遵循设置里的特殊奇波提示音开关：未开启则完全静音，开启时复用同一套提示音。"""
    try:
        from skibo.desktop import resource_root
        from skibo.special_kibo_alarm import SpecialKiboAlarm
        alarm = SpecialKiboAlarm(task.storage_root, resource_root(), readonly=True)
        try:
            state = alarm.read()
            if not state.get("enabled"):
                return
            alarm.test_play()
        finally:
            alarm.close()
    except Exception:
        return


class _FarmPlanFLocalizer:
    """刷怪/刷闪高精度混合定位器：
    主层采用巡航同款「方案 F」（FFT 相位相关 + 3 次 Huber 高斯-牛顿亚像素精修至 ~0.05–0.10m，
    内置 SIFT 二级兜底 + 方案 E 多通道掩膜 FFT/CIELAB 三级兜底）；
    当偶发极端遮挡/模糊时无缝降级到陆行双层（Scharr 梯度 + 灰度亚像素 + 航位推算）防断帧。
    """

    def __init__(self, ground_loc, phase_f_loc, *, units_per_meter: float = 3.2768):
        self.ground = ground_loc
        self.phase_f = phase_f_loc
        self.units = max(0.5, float(units_per_meter or 3.2768))
        self._last_t = 0.0
        self._miss_streak = 0
        self._last_wide_t = 0.0
        self.last_backend = "phase_f"

    def locate(self, frame, captured_at: float, *, prior=None, force_sift: bool = False,
               moving: bool = False, heading_hint: float | None = None):
        dt = max(0.05, captured_at - self._last_t) if self._last_t > 0.0 else 0.5
        need_wide = bool(force_sift or self._miss_streak >= 3)
        if self.phase_f is not None:
            try:
                self.phase_f.set_motion_hint(heading_deg=heading_hint)
                sr = 360.0 if need_wide else 150.0
                fix_f = self.phase_f.locate(frame, captured_at, prior=prior, search_radius=sr)
                # TP 落点若偏离 Boss 图标超过搜索半径，或连续失锁时，放宽至全图 SIFT 兜底（限频每 2.0s 一次）
                if not getattr(fix_f, "accepted", False) and need_wide and (captured_at - self._last_wide_t) >= 2.0:
                    self._last_wide_t = captured_at
                    fix_f = self.phase_f.locate(frame, captured_at, prior=None, search_radius=None)
                if getattr(fix_f, "accepted", False) and fix_f.position is not None:
                    px, py = float(fix_f.position[0]), float(fix_f.position[1])
                    jump_ok = True
                    if (not need_wide) and prior is not None:
                        max_jump = max(45.0 * self.units, dt * 32.0 * self.units)
                        if math.hypot(px - float(prior[0]), py - float(prior[1])) > max_jump:
                            jump_ok = False
                    if jump_ok:
                        self._last_t = captured_at
                        self._miss_streak = 0
                        self.last_backend = str(getattr(fix_f, "reason", "") or "phase_f")
                        # 同步高精度结果到陆行快层，保证降级兜底时零跳变
                        if self.ground is not None:
                            try:
                                self.ground._last_pos = (px, py)
                                self.ground._last_t = captured_at
                                self.ground._blind_since = None
                            except Exception:
                                pass
                        return fix_f
            except Exception:
                pass
        if self.ground is not None:
            fix_g = self.ground.locate(
                frame,
                captured_at,
                prior=None if (need_wide and self._miss_streak >= 4) else prior,
                force_sift=need_wide,
                moving=moving,
                heading_hint=heading_hint,
            )
            if getattr(fix_g, "accepted", False) and fix_g.position is not None:
                self._last_t = captured_at
                self._miss_streak = 0
                self.last_backend = str(getattr(fix_g, "backend", "") or "ground_fb")
                return fix_g
        self._miss_streak += 1
        return None


def _build_localizer_for_farm(task, route_id: str, map_id: str):
    """构建刷怪/刷闪高精度定位器：方案 F（相位相关+高斯牛顿+SIFT+方案E）+ 陆行双层快层协同。"""
    try:
        from pathlib import Path
        from src.autopilot.experimental_localizers import PhaseCorrelateLocalizer
        from src.autopilot.ground_localizer import GroundHybridLocalizer

        units = float(getattr(task, "_patrol_units", 3.2768))
        reg = getattr(task, "_registry", None)
        world = None
        if reg is not None:
            world = reg.get(task.config.get("地图"))
            if world is None and map_id:
                world = reg.get(map_id)
        if world is None:
            return None
        asset_dir = Path(task.storage_root) / "assets" / "map"
        if not asset_dir.is_dir():
            asset_dir = Path(getattr(task, "data_root", task.storage_root)) / "assets" / "map"
        # 关闭 icon_mask_enabled：Boss 传送点附近大图标 + 亮地形易触发 query_mask_too_small 导致全帧失锁
        ground_loc = GroundHybridLocalizer.from_world(
            world,
            units_per_meter=units,
            asset_dir=asset_dir if asset_dir.is_dir() else None,
            icon_mask_enabled=False,
        )
        phase_f_loc = None
        try:
            phase_f_loc = PhaseCorrelateLocalizer(ground_loc.corridor, icon_mask_enabled=False)
        except Exception:
            phase_f_loc = None
        return _FarmPlanFLocalizer(ground_loc, phase_f_loc, units_per_meter=units)
    except Exception as exc:
        try:
            task.log_info(f"【刷怪定位器初始化异常】{type(exc).__name__}: {exc}")
        except Exception:
            pass
        return None


def _build_shiny_detector(task):
    """加载最新特殊奇波 4 类 CNN 检测器。"""
    try:
        from pathlib import Path
        from src.perception.icon_cnn4 import IconCnn4Classifier
        from src.perception.special_icon_cnn import SpecialIconCnnDetector

        npz = Path(__file__).resolve().parents[2] / "assets" / "map" / "special_kibo_cnn.npz"
        if not npz.is_file():
            return None
        return SpecialIconCnnDetector(IconCnn4Classifier.load(str(npz)))
    except Exception:
        return None


def _probe_shiny(frame, cnn_det, *, close_buoy_enabled: bool = True) -> tuple[str | None, str]:
    """双源刷闪检测：小地图 CNN + 近距离无距离字 3D 特殊奇波浮标（含 3D 浮标 CNN 互斥与识别框叠加）。"""
    if frame is None or getattr(frame, "ndim", 0) != 3:
        return None, ""
    ov = None
    ov_on = False
    try:
        from src.perception.debug_overlay import COLOR_RED, COLOR_YELLOW, OverlayBox, get_debug_overlay
        ov = get_debug_overlay()
        ov_on = ov.is_enabled()
    except Exception:
        ov = None
        ov_on = False
    res_lvl: str | None = None
    res_detail = ""
    mm_boxes = []
    if cnn_det is not None:
        try:
            found = cnn_det.detect(frame, world_visible=True)
            if found:
                top_conf = max(float(getattr(o, "confidence", 0.0)) for o in found)
                if ov_on:
                    for o in found:
                        cx, cy = float(getattr(o, "minimap_xy", (0, 0))[0]), float(getattr(o, "minimap_xy", (0, 0))[1])
                        if cx > 0 and cy > 0:
                            mm_boxes.append(OverlayBox(cx - 14.0, cy - 14.0, 28.0, 28.0, f"特殊奇波 {float(getattr(o, 'confidence', 0.0)):.2f}", COLOR_RED))
                res_lvl, res_detail = "confirmed", f"小地图 CNN 命中特殊奇波（置信度 {top_conf:.2f}）"
            else:
                diag = getattr(cnn_det, "last_diagnostics", None) or {}
                susp = diag.get("suspected_specials") or []
                if susp:
                    if ov_on:
                        for s in susp:
                            xy = s.get("minimap_xy") if isinstance(s, dict) else getattr(s, "minimap_xy", None)
                            if xy and xy[0] > 0 and xy[1] > 0:
                                mm_boxes.append(OverlayBox(float(xy[0]) - 14.0, float(xy[1]) - 14.0, 28.0, 28.0, "疑似特殊奇波", COLOR_YELLOW))
                    res_lvl, res_detail = "suspected", f"小地图 CNN 疑似特殊奇波（候选 {len(susp)} 处）"
        except Exception:
            pass
    if ov_on and ov is not None:
        try:
            ov.update_layer("farm_minimap", mm_boxes)
        except Exception:
            pass
    if res_lvl is not None:
        return res_lvl, res_detail
    buoy_boxes = []
    if close_buoy_enabled:
        try:
            from src.image.minimap_special_icon import detect_world_marker, world_buoy_matches_kind
            hits = detect_world_marker(frame, world_visible=True)
            for hit in hits:
                center = hit[0]
                score = float(hit[1]) if len(hit) > 1 else 0.0
                if not world_buoy_matches_kind(frame, center, "special"):
                    continue
                if ov_on and score >= 0.70:
                    cx, cy = float(center[0]), float(center[1])
                    buoy_boxes.append(OverlayBox(cx - 24.0, cy - 24.0, 48.0, 48.0, f"3D特殊浮标 {score:.2f}", COLOR_RED if score >= 0.78 else COLOR_YELLOW))
                if score >= 0.78 and res_lvl != "confirmed":
                    res_lvl, res_detail = "confirmed", f"近距 3D 特殊奇波浮标高分命中（score={score:.2f}）"
                elif score >= 0.70 and res_lvl is None:
                    res_lvl, res_detail = "suspected", f"近距 3D 特殊奇波浮标疑似命中（score={score:.2f}）"
        except Exception:
            pass
    if ov_on and ov is not None:
        try:
            ov.update_layer("world_buoy", buoy_boxes)
        except Exception:
            pass
    return res_lvl, res_detail


def _ensure_dismounted(task, flight, frame) -> None:
    """持续下坐骑保护：若检测到处于飞行状态（右侧 Space/Ctrl 出现），自动补按召唤/下坐骑键。"""
    try:
        from src.image.flight_pixel_detector import detect_flight_pixels
        if frame is not None and detect_flight_pixels(frame).status == "airborne":
            flight.release_all()
            dismount_k = str(getattr(flight, "dismount_key", "") or "t")
            flight.hold(dismount_k, 0.06)
            time.sleep(0.35)
    except Exception:
        pass


def _accept_arrow_heading(
    raw_hdg: float,
    prev_hdg: float,
    *,
    has_history: bool,
    pending_hdg: float | None,
    in_turn_window: bool = False,
    jump_thresh_deg: float = 55.0,
) -> tuple[bool, float, float | None]:
    """小地图箭头单帧跳变过滤：
    非大转向期间若单帧角度相对上一可信朝向突变超过 jump_thresh_deg，先暂存为待复核角并保留旧朝向；
    仅当下一帧连续落在待复核角 30° 内才采纳，否则直接丢弃该单帧误读（正常行进 0 延迟）。
    """
    ang = float(raw_hdg) % 360.0
    if (not has_history) or in_turn_window:
        return True, ang, None
    jump = abs(((ang - float(prev_hdg) + 180.0) % 360.0) - 180.0)
    if jump <= jump_thresh_deg:
        return True, ang, None
    if pending_hdg is not None:
        confirm_diff = abs(((ang - float(pending_hdg) + 180.0) % 360.0) - 180.0)
        if confirm_diff <= 30.0:
            return True, ang, None
    return False, float(prev_hdg), ang


def _turn_toward_bearing(
    task,
    cur_heading_deg: float,
    target_deg: float,
    *,
    px_per_deg: float = 15.0,
    deadband_deg: float = 8.0,
) -> float:
    """按世界方位角（东=0°, 北=90°, 逆时针为正）转向目标：复用共享 200px 线性区转向计算。"""
    from src.autopilot.shared_steering import compute_linear_turn_dx
    dx, new_hdg = compute_linear_turn_dx(cur_heading_deg, target_deg, px_per_deg, deadband_deg=deadband_deg)
    if dx != 0 and hasattr(task, "active_and_send_mouse_delta"):
        task.active_and_send_mouse_delta(dx, 0, activate=False, steps=1, delay=0.0)
        return new_hdg
    return cur_heading_deg


def _dispatch_mmb(task, *, screen_guard=None) -> bool:
    """将光标落入游戏窗口中心后发送原生鼠标中键点击，触发游戏自带自动索敌（米字星锁定）。"""
    if callable(screen_guard) and screen_guard() is False:
        return False
    try:
        import ctypes
        import win32gui
        u32 = ctypes.windll.user32
        get_hwnd = getattr(task, "get_game_hwnd", None)
        hwnd = get_hwnd() if callable(get_hwnd) else getattr(getattr(task, "hwnd", None), "hwnd", None)
        if hwnd:
            rect = win32gui.GetClientRect(int(hwnd))
            cx, cy = (rect[2] - rect[0]) // 2, (rect[3] - rect[1]) // 2
            sx, sy = win32gui.ClientToScreen(int(hwnd), (cx, cy))
            u32.SetCursorPos(int(sx), int(sy))
        u32.mouse_event(0x0020, 0, 0, 0, 0)  # MOUSEEVENTF_MIDDLEDOWN
        time.sleep(0.05)
        u32.mouse_event(0x0040, 0, 0, 0, 0)  # MOUSEEVENTF_MIDDLEUP
        return True
    except Exception:
        return False


def _filter_farm_hp_bars(hp_bars, lock_stars):
    """刷闪/刷怪血条过滤：
    1. 未检测到米字星锁定时，低于 10% 血量的血条判定为环境误识别（非怪），直接剔除，防止打空气；
    2. 存在米字星锁定时，优先匹配位于米字星上方（血条在上、米字星在下）的血条并按水平对齐排序。
    """
    if not hp_bars:
        return []
    if not lock_stars:
        return [b for b in hp_bars if float(getattr(b, "hp_ratio", 0.0)) >= 0.10]
    star = lock_stars[0]
    above = [b for b in hp_bars if float(b.cy) <= float(star.cy) + 12.0]
    if above:
        above.sort(key=lambda b: (abs(float(b.cy) - float(star.cx)), -int(b.total_width)))
        return above
    return [b for b in hp_bars if float(getattr(b, "hp_ratio", 0.0)) >= 0.10]


def _detect_combat_target(frame, *, target_name: str = "", ocr=None) -> dict[str, Any] | None:
    """基于「鼠标中键锁定米字星 + 进战红血条 + 高精奇波环」的零 OCR 索敌（已剔除高误检的敌对红名检测）。"""
    if frame is None or getattr(frame, "ndim", 0) != 3:
        return None
    from src.perception.combat_target import (
        detect_enemy_hp_bars,
        detect_kibo_nameplates,
        detect_lockon_star,
        read_nameplate_species_ocr,
    )

    fw = float(frame.shape[1])
    lock_stars = detect_lockon_star(frame)
    hp_bars = _filter_farm_hp_bars(detect_enemy_hp_bars(frame), lock_stars)
    plates = detect_kibo_nameplates(frame)
    try:
        from src.perception.debug_overlay import COLOR_CYAN, COLOR_RED, COLOR_YELLOW, OverlayBox, get_debug_overlay
        ov = get_debug_overlay()
        if ov.is_enabled():
            cboxes = []
            for s in lock_stars[:2]:
                bx, by, bw, bh = s.bbox
                cboxes.append(OverlayBox(float(bx), float(by), float(bw), float(bh), "锁定米字星", COLOR_YELLOW))
            for b in hp_bars[:6]:
                bx, by, bw, bh = b.bbox
                cboxes.append(OverlayBox(float(bx), float(by), float(max(16, bw)), float(max(8, bh)), f"血条 {int(round(float(b.hp_ratio) * 100))}% · {int(b.total_width)}px", COLOR_RED))
            for p in plates[:6]:
                bx, by, bw, bh = p.bbox
                cboxes.append(OverlayBox(float(bx), float(by), float(bw), float(bh), f"奇波环 {p.score:.2f}", COLOR_CYAN))
            ov.update_layer("farm_combat", cboxes)
    except Exception:
        pass
    hp_w = int(hp_bars[0].total_width) if hp_bars else 0
    # 游戏中同时只能锁定一个目标：若检测到 >=2 个“锁定米字星”，其中必有残血红点/战斗受击光斑，直接判为已进战开打（不再切人引怪）
    # 仅在真正见到红血条时才算进战并有血条宽度；禁止多星框伪造 hp_total_width=100 跳过 2 号位远程拉怪
    if lock_stars:
        star = lock_stars[0]
        return {
            "found": True,
            "locked": True,
            "in_combat": bool(hp_bars),
            "hp_total_width": hp_w if hp_bars else 0,
            "source": "lockon",
            "bbox": star.bbox,
            "offset_x_px": float(star.cx) - fw * 0.5,
            "ring_diameter_px": 48.0,
        }
    if hp_bars:
        bar = hp_bars[0]
        return {
            "found": True,
            "locked": False,
            "in_combat": True,
            "hp_total_width": hp_w,
            "source": "hp",
            "bbox": bar.bbox,
            "offset_x_px": float(bar.cx) - fw * 0.5,
            "ring_diameter_px": 48.0,
        }
    # 奇波环仅作视觉辅助定位与调试叠加框展示；未锁中米字星且未出红血条时一律不动手、不硬走过去
    return None


def _is_valid_rotation_token(tok: str) -> bool:
    if tok in _VALID_ROTATION_TOKENS:
        return True
    if tok.startswith("wait:"):
        try:
            v = float(tok[5:])
            return math.isfinite(v) and 0.05 <= v <= 10.0
        except ValueError:
            return False
    return False


def _normalize_rotation(raw_actions) -> list[str]:
    if not isinstance(raw_actions, (list, tuple)):
        return ["e", "r", "lmb", "lmb", "lmb"]
    out = [str(t).strip().lower() for t in raw_actions[:48] if _is_valid_rotation_token(str(t).strip().lower())]
    return out or ["e", "r", "lmb", "lmb", "lmb"]


def _build_station_plan(planned, route_entries: list[dict[str, Any]], fp: dict[str, Any]) -> list[dict[str, Any]]:
    """构造逐航点执行序列：支持任意数量独立电子围栏据点 + 纯途经点，并向后兼容 v1 单围栏/闭环。"""
    wps = list(getattr(planned, "waypoints", ()) or ())
    default_r = float(fp.get("fence_radius_m", 25.0))
    stations: list[dict[str, Any]] = []
    has_explicit_zone = False
    for idx, entry in enumerate(route_entries):
        if idx == 0 and len(route_entries) >= 2:
            continue  # wp0 为 TP 锚点
        wp_obj = wps[idx] if idx < len(wps) else None
        r_m = float(getattr(wp_obj, "farm_fence_radius_m", 0.0) or entry.get("farm_fence_radius_m", 0.0) or 0.0)
        stay_s = float(getattr(wp_obj, "farm_seconds", 0.0) or entry.get("farm_seconds", 0.0) or 0.0)
        idle_s = float(getattr(wp_obj, "farm_idle_leave_s", 0.0) or entry.get("farm_idle_leave_s", 0.0) or 0.0)
        is_zone = r_m > 0.0 or stay_s > 0.0
        if is_zone:
            has_explicit_zone = True
        stations.append({
            "idx": idx,
            "x": float(entry["x"]),
            "y": float(entry["y"]),
            "name": str(getattr(wp_obj, "name", "") or entry.get("name", "") or f"点{idx + 1}"),
            "is_zone": is_zone,
            "radius_m": r_m if r_m > 0 else default_r,
            "stay_s": stay_s if stay_s > 0 else 45.0,
            "idle_leave_s": idle_s if idle_s > 0 else 8.0,
        })
    if not stations and route_entries:
        e0 = route_entries[0]
        stations.append({
            "idx": 0, "x": float(e0["x"]), "y": float(e0["y"]), "name": "起点据点",
            "is_zone": True, "radius_m": default_r, "stay_s": 60.0, "idle_leave_s": 0.0,
        })
        return stations
    if not has_explicit_zone:
        # 兼容 v1：未给单个航点设围栏时，整条线按 roam_shape 执行
        if str(fp.get("roam_shape", "zone")).lower() == "zone":
            stations[0]["is_zone"] = True
            stations[0]["radius_m"] = default_r
            stations[0]["stay_s"] = 60.0
            stations[0]["idle_leave_s"] = 0.0
            return [stations[0]]
        for st in stations:
            st["is_zone"] = True
            st["radius_m"] = min(18.0, default_r)
            st["stay_s"] = 20.0
            st["idle_leave_s"] = 5.0
    return stations


def run_farm_route(task, planned, route_entries: list[dict[str, Any]], report: dict[str, Any]) -> dict[str, Any]:
    """执行刷怪 / 刷闪线路（TP 已由上层完成，进入本函数时位于起点附近）。"""
    from src.image.arrow_heading import heading_from_arrow_sprite
    from src.perception.combat_target import ComboHitTracker
    from src.tasks.combat_farm import _dispatch_lmb
    from src.perception.combat_target import RedRingDodgeTracker
    combo_tracker = ComboHitTracker(hold_seconds=1.8)
    red_dodge_tracker = RedRingDodgeTracker()

    fp = dict(getattr(planned, "farm_profile", None) or {})
    purpose = str(fp.get("purpose", "shiny")).lower()
    loop_mode = str(fp.get("loop_mode", "infinite")).lower()
    loop_value = max(1, int(fp.get("loop_value", 10)))
    actions = _normalize_rotation(fp.get("actions"))
    target_name = str(fp.get("target_name", "") or "").strip()
    refresh_interval_s = float(fp.get("refresh_interval_s", 15.0))
    refresh_keys = list(fp.get("refresh_keys") or ["1", "2", "3"])
    suspected_action = str(fp.get("suspected_action", "pause")).lower()
    auto_ult_switch = bool(fp.get("auto_ult_switch", False))
    low_hp_switch = bool(fp.get("low_hp_switch", False))
    auto_f_break = bool(fp.get("auto_f_break", True))
    raw_rpc = str(fp.get("ranged_pull_char", 0) or "0").strip()
    ranged_pull_char = raw_rpc if raw_rpc in ("1", "2", "3") else ""
    raw_rpnc = str(fp.get("ranged_pull_next_char", 0) or "0").strip()
    ranged_pull_next_char = raw_rpnc if raw_rpnc in ("1", "2", "3") else ""
    raw_sm_cc = str(fp.get("smart_mash_combo_char", 0) or "0").strip()
    smart_mash_combo_char = raw_sm_cc if raw_sm_cc in ("1", "2", "3") else ""
    raw_sm_combo = fp.get("smart_mash_combo")
    smart_mash_combo: list[str] = []
    if isinstance(raw_sm_combo, list):
        for t in raw_sm_combo:
            st_c = str(t).strip().lower()
            if st_c in ("lmb", "lmb_hold", "wait05", "wait1") or (st_c.startswith("wait:") and _is_valid_rotation_token(st_c)):
                smart_mash_combo.append(st_c)
            if len(smart_mash_combo) >= 24:
                break
    smart_mash_r_after_s = max(0.0, min(10.0, float(fp.get("smart_mash_r_after_s", 4.5) if fp.get("smart_mash_r_after_s") is not None else 4.5)))
    smart_mash_e_after_s = max(0.0, min(10.0, float(fp.get("smart_mash_e_after_s", 2.5) if fp.get("smart_mash_e_after_s") is not None else 2.5)))
    smart_mash_combo_idx = 0
    smart_mash_combo_unlock_at = 0.0
    last_er_key = ""
    skill_ready_since: dict[tuple[str, str], float] = {}
    smart_mash = bool(fp.get("smart_mash", False))
    raw_sm_chars = fp.get("smart_mash_chars")
    smart_mash_chars = [str(c) for c in raw_sm_chars if str(c) in ("1", "2", "3")] if isinstance(raw_sm_chars, list) else ["1", "2", "3"]
    if not smart_mash_chars:
        smart_mash_chars = ["1"]
    smart_mash_main_char = str(fp.get("smart_mash_main_char", 1) or "1")
    if smart_mash_main_char not in ("1", "2", "3"):
        smart_mash_main_char = "1"
    smart_mash_main_s = max(2.0, float(fp.get("smart_mash_main_s", 24.0) or 24.0))
    smart_mash_sub_s = max(1.0, float(fp.get("smart_mash_sub_s", 6.0) or 6.0))
    step_gap_s = max(0.04, min(1.0, float(fp.get("step_interval_ms", 140) or 140) / 1000.0))
    lmb_hold_s = max(0.15, min(3.0, float(fp.get("lmb_hold_s", 0.65) or 0.65)))
    smart_char_entered_at = time.perf_counter()
    smart_char_idx = 0
    last_f_break_at = 0.0
    skill_cooldowns: dict[str, dict[str, float]] = fp.get("skill_cooldowns") or {}
    last_auto_ult_at: dict[int, float] = {}
    rotation_name = str(fp.get("rotation_name", "") or "自定义打轴")

    flight = task._flight
    units = float(getattr(task, "_patrol_units", 3.2768))
    rid = str(getattr(planned, "route_id", "") or getattr(task, "_patrol_active_route_id", ""))
    mid = str(getattr(task, "_patrol_map_id", "sprout_valley"))
    from src.autopilot.shared_steering import load_effective_ppd
    raw_ppd = float(task.config.get("镜头转向灵敏度(像素/度)", 15.0) or 15.0)
    px_per_deg = load_effective_ppd(task, raw_ppd)
    world_guard = getattr(task, "_patrol_world_guard", None)

    localizer = _build_localizer_for_farm(task, rid, mid)
    cnn_det = _build_shiny_detector(task) if purpose == "shiny" else None
    stations = _build_station_plan(planned, route_entries, fp)
    zone_count = sum(1 for s in stations if s["is_zone"])

    started = time.perf_counter()
    deadline = started + loop_value * 60.0 if loop_mode == "minutes" else float("inf")
    max_rounds = 1 if loop_mode == "once" else (loop_value if loop_mode == "rounds" else 10**9)
    rounds_done = 0
    last_refresh = started
    refresh_pos = 0
    actions_executed = 0
    fights = 0
    active_char = "1"
    last_skill_cast: dict[tuple[str, str], float] = {}
    ZONE_RESPAWN_CD_S = 600.0  # 击杀该围栏第一只奇波起算 10 分钟刷新冷却
    zone_cd_map: dict[str, dict[str, Any]] = getattr(task, "_farm_zone_cd_map", None)
    if not isinstance(zone_cd_map, dict):
        zone_cd_map = {}
        setattr(task, "_farm_zone_cd_map", zone_cd_map)
    last_state_text = ""

    def _set_farm_state(text: str) -> None:
        nonlocal last_state_text
        if text == last_state_text:
            return
        last_state_text = text
        try:
            if hasattr(task, "info_set"):
                task.info_set("刷怪状态", text)
        except Exception:
            pass

    def _zone_key(st: dict[str, Any]) -> str:
        return f"{mid}:{round(float(st['x']), 1)},{round(float(st['y']), 1)}"

    def _publish_zone_cds() -> None:
        now_w = time.time()
        expired = [k for k, v in zone_cd_map.items() if float(v.get("ready_at", 0.0)) <= now_w - 5.0]
        for k in expired:
            zone_cd_map.pop(k, None)
        active_items = [
            {
                "name": str(v.get("name", "")),
                "x": round(float(v["x"]), 2),
                "y": round(float(v["y"]), 2),
                "radius_m": round(float(v.get("radius_m", 25.0)), 1),
                "ready_at": round(float(v["ready_at"]), 1),
                "kills": int(v.get("kills", 1)),
            }
            for v in zone_cd_map.values()
            if float(v.get("ready_at", 0.0)) > now_w and str(v.get("map_id", mid)) == mid
        ]
        try:
            if hasattr(task, "info_set"):
                task.info_set("围栏刷新冷却", json.dumps(active_items, ensure_ascii=False) if active_items else "")
        except Exception:
            pass

    def _record_zone_kill(st: dict[str, Any]) -> None:
        """击杀一只奇波时记录该围栏冷却：首次击杀立刻启动 10 分钟倒计时，后续击杀仅累加击杀数。"""
        now_w = time.time()
        zk = _zone_key(st)
        cur_cd = zone_cd_map.get(zk)
        if cur_cd is None or float(cur_cd.get("ready_at", 0.0)) <= now_w:
            zone_cd_map[zk] = {
                "map_id": mid,
                "name": st["name"],
                "x": float(st["x"]),
                "y": float(st["y"]),
                "radius_m": float(st["radius_m"]),
                "ready_at": now_w + ZONE_RESPAWN_CD_S,
                "kills": 1,
            }
            task.log_info(f"【围栏冷却】据点「{st['name']}」首杀奇波，已启动 10:00 刷新倒计时")
        else:
            cur_cd["kills"] = int(cur_cd.get("kills", 0)) + 1
        _publish_zone_cds()

    def _zone_cd_remaining(st: dict[str, Any]) -> float:
        cur_cd = zone_cd_map.get(_zone_key(st))
        if not cur_cd:
            return 0.0
        return max(0.0, float(cur_cd.get("ready_at", 0.0)) - time.time())

    _publish_zone_cds()

    pts0 = route_entries[0] if route_entries else {"x": 0.0, "y": 0.0}
    # 优先用 TP 落地实测坐标初始化当前位置，避免起点偏移
    traj = report.get("trajectory") if isinstance(report, dict) else None
    if isinstance(traj, list) and traj and isinstance(traj[-1], dict) and "x" in traj[-1] and "y" in traj[-1]:
        cur_pos = [float(traj[-1]["x"]), float(traj[-1]["y"])]
    else:
        cur_pos = [float(pts0["x"]), float(pts0["y"])]
    cur_heading = float(getattr(task, "_patrol_arrival_heading", 0.0) or 0.0)

    task.log_info(
        f"刷怪工作站启动：{'刷闪' if purpose == 'shiny' else '纯刷怪'}，"
        f"据点 {zone_count} 个，打轴「{rotation_name}」（{len(actions)} 步），"
        f"循环={'单程交棒' if loop_mode == 'once' else ('无限' if loop_mode == 'infinite' else f'{loop_value} ' + ('轮' if loop_mode == 'rounds' else '分钟'))}",
        notify=True,
    )

    def _alive() -> bool:
        return (
            getattr(task, "enabled", True)
            and not getattr(task.executor, "paused", False)
            and not getattr(task.executor, "exit_event").is_set()
        )

    def _grab_world():
        f = task.next_frame()
        if f is None or task._diagnostic_screen(f) != "world":
            return None
        try:
            from src.perception.debug_overlay import get_debug_overlay
            ov_enabled = bool(getattr(task, "config", {}).get("识别框叠加显示", False))
            ov = get_debug_overlay()
            ov.set_enabled(ov_enabled)
            if ov_enabled:
                get_hwnd = getattr(task, "get_game_hwnd", None)
                hwnd_val = get_hwnd() if callable(get_hwnd) else getattr(getattr(task, "hwnd", None), "hwnd", None)
                if hwnd_val:
                    ov.update_layer("hwnd_sync", (), hwnd=int(hwnd_val), frame_size=(f.shape[1], f.shape[0]))
        except Exception:
            pass
        return f

    heading_reader = task._patrol_heading_reader() if hasattr(task, "_patrol_heading_reader") else None
    fwd_key = str(getattr(flight, "forward_key", "w") or "w")
    is_walking = False
    first_fix_done = False
    last_fix_ok_t = time.perf_counter()
    last_blind_log_t = 0.0
    last_pose_publish = 0.0
    last_nav_log = 0.0
    last_crop_save = 0.0
    saved_crops = 0
    last_refresh_pos = (cur_pos[0], cur_pos[1])

    def _set_combat_anchor(ax: float, ay: float, radius_m: float = 20.0) -> None:
        if hasattr(task, "info_set"):
            try:
                task.info_set("战斗锚点圈", f"{ax:.1f},{ay:.1f},{radius_m:.0f}")
            except Exception:
                pass

    def _clear_combat_anchor() -> None:
        if hasattr(task, "info_set"):
            try:
                task.info_set("战斗锚点圈", "")
            except Exception:
                pass

    def _maybe_switch_refresh_35m() -> None:
        """赶路/绕圈时每移动满 35m 自动切一次角色，刷新游戏 35m 探测范围。"""
        nonlocal last_refresh_pos, refresh_pos, active_char
        if purpose != "shiny" or not refresh_keys:
            return
        moved_m = math.hypot(cur_pos[0] - last_refresh_pos[0], cur_pos[1] - last_refresh_pos[1]) / units
        if moved_m >= 35.0:
            rk = str(refresh_keys[refresh_pos % len(refresh_keys)])
            refresh_pos += 1
            last_refresh_pos = (cur_pos[0], cur_pos[1])
            if _tap_key(rk, 0.05) and rk in ("1", "2", "3"):
                active_char = rk

    def _cnn_scan_burst(frames: int = 3) -> bool:
        """走出 20m 战斗临时范围后连续采样几帧执行 CNN 刷闪扫描，命中返回 True。"""
        if purpose != "shiny":
            return False
        for _ in range(max(1, frames)):
            if not _alive():
                return False
            f_b = _grab_world()
            if f_b is not None:
                _update_pose(f_b)
                if _check_shiny_stop(f_b):
                    return True
            time.sleep(0.14)
        return False

    def _tap_key(key: str, hold_s: float = 0.06) -> bool:
        """直通发送按键（绕开飞行控制器状态机锁死，自动按用户按键绑定映射动作键）。"""
        if callable(world_guard) and world_guard() is False:
            return False
        from src.interaction.key_config import get_game_keys
        gk = get_game_keys(task)
        act_map = {
            "f": gk["interact"],
            "e": gk["skill_e"],
            "r": gk["skill_r"],
            "q": gk["skill_q"],
            "shift": gk["sprint"],
            "space": gk["ascend"],
            "t": gk["mount"],
        }
        actual_key = act_map.get(str(key).lower(), key)
        try:
            task.send_key_down(actual_key, activate=False)
            time.sleep(max(0.03, float(hold_s)))
            return True
        except Exception:
            return False
        finally:
            try:
                task.send_key_up(actual_key)
            except Exception:
                pass

    def _keep_walking(lease_s: float = 1.2) -> None:
        """直通持续按住 W 奔跑：彻底绕开飞行控制器 opt-in 拒签与看门狗自动松键。"""
        nonlocal is_walking
        if callable(world_guard) and world_guard() is False:
            _stop_walking()
            return
        if not is_walking:
            try:
                if task.send_key_down(fwd_key, activate=False):
                    is_walking = True
            except Exception:
                pass

    def _stop_walking() -> None:
        nonlocal is_walking
        if is_walking:
            try:
                task.send_key_up(fwd_key)
            except Exception:
                pass
            is_walking = False

    def _walk_forward(duration_s: float) -> None:
        """短距离贴近（用于锁定后冲向怪物）。"""
        dur = max(0.08, min(1.5, float(duration_s)))
        _keep_walking(dur + 0.25)
        time.sleep(dur)
        _stop_walking()

    def _maybe_save_combat_crop(frame, det_label: str, bbox: tuple[int, int, int, int]) -> None:
        nonlocal last_crop_save, saved_crops
        if saved_crops >= 120 or not bool(getattr(task, "config", {}).get("识别框叠加显示", False)):
            return
        now_c = time.perf_counter()
        if now_c - last_crop_save < 1.5:
            return
        try:
            from pathlib import Path
            fh, fw = frame.shape[:2]
            bx, by, bw, bh = bbox
            cx, cy = bx + bw // 2, by + bh // 2
            x0, y0 = max(0, cx - 48), max(0, cy - 48)
            x1, y1 = min(fw, cx + 48), min(fh, cy + 48)
            if x1 - x0 < 20 or y1 - y0 < 20:
                return
            out_dir = Path(task.storage_root) / "special_kibo_outputs" / "combat_target_crops"
            out_dir.mkdir(parents=True, exist_ok=True)
            fname = out_dir / f"{int(time.time())}_{saved_crops:03d}_{det_label}.jpg"
            ok, buf = cv2.imencode(".jpg", frame[y0:y1, x0:x1], [int(cv2.IMWRITE_JPEG_QUALITY), 92])
            if ok:
                buf.tofile(str(fname))
                last_crop_save = now_c
                saved_crops += 1
        except Exception:
            pass

    def _update_pose(frame):
        nonlocal cur_pos, cur_heading, last_pose_publish, first_fix_done, last_fix_ok_t
        now = time.perf_counter()
        got_arrow_hdg = False
        # 停步刚转镜头后角色身体尚未起步，小地图箭头仍停在旧朝向，0.55s 内禁止用旧箭头覆盖已转好的镜头角
        arrow_locked = now < getattr(_update_pose, "_turn_lock_until", 0.0)
        if heading_reader is not None and not arrow_locked:
            try:
                ch = heading_reader.read(frame, source="minimap_arrow")
                if ch is not None and ch.heading is not None and math.isfinite(float(ch.heading)):
                    has_hist = bool(getattr(_update_pose, "_has_arrow_hist", False))
                    pend_hdg = getattr(_update_pose, "_pending_arrow_hdg", None)
                    in_turn_win = now < getattr(_update_pose, "_expected_turn_until", 0.0)
                    accepted_h, next_h, next_pend = _accept_arrow_heading(
                        float(ch.heading),
                        cur_heading,
                        has_history=has_hist,
                        pending_hdg=pend_hdg,
                        in_turn_window=in_turn_win,
                    )
                    setattr(_update_pose, "_pending_arrow_hdg", next_pend)
                    if accepted_h:
                        cur_heading = next_h
                        setattr(_update_pose, "_has_arrow_hist", True)
                        got_arrow_hdg = True
            except Exception:
                pass
        if localizer is not None:
            try:
                prev_px, prev_py = cur_pos[0], cur_pos[1]
                stale_fix = (not first_fix_done) or ((now - last_fix_ok_t) >= 1.5)
                fix = localizer.locate(
                    frame,
                    now,
                    prior=tuple(cur_pos),
                    force_sift=stale_fix,
                    moving=is_walking,
                    heading_hint=cur_heading,
                )
                if getattr(fix, "accepted", False) and fix.position is not None:
                    cur_pos = [float(fix.position[0]), float(fix.position[1])]
                    last_fix_ok_t = now
                    if first_fix_done and not got_arrow_hdg and is_walking:
                        mdx, mdy = cur_pos[0] - prev_px, cur_pos[1] - prev_py
                        if math.hypot(mdx, mdy) >= 2.0 * units:
                            cur_heading = math.degrees(math.atan2(mdy, mdx)) % 360.0
                    first_fix_done = True
                    if not got_arrow_hdg and getattr(fix, "heading", None) is not None and math.isfinite(float(fix.heading)):
                        cur_heading = float(fix.heading) % 360.0
            except Exception:
                pass
        if now - last_pose_publish >= 0.35:
            last_pose_publish = now
            try:
                from src.map.geometry import Point
                # 仅在取得真实视觉定位后才上报轨迹与实际覆盖，避免未定位时在 TP/Boss 锚点原地画假覆盖圈
                if first_fix_done and hasattr(task, "_patrol_trace"):
                    task._patrol_trace(Point(cur_pos[0], cur_pos[1]), 6.0, "estimated", label="farm", captured_at=now)
                if hasattr(task, "info_set"):
                    task.info_set("当前坐标", f"{cur_pos[0]:.1f}, {cur_pos[1]:.1f}")
                    task.info_set("当前朝向", f"{cur_heading:.1f}°")
            except Exception:
                pass
            # 刷闪全程同步战斗 HUD + 敌方血条/锁定星识别框叠加（仅在用户开启叠加显示时运行）
            try:
                from src.perception.debug_overlay import get_debug_overlay
                if get_debug_overlay().is_enabled():
                    from src.perception.combat_target import publish_combat_ui_overlay
                    publish_combat_ui_overlay(frame, include_targets=True)
            except Exception:
                pass

    def _takeoff_and_ascend(ascend_s: float) -> None:
        """复用巡航同款起飞逻辑（连续跳跃进入飞行态），不再在地面按 T 召唤陆行坐骑。"""
        try:
            if hasattr(flight, "takeoff"):
                flight.takeoff(screen_guard=world_guard)
            flight.hold(flight.ascend_key, ascend_s, screen_guard=world_guard)
        except Exception:
            pass

    def _safe_disengage_for_shiny() -> None:
        """战斗中遇闪保护：先停手 + 解锁中键 + 若仍在进战则后撤拉脱，再尝试起飞升空。"""
        _stop_walking()
        flight.release_all()
        try:
            f_sh = _grab_world()
            if f_sh is not None:
                from src.perception.combat_target import detect_enemy_hp_bars, detect_lockon_star
                stars_sh = detect_lockon_star(f_sh)
                if stars_sh:
                    _dispatch_mmb(task, screen_guard=world_guard)
                    time.sleep(0.14)
                    stars_sh = []
                if _filter_farm_hp_bars(detect_enemy_hp_bars(f_sh), stars_sh):
                    task.log_info("【遇闪保护】当前处于战斗状态，已停手解锁并后撤尝试脱战…")
                    _tap_key("s", 1.15)
                    time.sleep(0.15)
        except Exception:
            pass

    def _handle_shiny_hit(level: str, detail: str) -> str | None:
        # 严格要求达到「已确认（confirmed）」级别才停手解锁、起飞并停止任务；疑似级别不打断战斗与巡逻
        if level != "confirmed":
            return None
        _safe_disengage_for_shiny()
        _set_farm_state("遇闪命中 · 已保护停机")
        task.log_info(f"【刷闪命中】{detail}！已停手解锁并起飞保护视角，停止任务", notify=True)
        _play_shiny_chime(task)
        _takeoff_and_ascend(1.8)
        report["shiny_hit"] = {"level": "confirmed", "detail": detail, "position": list(cur_pos)}
        return "stop"

    shiny_streak: dict[str, Any] = {"count": 0, "first_t": 0.0, "last_t": 0.0, "last_sus_log_t": 0.0}

    def _check_shiny_stop(frame) -> bool:
        if purpose != "shiny":
            return False
        now_s = time.perf_counter()
        if now_s - shiny_streak["last_t"] > 2.5:
            shiny_streak.update(count=0, first_t=0.0, last_t=0.0)
        lvl, detail = _probe_shiny(frame, cnn_det, close_buoy_enabled=True)
        if lvl != "confirmed":
            if lvl == "suspected" and (now_s - shiny_streak["last_sus_log_t"]) >= 12.0:
                shiny_streak["last_sus_log_t"] = now_s
                task.log_info(f"[刷闪忽略疑似] 检测到未达确认级别的疑似信号（{detail}），继续正常战斗与巡逻")
            # 连续 2 帧未确认即清零累计，防止零星偶发误报拼凑凑数
            shiny_streak["miss"] = int(shiny_streak.get("miss", 0)) + 1
            if shiny_streak["miss"] >= 2:
                shiny_streak.update(count=0, first_t=0.0, last_t=0.0, miss=0)
            return False
        shiny_streak["miss"] = 0
        # 严格多帧确认护栏：必须达到「confirmed」级别且在 2.5s 内累计 >= 3 帧、时间跨度 >= 0.80s 才触发停机起飞
        if shiny_streak["count"] == 0:
            shiny_streak.update(count=1, first_t=now_s, last_t=now_s)
            return False
        shiny_streak["count"] += 1
        shiny_streak["last_t"] = now_s
        if shiny_streak["count"] >= 3 and (now_s - shiny_streak["first_t"]) >= 0.80:
            shiny_streak.update(count=0, first_t=0.0, last_t=0.0, miss=0)
            return _handle_shiny_hit("confirmed", detail) == "stop"
        return False

    def _is_target_still_alive_fast(frame) -> bool:
        """极速战斗存活复检（<0.6ms，只查米字星与红血条，不跑 CNN/蓝环，避免打轴卡顿发呆）。"""
        if frame is None:
            return False
        from src.perception.combat_target import detect_enemy_hp_bars, detect_lockon_star
        stars_f = detect_lockon_star(frame)
        return bool(_filter_farm_hp_bars(detect_enemy_hp_bars(frame), stars_f))

    def _run_rotation_cycle(*, on_far=None, min_hp_width: int = 92, is_out_of_fence=None) -> bool:
        """执行一轮打轴；每 3 步极速复检（<0.8ms）：
        - 目标死亡/消失（无米字星 + 无红血条 + 无连击态）：立刻中断停手；
        - 怪拉开距离（血条总宽 < min_hp_width）或连击数字 2.2s 未跳动且无掉血（打空气）：暂停打轴先追近；
        - 施放 Q/E/R 前实时读取右下技能槽冷却/充能状态，明确在 CD 时自动改补普攻不发呆。
        """
        nonlocal active_char, actions_executed, smart_char_entered_at, smart_char_idx, last_f_break_at, smart_mash_combo_idx, smart_mash_combo_unlock_at, last_er_key
        from src.perception.combat_target import (
            detect_enemy_hp_bars,
            detect_f_break_prompt,
            detect_lockon_star,
            publish_combat_ui_overlay,
            read_party_status,
            read_skill_readiness,
        )
        def _maybe_red_ring_dodge(f_chk, now_chk: float, stars_chk) -> bool:
            center_xy = (float(stars_chk[0].cx), float(stars_chk[0].cy)) if stars_chk else None
            if not red_dodge_tracker.update(now_chk, f_chk, center_xy=center_xy):
                return False
            from src.interaction.key_config import resolve_game_key
            dodge_key = resolve_game_key(task, "按键_冲刺", "shift")
            _stop_walking()
            _tap_key(dodge_key, 0.08)
            task.log_info(f"【红圈预警闪避】检测到奇波红圈收缩，已按「{dodge_key}」闪避")
            time.sleep(0.14)
            return True

        def _try_trigger_f_break(f_init) -> bool:
            """最高优先级执行「[F] 失衡击破」：暂停当前打轴，连点并确认提示消失，留足演出衔接时间避免被技能前摇吞键。"""
            nonlocal last_f_break_at, actions_executed
            now_fb = time.perf_counter()
            if not auto_f_break or (now_fb - last_f_break_at) < 0.6 or f_init is None:
                return False
            fb_ok, _, _ = detect_f_break_prompt(f_init)
            if not fb_ok:
                return False
            task.log_info("【失衡击破】检测到 F 击破按钮，暂停打轴优先触发 F")
            _stop_walking()
            triggered = False
            for _ in range(4):
                if not _alive():
                    break
                _tap_key("f", 0.12)
                actions_executed += 1
                time.sleep(0.24)
                f_chk = _grab_world()
                if f_chk is None:
                    break
                still_fb, _, _ = detect_f_break_prompt(f_chk)
                if not still_fb:
                    triggered = True
                    break
            # 给击破动画/处决衔接留足时间，避免立刻续打轴顶掉 F 动作
            time.sleep(0.38 if triggered else 0.16)
            last_f_break_at = time.perf_counter()
            return True

        def _async_tap_w_reface(hold_s: float = 0.12) -> None:
            """并行短按 W 拉正角色面向，不阻塞主线程继续平A/释放技能。"""
            import threading
            def _w_job():
                if callable(world_guard) and world_guard() is False:
                    return
                try:
                    task.send_key_down(fwd_key, activate=False)
                    time.sleep(max(0.06, min(0.22, float(hold_s))))
                except Exception:
                    pass
                finally:
                    try:
                        task.send_key_up(fwd_key)
                    except Exception:
                        pass
            threading.Thread(target=_w_job, name='farm-w-reface', daemon=True).start()

        def _combat_strafe_reface(f_s, stars_s, hps_s, *, now_s: float, last_strafe_t: float) -> float:
            """战斗中动态比例 A/D 横移居中血条/锁定星，随后并行短按 W 回正角色朝向，立即继续打轴不拖慢平A节奏。"""
            if (not stars_s and not hps_s) or (now_s - last_strafe_t) < 1.15:
                return last_strafe_t
            fh_s, fw_s = f_s.shape[:2]
            ref_obj = stars_s[0] if stars_s else hps_s[0]
            scx = float(ref_obj.cx)
            scy = float(ref_obj.cy)
            ea = max(1.0, fw_s * (650.0 / 1920.0))
            eb = max(1.0, fh_s * (380.0 / 1080.0))
            rn_s = math.hypot((scx - fw_s * 0.5) / ea, (scy - fh_s * 0.5) / eb)
            ox_s = scx - fw_s * 0.5
            if rn_s > 0.45 or abs(ox_s) > fw_s * 0.13:
                _stop_walking()
                ratio = abs(ox_s) / max(1.0, fw_s * 0.5)
                strafe_s = max(0.14, min(0.48, 0.10 + 0.58 * ratio))
                _tap_key("a" if ox_s < 0 else "d", strafe_s)
                _async_tap_w_reface(0.12)
                return time.perf_counter()
            return last_strafe_t

        COMBAT_HP_GRACE_S = 2.5

        # 智能滚键盘模式：Q/E/R 哪里亮了点哪里，出现「[F] 失衡击破」最高优先级暂停打轴触发 F，其余全程连续平A
        if smart_mash:
            last_hp_seen_at = time.perf_counter()
            switch_grace_until = 0.0
            last_combat_strafe_t = 0.0
            for step_sm in range(18):
                if not _alive():
                    return False
                now_sm = time.perf_counter()
                f_sm = _grab_world()
                if f_sm is not None:
                    # 每 5 步做一次定位与围栏复核，保证主C平A与技能节奏紧凑连贯
                    if step_sm % 5 == 0:
                        _update_pose(f_sm)
                        if callable(is_out_of_fence) and is_out_of_fence():
                            return False
                    stars_sm = detect_lockon_star(f_sm)
                    hps_sm = _filter_farm_hp_bars(detect_enemy_hp_bars(f_sm), stars_sm)
                    party_sm = read_party_status(f_sm) if (auto_ult_switch or low_hp_switch or bool(getattr(task, "config", {}).get("识别框叠加显示", False))) else []
                    rd_sm = read_skill_readiness(f_sm)
                    publish_combat_ui_overlay(f_sm, party=party_sm or None, skill_rd=rd_sm, include_targets=True)
                    # 0) 最高优先级检测「[F] 失衡击破」：亮起立刻暂停打轴，连点确认触发后再继续
                    if _try_trigger_f_break(f_sm):
                        last_hp_seen_at = time.perf_counter()
                        continue
                    in_switch_grace = now_sm < switch_grace_until
                    if hps_sm:
                        last_hp_seen_at = now_sm
                        if (not in_switch_grace) and callable(on_far) and int(hps_sm[0].total_width) < min_hp_width:
                            on_far(bool(stars_sm))
                    elif (not in_switch_grace) and (now_sm - last_hp_seen_at) >= COMBAT_HP_GRACE_S:
                        return False
                    if not in_switch_grace:
                        _maybe_red_ring_dodge(f_sm, now_sm, stars_sm)
                        last_combat_strafe_t = _combat_strafe_reface(f_sm, stars_sm, hps_sm, now_s=now_sm, last_strafe_t=last_combat_strafe_t)
                    # 1) 按主C / 副角色站场时长自动轮切
                    if len(smart_mash_chars) > 1:
                        stay_lim = smart_mash_main_s if active_char == smart_mash_main_char else smart_mash_sub_s
                        if (now_sm - smart_char_entered_at) >= stay_lim:
                            if active_char in smart_mash_chars:
                                smart_char_idx = (smart_mash_chars.index(active_char) + 1) % len(smart_mash_chars)
                            else:
                                smart_char_idx = (smart_char_idx + 1) % len(smart_mash_chars)
                            nxt_c = smart_mash_chars[smart_char_idx]
                            task.log_info(f"【智能轮切】{active_char}号位站场满 {stay_lim:.0f}s，切换至 {nxt_c}号位")
                            _tap_key(nxt_c, 0.08)
                            active_char = nxt_c
                            smart_char_entered_at = now_sm
                            smart_mash_combo_idx = 0
                            smart_mash_combo_unlock_at = 0.0
                            skill_ready_since.clear()
                            switch_grace_until = time.perf_counter() + 1.0
                            time.sleep(0.20)
                            actions_executed += 1
                            continue
                    # 2) 低血保命 / 大招 R 满自动切人
                    if low_hp_switch and party_sm:
                        cur_n = int(active_char) if active_char in ("1", "2", "3") else 1
                        cur_st = next((p for p in party_sm if p.slot == cur_n), None)
                        if cur_st is not None and 0.01 < cur_st.hp_ratio < 0.35:
                            healthy = [p for p in party_sm if p.slot != cur_n and p.hp_ratio >= 0.50]
                            if healthy:
                                best_p = max(healthy, key=lambda p: p.hp_ratio)
                                _tap_key(str(best_p.slot), 0.05)
                                active_char = str(best_p.slot)
                                smart_char_entered_at = now_sm
                                switch_grace_until = time.perf_counter() + 1.0
                                time.sleep(0.16)
                                continue
                    elif auto_ult_switch and party_sm:
                        cur_n = int(active_char) if active_char in ("1", "2", "3") else 1
                        ready_ult = [p for p in party_sm if p.slot != cur_n and p.r_ready and (now_sm - last_auto_ult_at.get(p.slot, -99.0)) >= 8.0]
                        if ready_ult:
                            u_p = ready_ult[0]
                            last_auto_ult_at[u_p.slot] = now_sm
                            _tap_key(str(u_p.slot), 0.05)
                            active_char = str(u_p.slot)
                            smart_char_entered_at = now_sm
                            switch_grace_until = time.perf_counter() + 1.2
                            last_hp_seen_at = time.perf_counter()
                            time.sleep(0.18)
                            r_u_t0 = time.perf_counter()
                            _tap_key("r", 0.10)
                            time.sleep(0.28)
                            f_ru = _grab_world()
                            if f_ru is not None and not read_skill_readiness(f_ru).hud_visible:
                                ult_end = time.perf_counter() + 5.5
                                while _alive() and time.perf_counter() < ult_end:
                                    time.sleep(0.16)
                                    f_ru2 = _grab_world()
                                    if f_ru2 is not None and read_skill_readiness(f_ru2).hud_visible:
                                        break
                            last_hp_seen_at = time.perf_counter()
                            smart_mash_combo_idx = 0
                            smart_mash_combo_unlock_at = max(smart_mash_combo_unlock_at, r_u_t0 + smart_mash_r_after_s)
                            skill_ready_since.clear()
                            actions_executed += 1
                            continue
                    # 3) Q/E/R 稳定 1.0 秒就绪防抖（几帧闪烁不误放），按下后不查进CD，全程保持穿插平A（140ms 间隔不变）
                    #    R/E 后摇只用来控制：释放后先持续普通平A，满 R/E 后摇时间后切换进入单角色「平A+重击」短轴计数循环
                    if rd_sm.hud_visible:
                        for sk_k, sk_val in (("r", rd_sm.r_ready), ("e", rd_sm.e_ready), ("q", rd_sm.q_ready)):
                            if sk_val is True:
                                skill_ready_since.setdefault((active_char, sk_k), now_sm)
                            elif sk_val is False:
                                skill_ready_since.pop((active_char, sk_k), None)
                    else:
                        skill_ready_since.clear()
                    cast_key = None
                    if rd_sm.hud_visible:
                        for sk_k in ("r", "e", "q"):
                            # 后摇期间互锁“另一技能”（E后摇内禁按R、R后摇内禁按E），但允许同技能若仍稳定就绪满1s自动补按防吞键；Q不受限
                            if sk_k in ("r", "e") and now_sm < smart_mash_combo_unlock_at and sk_k != last_er_key:
                                continue
                            since_t = skill_ready_since.get((active_char, sk_k))
                            if (since_t is not None
                                    and (now_sm - since_t) >= 1.0
                                    and (now_sm - last_skill_cast.get((active_char, sk_k), -99.0)) >= 1.2):
                                cast_key = sk_k
                                break
                    if cast_key is not None:
                        cast_t0 = time.perf_counter()
                        _tap_key(cast_key, 0.10)
                        last_skill_cast[(active_char, cast_key)] = cast_t0
                        skill_ready_since.pop((active_char, cast_key), None)
                        actions_executed += 1
                        if cast_key == "r":
                            last_er_key = "r"
                            time.sleep(0.26)
                            f_r0 = _grab_world()
                            rd_r0 = read_skill_readiness(f_r0) if f_r0 is not None else None
                            if rd_r0 is not None and not rd_r0.hud_visible:
                                _set_farm_state("大招动画中 · 等待 UI 恢复")
                                ult_end = time.perf_counter() + 5.5
                                while _alive() and time.perf_counter() < ult_end:
                                    time.sleep(0.16)
                                    f_u0 = _grab_world()
                                    if f_u0 is not None and read_skill_readiness(f_u0).hud_visible:
                                        break
                            # 以按下 R 的时刻起算 R 后摇（取 max 兼容 R/E 先后顺序）；期间继续穿插普通平A，满时长后启用短轴
                            last_hp_seen_at = time.perf_counter()
                            smart_mash_combo_idx = 0
                            smart_mash_combo_unlock_at = max(smart_mash_combo_unlock_at, cast_t0 + smart_mash_r_after_s)
                        elif cast_key == "e":
                            last_er_key = "e"
                            # 以按下 E 的时刻起算 E 后摇（取 max 兼容 R/E 先后顺序）；若吞键未放出，满1s稳定就绪会自动补按并刷新计时
                            smart_mash_combo_idx = 0
                            smart_mash_combo_unlock_at = max(smart_mash_combo_unlock_at, cast_t0 + smart_mash_e_after_s)
                        # Q 无后摇且不重置短轴；Q/E/R 按完后均不跳过，顺延穿插本步平A（140ms 间隔不变）
                        time.sleep(step_gap_s)
                # 满 R/E 后摇后：选中角色切换为「平A+重击+延迟」短轴计数循环（不再自动穿插额外平A）
                # 未满后摇期间 / 其他非选中角色：保持常规 140ms 节奏穿插平A
                if (smart_mash_combo_char
                        and active_char == smart_mash_combo_char
                        and smart_mash_combo
                        and time.perf_counter() >= smart_mash_combo_unlock_at):
                    c_tok = smart_mash_combo[smart_mash_combo_idx % len(smart_mash_combo)]
                    smart_mash_combo_idx += 1
                    if c_tok == "lmb_hold":
                        _dispatch_lmb_hold(task, lmb_hold_s, screen_guard=world_guard)
                        time.sleep(step_gap_s)
                        actions_executed += 1
                    elif c_tok == "lmb":
                        _dispatch_lmb(task, screen_guard=world_guard)
                        time.sleep(step_gap_s)
                        actions_executed += 1
                    elif c_tok == "wait05":
                        time.sleep(0.5)
                    elif c_tok == "wait1":
                        time.sleep(1.0)
                    elif c_tok.startswith("wait:"):
                        try:
                            time.sleep(max(0.05, min(10.0, float(c_tok[5:]))))
                        except ValueError:
                            pass
                else:
                    _dispatch_lmb(task, screen_guard=world_guard)
                    time.sleep(step_gap_s)
                    actions_executed += 1
            f_end_sm = _grab_world()
            return _is_target_still_alive_fast(f_end_sm) if f_end_sm is not None else False

        last_hp_seen_at = time.perf_counter()
        last_hud_frame = None
        last_hud_t = 0.0
        switch_grace_until = 0.0
        last_combat_strafe_t = 0.0
        for step_i, tok in enumerate(actions):
            if not _alive():
                return False
            now_t = time.perf_counter()
            # 最高优先级：每步执行轴动作前先查「[F] 失衡击破」，亮起立即暂停打轴直到触发并给足衔接时间
            if auto_f_break and (now_t - last_f_break_at) >= 0.6:
                f_fb = _grab_world()
                if f_fb is not None:
                    last_hud_frame = f_fb
                    last_hud_t = now_t
                    if _try_trigger_f_break(f_fb):
                        last_hp_seen_at = time.perf_counter()
                        last_hud_frame = None
                        now_t = time.perf_counter()
            # 每 3 步极速抽检（<1.2ms）：联合红血条（3.5s 消失缓冲）+ 积极 A/D 居中 + 队伍状态
            if step_i > 0 and step_i % 3 == 0:
                f_mid = last_hud_frame if (last_hud_frame is not None and (now_t - last_hud_t) <= 0.12) else _grab_world()
                if f_mid is not None:
                    _update_pose(f_mid)
                    if callable(is_out_of_fence) and is_out_of_fence():
                        return False
                    last_hud_frame = f_mid
                    last_hud_t = now_t
                    stars_m = detect_lockon_star(f_mid)
                    hps_m = _filter_farm_hp_bars(detect_enemy_hp_bars(f_mid), stars_m)
                    c_obs = combo_tracker.observe(f_mid, now_t)
                    party_m = read_party_status(f_mid) if (auto_ult_switch or low_hp_switch or bool(getattr(task, "config", {}).get("识别框叠加显示", False))) else []
                    rd_m = read_skill_readiness(f_mid) if bool(getattr(task, "config", {}).get("识别框叠加显示", False)) else None
                    publish_combat_ui_overlay(f_mid, party=party_m or None, skill_rd=rd_m, combo_obs=c_obs, include_targets=True)
                    in_switch_grace = now_t < switch_grace_until
                    if hps_m:
                        last_hp_seen_at = now_t
                    elif (not in_switch_grace) and (now_t - last_hp_seen_at) >= COMBAT_HP_GRACE_S:
                        return False
                    if not in_switch_grace:
                        _maybe_red_ring_dodge(f_mid, now_t, stars_m)
                        last_combat_strafe_t = _combat_strafe_reface(f_mid, stars_m, hps_m, now_s=now_t, last_strafe_t=last_combat_strafe_t)
                        # 1) 低血量自动切人保命（勾选生效）
                        if low_hp_switch and party_m:
                            cur_slot_n = int(active_char) if active_char in ("1", "2", "3") else 1
                            cur_st = next((p for p in party_m if p.slot == cur_slot_n), None)
                            if cur_st is not None and 0.01 < cur_st.hp_ratio < 0.35:
                                healthy = [p for p in party_m if p.slot != cur_slot_n and p.hp_ratio >= 0.50]
                                if healthy:
                                    best_p = max(healthy, key=lambda p: p.hp_ratio)
                                    task.log_info(f"【低血保命】{cur_slot_n}号位血量 {cur_st.hp_ratio * 100:.0f}%，自动切换至 {best_p.slot}号位")
                                    _tap_key(str(best_p.slot), 0.05)
                                    active_char = str(best_p.slot)
                                    last_hud_frame = None
                                    time.sleep(0.16)
                        # 2) 后台大招 R 满自动切人释放（勾选生效）
                        elif auto_ult_switch and party_m:
                            cur_slot_n = int(active_char) if active_char in ("1", "2", "3") else 1
                            ready_ult = [
                                p for p in party_m
                                if p.slot != cur_slot_n and p.r_ready and (now_t - last_auto_ult_at.get(p.slot, -99.0)) >= 8.0
                            ]
                            if ready_ult:
                                u_p = ready_ult[0]
                                last_auto_ult_at[u_p.slot] = now_t
                                task.log_info(f"【满大招切人】检测到 {u_p.slot}号位大招 R 已满，切出释放大招")
                                _tap_key(str(u_p.slot), 0.05)
                                active_char = str(u_p.slot)
                                last_hud_frame = None
                                time.sleep(0.18)
                                _tap_key("r", 0.06)
                                actions_executed += 1
                                time.sleep(0.26)
                                f_ur = _grab_world()
                                if f_ur is not None and not read_skill_readiness(f_ur).hud_visible:
                                    _set_farm_state(f"{u_p.slot}号位大招动画中 · 等待 UI 恢复")
                                    ult_end = time.perf_counter() + 4.8
                                    while _alive() and time.perf_counter() < ult_end:
                                        time.sleep(0.16)
                                        f_u2 = _grab_world()
                                        if f_u2 is not None and read_skill_readiness(f_u2).hud_visible:
                                            break
                                    no_hit_since = time.perf_counter()
                                    miss_checks = 0
                        hp_dropped = False
                        if hps_m:
                            cur_ratio = float(hps_m[0].hp_ratio)
                            if last_hp_ratio is not None and (last_hp_ratio - cur_ratio) >= 0.015:
                                hp_dropped = True
                            last_hp_ratio = cur_ratio
                        if hp_dropped:
                            no_hit_since = now_t
                        if callable(on_far) and not in_switch_grace:
                            too_far = bool(hps_m and int(hps_m[0].total_width) < min_hp_width)
                            whiffing = (now_t - no_hit_since) >= 3.2 and bool(hps_m)
                            if too_far or whiffing:
                                if whiffing and not too_far:
                                    task.log_info("[命中反馈] 连续攻击未见掉血，暂停打轴重新贴近")
                                on_far(bool(stars_m))
                                no_hit_since = time.perf_counter()
            if tok in ("1", "2", "3"):
                _tap_key(tok, 0.05)
                active_char = tok
                last_hud_frame = None  # 切人后刷新技能冷却观测
                switch_grace_until = time.perf_counter() + 1.0
                no_hit_since = time.perf_counter()
                miss_checks = 0
                time.sleep(max(0.10, step_gap_s))
                actions_executed += 1
            elif tok == "lmb":
                _dispatch_lmb(task, screen_guard=world_guard)
                time.sleep(step_gap_s)
                actions_executed += 1
            elif tok == "lmb_hold":
                _dispatch_lmb_hold(task, lmb_hold_s, screen_guard=world_guard)
                time.sleep(step_gap_s)
                actions_executed += 1
            elif tok in ("q", "e", "r"):
                cd = float((skill_cooldowns.get(active_char) or {}).get(tok, 0.0) or 0.0)
                if cd > 0.0 and (now_t - last_skill_cast.get((active_char, tok), -999.0)) < cd:
                    _dispatch_lmb(task, screen_guard=world_guard)
                    time.sleep(0.14)
                    actions_executed += 1
                    continue
                # 实时 HUD 冷却/充能检测（缓存 0.18s 内帧，明确处于冷却暗态时直接补普攻跳过）
                f_sk = last_hud_frame if (last_hud_frame is not None and (now_t - last_hud_t) <= 0.18) else _grab_world()
                pre_rd = None
                if f_sk is not None:
                    last_hud_frame = f_sk
                    last_hud_t = now_t
                    pre_rd = read_skill_readiness(f_sk)
                    if pre_rd.is_blocked(tok):
                        _dispatch_lmb(task, screen_guard=world_guard)
                        time.sleep(0.14)
                        actions_executed += 1
                        continue
                _tap_key(tok, 0.10)
                last_skill_cast[(active_char, tok)] = now_t
                actions_executed += 1
                last_hud_frame = None
                if tok == "r":
                    # R 为大招：按下后所有 UI 会彻底消失播放动画 2~4 秒；等待动画播完、UI 恢复再继续后续打轴，防止空按或误判脱战
                    time.sleep(0.26)
                    f_r = _grab_world()
                    rd_r = read_skill_readiness(f_r) if f_r is not None else None
                    # 若刚才 R 确实满充能但按完后 UI 没消失且白环仍在（被前摇吞键），补按 1 次
                    if rd_r is not None and rd_r.hud_visible and pre_rd is not None and pre_rd.r_ready is True and rd_r.r_ready is True:
                        _tap_key("r", 0.06)
                        time.sleep(0.24)
                        f_r = _grab_world()
                        rd_r = read_skill_readiness(f_r) if f_r is not None else None
                    if rd_r is not None and not rd_r.hud_visible:
                        _set_farm_state("大招动画中 · 等待 UI 恢复")
                        ult_end = time.perf_counter() + 4.8
                        while _alive() and time.perf_counter() < ult_end:
                            time.sleep(0.16)
                            f_u = _grab_world()
                            if f_u is not None and read_skill_readiness(f_u).hud_visible:
                                break
                        # 大招期间重置血条消失缓冲计时，避免动画遮挡导致误判脱战
                        last_hp_seen_at = time.perf_counter()
                else:
                    # Q / E 防吞键校验：若按下前明确就绪，0.18s 后状态仍未切到归零/变暗，补按 1 次再继续
                    time.sleep(0.18)
                    if pre_rd is not None and ((tok == "q" and pre_rd.q_ready is True) or (tok == "e" and pre_rd.e_ready is True)):
                        f_qe = _grab_world()
                        if f_qe is not None:
                            rd_qe = read_skill_readiness(f_qe)
                            still_ready = (rd_qe.q_ready is True) if tok == "q" else (rd_qe.e_ready is True)
                            if rd_qe.hud_visible and still_ready:
                                _tap_key(tok, 0.06)
                                time.sleep(0.14)
            elif tok == "shift":
                _tap_key("shift", 0.06)
                time.sleep(0.14)
                actions_executed += 1
            elif tok == "f":
                _tap_key("f", 0.05)
                time.sleep(0.14)
                actions_executed += 1
            elif tok == "wait05":
                time.sleep(0.5)
            elif tok == "wait1":
                time.sleep(1.0)
            elif tok.startswith("wait:"):
                try:
                    time.sleep(max(0.05, min(10.0, float(tok[5:]))))
                except ValueError:
                    pass
        f_end = _grab_world()
        return _is_target_still_alive_fast(f_end) if f_end is not None else False

    def _walk_to(tx: float, ty: float, arrive_m: float = 6.5, timeout_s: float = 28.0, *, allow_sprint: bool = True) -> str:
        """飞控级铁线陆行：航段投影贴线 + 急转弯先对齐再起跑 + 严格先 W 后 Shift + 助跑/侧跳脱困。"""
        nonlocal cur_heading, last_nav_log, last_blind_log_t
        t_end = min(deadline, time.perf_counter() + timeout_s)
        sx, sy = cur_pos[0], cur_pos[1]
        seg_dx, seg_dy = tx - sx, ty - sy
        seg_len_u = math.hypot(seg_dx, seg_dy)
        prog_pos = (cur_pos[0], cur_pos[1])
        prog_t = time.perf_counter()
        last_transit_dash = 0.0
        walk_started_at = 0.0
        unstuck_side = 0
        walk_lock_streak = 0
        last_walk_unlock_t = 0.0
        try:
            while _alive() and time.perf_counter() < t_end:
                frame = _grab_world()
                if frame is None:
                    _stop_walking()
                    walk_started_at = 0.0
                    time.sleep(0.10)
                    continue
                _ensure_dismounted(task, flight, frame)
                _update_pose(frame)
                _maybe_switch_refresh_35m()
                if _check_shiny_stop(frame):
                    _stop_walking()
                    return "shiny_stop"
                now_wchk = time.perf_counter()
                d_walk = _detect_combat_target(frame, target_name=target_name, ocr=None)
                if d_walk is not None and d_walk.get("locked"):
                    walk_lock_streak += 1
                else:
                    walk_lock_streak = 0
                if walk_lock_streak >= 2 and (now_wchk - last_walk_unlock_t) >= 0.90:
                    last_walk_unlock_t = now_wchk
                    walk_lock_streak = 0
                    _stop_walking()
                    walk_started_at = 0.0
                    _dispatch_mmb(task, screen_guard=world_guard)
                    task.log_info("[赶路脱锁] 检测到移动期间残留锁定星标，已按中键解锁")
                    time.sleep(0.16)
                    continue
                dist_m = math.hypot(tx - cur_pos[0], ty - cur_pos[1]) / units
                if dist_m <= arrive_m:
                    _stop_walking()
                    return "arrived"
                now_n = time.perf_counter()
                if localizer is not None and (now_n - last_fix_ok_t) >= 1.8:
                    _stop_walking()
                    walk_started_at = 0.0
                    if now_n - last_blind_log_t >= 3.0:
                        last_blind_log_t = now_n
                        task.log_info("[定位保护] 视觉定位短暂失锁，停步原地重定位（禁止盲走）")
                    time.sleep(0.16)
                    continue
                # 卡脚检测（1.5s 内净位移 < 1.4m）：先助跑带跳越障，再侧移带跳绕障
                if math.hypot(cur_pos[0] - prog_pos[0], cur_pos[1] - prog_pos[1]) / units >= 1.4:
                    prog_pos = (cur_pos[0], cur_pos[1])
                    prog_t = now_n
                    unstuck_side = 0
                elif now_n - prog_t >= 1.50:
                    prog_t = now_n
                    prog_pos = (cur_pos[0], cur_pos[1])
                    unstuck_side += 1
                    if unstuck_side % 2 == 1:
                        task.log_info("[刷怪脱困] 检测到卡脚阻挡，按 W 助跑 + 跳跃翻越障碍")
                        _keep_walking(1.0)
                        if walk_started_at <= 0.0:
                            walk_started_at = now_n
                        _tap_key("space", 0.16)
                        time.sleep(0.28)
                    else:
                        strafe_key = "a" if ((unstuck_side // 2) % 2 == 1) else "d"
                        task.log_info(f"[刷怪脱困] 连续阻挡，侧移 {strafe_key.upper()} + 跳跃绕障")
                        _stop_walking()
                        walk_started_at = 0.0
                        try:
                            task.send_key_down(strafe_key, activate=False)
                            time.sleep(0.06)
                            _tap_key("space", 0.16)
                            time.sleep(0.34)
                        finally:
                            try:
                                task.send_key_up(strafe_key)
                            except Exception:
                                pass
                        _keep_walking(1.0)
                        walk_started_at = time.perf_counter()
                    continue

                # 航段投影铁线前瞻：偏离 AB 走廊时瞄准线上前方 9m 投影点，强力拉回录制路线
                aim_x, aim_y = tx, ty
                if seg_len_u > max(12.0 * units, arrive_m * units) and dist_m > 9.0:
                    t_proj = ((cur_pos[0] - sx) * seg_dx + (cur_pos[1] - sy) * seg_dy) / (seg_len_u * seg_len_u)
                    t_proj = max(0.0, min(1.0, t_proj))
                    proj_x = sx + t_proj * seg_dx
                    proj_y = sy + t_proj * seg_dy
                    cte_m = math.hypot(cur_pos[0] - proj_x, cur_pos[1] - proj_y) / units
                    if cte_m >= 2.0:
                        look_u = min(seg_len_u * (1.0 - t_proj), 9.0 * units)
                        aim_x = proj_x + (seg_dx / seg_len_u) * look_u
                        aim_y = proj_y + (seg_dy / seg_len_u) * look_u

                bearing = math.degrees(math.atan2(aim_y - cur_pos[1], aim_x - cur_pos[0])) % 360.0
                delta_w = abs(((bearing - cur_heading + 180.0) % 360.0) - 180.0)
                if now_n - last_nav_log >= 3.0:
                    last_nav_log = now_n
                    task.log_info(f"[刷怪寻路] pos=({cur_pos[0]:.1f},{cur_pos[1]:.1f}) hdg={cur_heading:.0f}° -> ({tx:.1f},{ty:.1f}) dist={dist_m:.1f}m bearing={bearing:.0f}°")

                # 急转弯处理：偏差 >42° 时先松 W 快速连转对齐至 ≤18° 再起步，绝不歪着冲出十几米
                if delta_w > 42.0:
                    _stop_walking()
                    walk_started_at = 0.0
                    for _t_i in range(6):
                        cur_heading = _turn_toward_bearing(task, cur_heading, bearing, px_per_deg=px_per_deg, deadband_deg=2.0)
                        setattr(_update_pose, "_turn_lock_until", time.perf_counter() + 0.35)
                        setattr(_update_pose, "_expected_turn_until", time.perf_counter() + 0.55)
                        setattr(_update_pose, "_pending_arrow_hdg", None)
                        time.sleep(0.025)
                        if abs(((bearing - cur_heading + 180.0) % 360.0) - 180.0) <= 18.0:
                            break
                    _keep_walking(1.2)
                    walk_started_at = time.perf_counter()
                    time.sleep(0.05)
                    continue

                cur_heading = _turn_toward_bearing(task, cur_heading, bearing, px_per_deg=px_per_deg, deadband_deg=1.8)
                was_w = is_walking
                _keep_walking(1.2)
                if (not was_w) or walk_started_at <= 0.0:
                    walk_started_at = time.perf_counter()
                now_sprint = time.perf_counter()
                # 严格先 W 后 Shift：必须已持续按住 W 起跑 >=0.32s 且朝向偏差 <=22° 才允许补 Shift 冲刺
                if (
                    allow_sprint
                    and is_walking
                    and (now_sprint - walk_started_at) >= 0.32
                    and delta_w <= 22.0
                    and dist_m > 12.0
                    and (now_sprint - last_transit_dash) >= 2.4
                ):
                    last_transit_dash = now_sprint
                    _tap_key("shift", 0.05)
                time.sleep(0.05)
            return "timeout"
        finally:
            _stop_walking()

    def _farm_inside_zone(st: dict[str, Any], *, return_to_center: bool = True) -> str:
        """电子围栏内严格闭环状态机：
        1. 仅在「中键锁定米字星」或「红血条进战」时开打（绝不对误报蓝环乱放技能）；
        2. 锁定后按 W 靠近（血条总宽 >= 130px 或箭头快转停步）-> 打轴（目标消失立刻中断停手）；
        3. 锁定消失后原地连按最多 3 次中键尝试续锁（附微转视角），锁中继续打；
        4. 锁不中则沿电子围栏外圈 6 等分点绕圈 + 边走边按中键索敌；
        5. 整圈走完确认圈内再无怪（或达到驻留上限），回到本点中心后再前往下一点。
        """
        nonlocal last_refresh, refresh_pos, fights, cur_heading, last_blind_log_t
        cx, cy = st["x"], st["y"]
        r_m = float(st["radius_m"])
        # 环线半径取围栏半径的 60%（留足 40% 安全缓冲），按顺时针顺序排布 6 个环点（数学角 0°=东, 90°=北，顺时针递减）
        ring_r_m = max(4.5, r_m * 0.50)
        r_u = ring_r_m * units
        ring_angles_cw = (0.0, 300.0, 240.0, 180.0, 120.0, 60.0)
        ring_pts = [
            (cx + r_u * math.cos(math.radians(a)), cy + r_u * math.sin(math.radians(a)))
            for a in ring_angles_cw
        ]

        def _pick_smooth_ring_index() -> int:
            """求角色到环线最近点的方位角，取其顺时针方向的下一个环点作为并轨入口起点。"""
            ang_deg = math.degrees(math.atan2(cur_pos[1] - cy, cur_pos[0] - cx)) % 360.0
            # ring_angles_cw = (0, 300, 240, 180, 120, 60)，顺时针为角度递减，找严格在顺时针前方的最近环点
            best_i = 0
            best_cw = 361.0
            for idx_a, a_deg in enumerate(ring_angles_cw):
                cw_diff = (ang_deg - a_deg) % 360.0
                if cw_diff < 12.0:
                    cw_diff += 360.0
                if cw_diff < best_cw:
                    best_cw = cw_diff
                    best_i = idx_a
            return best_i

        ring_i = _pick_smooth_ring_index()
        merged_on_ring = False
        clean_pts_done = 0  # 并轨进环后连续无遇敌走过的顺时针环点数，满 6 个 = 从起点完整顺时针绕回起点
        zone_start = time.perf_counter()
        zone_end = min(deadline, zone_start + max(45.0, float(st["stay_s"])))
        last_mmb_probe_t = 0.0
        CLOSE_HP_WIDTH_PX = 112  # 整体血槽总宽门槛（<112px 表示目标较远、整体血条偏小，切主C后先靠近再开打）

        def _outside_fence(margin: float = 1.0, *, extra_m: float = 1.5) -> bool:
            limit_m = max(r_m * margin, r_m + extra_m)
            return (math.hypot(cur_pos[0] - cx, cur_pos[1] - cy) / units) > limit_m

        def _ensure_unlocked() -> None:
            """多帧确认解锁：防止单帧闪烁漏检导致带锁按 W 原地绕怪转圈。"""
            from src.perception.combat_target import detect_lockon_star
            for _u_try in range(2):
                saw_star = False
                for _chk_i in range(2):
                    f_u = _grab_world()
                    if f_u is not None and detect_lockon_star(f_u):
                        saw_star = True
                        break
                    if _chk_i == 0:
                        time.sleep(0.09)
                if not saw_star:
                    return
                _dispatch_mmb(task, screen_guard=world_guard)
                time.sleep(0.18)

        def _try_mmb_lock(attempts: int = 1) -> dict[str, Any] | None:
            """发鼠标中键索敌并留足识别余量（0.15s + 0.18s），避免连按过快把刚锁上的星又关掉。"""
            nonlocal cur_heading
            if _outside_fence():
                return None
            yaw_steps = (0, 140, -280)
            for k in range(max(1, attempts)):
                if not _alive() or _outside_fence():
                    return None
                if k > 0 and hasattr(task, "active_and_send_mouse_delta"):
                    dx = yaw_steps[k % len(yaw_steps)]
                    task.active_and_send_mouse_delta(dx, 0, activate=False, steps=2, delay=0.02)
                    cur_heading = (cur_heading - dx / max(1.0, px_per_deg)) % 360.0
                    time.sleep(0.10)
                _dispatch_mmb(task, screen_guard=world_guard)
                for wait_s in (0.15, 0.18):
                    time.sleep(wait_s)
                    f_l = _grab_world()
                    if f_l is not None:
                        _update_pose(f_l)
                        d_l = _detect_combat_target(f_l, target_name="", ocr=None)
                        if d_l is not None and (d_l.get("locked") or d_l.get("in_combat")):
                            return d_l
            return None

        def _star_ellipse_norm(frame_s, det_s: dict[str, Any] | None) -> tuple[float, float, float]:
            """返回目标在 3D 浮标同款中心椭圆坐标系中的归一化半径 r_norm 及 (cx_p, cy_p)：
            r_norm <= 0.70 为 70% 宽松舒适区；<= 1.00 为有效椭圆内；> 1.00 为极端偏移（飞高/贴边）。
            """
            if frame_s is None or det_s is None or "bbox" not in det_s:
                return 0.0, 960.0, 540.0
            fh_s, fw_s = frame_s.shape[:2]
            bx, by, bw, bh = det_s["bbox"]
            scx, scy = float(bx) + float(bw) * 0.5, float(by) + float(bh) * 0.5
            ea = max(1.0, 650.0 * (fw_s / 1920.0))
            eb = max(1.0, 380.0 * (fh_s / 1080.0))
            rn = math.hypot((scx - fw_s * 0.5) / ea, (scy - fh_s * 0.5) / eb)
            return rn, scx, scy

        def _relock_sector_180(*, force_unlock_first: bool = False) -> dict[str, Any] | None:
            """意外脱锁/星甩出画面补救：先按需补按一次中键解除可能残留的远距/屏外锁死视角，再纯按鼠标相对位移在 180° 扇形内做 3×60° 扫查 + 轻按 W + 中键重锁。"""
            if _outside_fence():
                return None
            # 1) 仅在连续确认当前画面确实看不到八角星且无血条时，才按一次中键解除可能残留的屏外锁定，绝不误解当前可见目标！
            if force_unlock_first:
                f_u1 = _grab_world()
                d_u1 = _detect_combat_target(f_u1, target_name="", ocr=None) if f_u1 is not None else None
                if d_u1 is not None and (d_u1.get("locked") or d_u1.get("in_combat")):
                    return d_u1
                _dispatch_mmb(task, screen_guard=world_guard)
                time.sleep(0.16)
            # 3) 3 次 60° 扇形扫查（最大覆盖 180°，不依赖原地不动的小地图箭头）
            step_degs = (60.0, -120.0, 180.0)
            for idx_s, deg in enumerate(step_degs):
                if not _alive() or _outside_fence():
                    return None
                if hasattr(task, "active_and_send_mouse_delta"):
                    dx_s = int(round(deg * max(5.0, px_per_deg)))
                    for _ in range(3):
                        task.active_and_send_mouse_delta(int(round(dx_s / 3.0)), 0, activate=False, steps=1, delay=0.015)
                        time.sleep(0.02)
                _tap_key(fwd_key, 0.08)
                time.sleep(0.06)
                _dispatch_mmb(task, screen_guard=world_guard)
                for wait_s in (0.14, 0.18):
                    time.sleep(wait_s)
                    f_rs = _grab_world()
                    if f_rs is not None:
                        _update_pose(f_rs)
                        d_rs = _detect_combat_target(f_rs, target_name="", ocr=None)
                        if d_rs is not None and (d_rs.get("locked") or d_rs.get("in_combat")):
                            task.log_info(f"【意外脱锁重锁】第 {idx_s + 1}/3 次 60° 扇形扫查重新锁定成功")
                            return d_rs
            return None

        def _center_lockon_strafe(det_hint: dict[str, Any] | None = None, *, max_steps: int = 2, flow_forward: bool = True) -> dict[str, Any] | None:
            """锁定后一步到位大幅 A/D 侧移居中，去掉多次顿挫，侧移完立刻流畅接 W 往前修正。"""
            d_cur = det_hint
            steps_cap = min(max(1, max_steps), 2)
            moved_any = False
            for step_c in range(steps_cap):
                if not _alive() or _outside_fence():
                    break
                f_c = _grab_world()
                if f_c is None:
                    break
                _update_pose(f_c)
                if step_c > 0 or d_cur is None or "bbox" not in d_cur:
                    d_new = _detect_combat_target(f_c, target_name="", ocr=None)
                    if d_new is not None and (d_new.get("locked") or d_new.get("in_combat")):
                        d_cur = d_new
                    elif step_c > 0:
                        break
                if d_cur is None or "bbox" not in d_cur:
                    break
                rn_c, scx_c, _ = _star_ellipse_norm(f_c, d_cur)
                fw_c = float(f_c.shape[1])
                ox_c = scx_c - fw_c * 0.5
                tol_px = fw_c * (0.085 if step_c == 0 else 0.07)
                if abs(ox_c) <= tol_px and rn_c <= 0.45:
                    break
                _stop_walking()
                off_ratio = abs(ox_c) / max(1.0, fw_c * 0.5)
                strafe_s = max(0.26, min(0.44, 0.22 + 0.48 * off_ratio))
                _tap_key("a" if ox_c < 0 else "d", strafe_s)
                moved_any = True
                time.sleep(0.02)
                if off_ratio <= 0.32:
                    break
            if moved_any and flow_forward and _alive() and not _outside_fence():
                _walk_forward(0.14)
            return d_cur

        def _approach_target(max_s: float = 4.2, *, locked: bool = True, allow_jump: bool = True) -> tuple[bool, bool, bool, bool]:
            """锁定后贴近：
            - 先用 A/D 横向走动让锁定点居中，再持续按 W 靠近；
            - 途中锁定点偏离中心 >7.5% 时立刻停 W 用 A/D 横向走动拉回居中；
            - 实时累计小地图箭头旋转角：单帧 >=26° 或连续累计旋转 >=55° 即判定已绕怪近身，立刻停 W 开打；
            - 血条总宽 >= CLOSE_HP_WIDTH_PX 也立刻停步；
            返回 (still_locked_or_combat, seen_hp, last_in_ellipse, close_by_spin)。
            """
            nonlocal cur_heading
            t_lim = time.perf_counter() + max_s
            prev_h = cur_heading
            cum_spin = 0.0
            last_spin_t = time.perf_counter()
            close_by_spin = False
            app_prog_pos = (cur_pos[0], cur_pos[1])
            app_prog_t = time.perf_counter()
            last_nudge_lmb_t = time.perf_counter()
            app_stalls = 0
            app_miss_streak = 0
            seen_hp_local = False
            last_in_ellipse_local = True
            still_locked_local = locked
            # 起步前先用 A/D 把锁定点横向居中，避免一按 W 就斜着绕圈
            _center_lockon_strafe(max_steps=2)
            _keep_walking(max_s + 0.3)
            while _alive() and time.perf_counter() < t_lim:
                time.sleep(0.14)
                f_chk = _grab_world()
                if f_chk is None:
                    break
                _update_pose(f_chk)
                if _outside_fence():
                    _stop_walking()
                    return False, seen_hp_local, last_in_ellipse_local, False
                now_a = time.perf_counter()
                # 累计小地图箭头旋转判定：只要箭头在持续旋转（累计 >=55° 或单步 >=26°），说明已贴近奇波开始绕圈，立刻停 W 开打！
                spin = abs(((cur_heading - prev_h + 180.0) % 360.0) - 180.0)
                prev_h = cur_heading
                if spin >= 5.0:
                    cum_spin += spin
                    last_spin_t = now_a
                elif (now_a - last_spin_t) >= 0.65:
                    cum_spin = 0.0
                if spin >= 26.0 or cum_spin >= 55.0:
                    close_by_spin = True
                    _stop_walking()
                    task.log_info(f"【贴近判定】小地图箭头持续旋转（单步 {spin:.0f}° / 累计 {cum_spin:.0f}°），判定已近身，停步平A开打")
                    break
                if math.hypot(cur_pos[0] - app_prog_pos[0], cur_pos[1] - app_prog_pos[1]) / units >= 0.8:
                    app_prog_pos = (cur_pos[0], cur_pos[1])
                    app_prog_t = now_a
                elif now_a - app_prog_t >= 0.90:
                    app_stalls += 1
                    app_prog_t = now_a
                    app_prog_pos = (cur_pos[0], cur_pos[1])
                    if app_stalls >= 3:
                        _stop_walking()
                        _ensure_unlocked()
                        task.log_info(f"[贴近绕障] 据点「{st['name']}」目标被地形阻挡不可达，解锁放弃")
                        return False, seen_hp_local, last_in_ellipse_local, False
                    skey_a = "a" if (app_stalls % 2 == 1) else "d"
                    if allow_jump:
                        _keep_walking(0.8)
                        _tap_key("space", 0.16)
                        time.sleep(0.08)
                    _stop_walking()
                    _tap_key(skey_a, 0.36)
                    _keep_walking(1.2)
                    continue
                d_chk = _detect_combat_target(f_chk, target_name="", ocr=None)
                if d_chk is None or not (d_chk.get("locked") or d_chk.get("in_combat")):
                    # 未检测到目标时立刻停步，绝不按着 W 盲冲往围栏边缘跑；连续 3 帧看不到再判脱锁退出
                    _stop_walking()
                    app_miss_streak += 1
                    if app_miss_streak >= 3:
                        return False, seen_hp_local, last_in_ellipse_local, False
                    continue
                app_miss_streak = 0
                still_locked_local = bool(d_chk.get("locked") or d_chk.get("in_combat"))
                if d_chk.get("in_combat"):
                    seen_hp_local = True
                if int(d_chk.get("hp_total_width", 0) or 0) >= CLOSE_HP_WIDTH_PX:
                    _stop_walking()
                    return True, seen_hp_local, last_in_ellipse_local, True
                rn, scx, scy = _star_ellipse_norm(f_chk, d_chk)
                last_in_ellipse_local = (rn <= 1.0)
                fh_c, fw_c = f_chk.shape[:2]
                ox_c = scx - fw_c * 0.5
                if rn > 1.0:
                    # 极端偏移（飞高奇波或甩到屏幕边缘）：停 W 防继续绕圈，闭环 A/D 横向拉回居中 + 偏上方补跳 + 平 A
                    _stop_walking()
                    _center_lockon_strafe(d_chk, max_steps=3)
                    if allow_jump and scy < fh_c * 0.38:
                        _tap_key("space", 0.07)
                        time.sleep(0.05)
                    _dispatch_lmb(task, screen_guard=world_guard)
                    time.sleep(0.16)
                    _dispatch_lmb(task, screen_guard=world_guard)
                    last_nudge_lmb_t = now_a
                    continue
                if rn > 0.38 or abs(ox_c) > fw_c * 0.075:
                    # 锁定点偏离中心 >7.5% 时停 W，用 A/D 横向走动拉回居中后再续按 W（不再刚横移完就盲冲把偏移抵消）
                    _stop_walking()
                    _center_lockon_strafe(d_chk, max_steps=2)
                    _keep_walking(1.2)
                else:
                    _keep_walking(1.2)
                # W 多 A 少：持续奔跑每满 1.15s 才极短点 1 下平 A 尝试开怪，几乎不打断奔跑节奏
                if (not seen_hp_local) and (now_a - last_nudge_lmb_t) >= 1.15:
                    _stop_walking()
                    _dispatch_lmb(task, screen_guard=world_guard)
                    last_nudge_lmb_t = now_a
                    time.sleep(0.08)
                    _keep_walking(1.2)
            _stop_walking()
            # 跑到近身后，若仍未出红血条但保持锁定，先居中再平 A 1 下确认开怪（不再连点 3 下）
            if still_locked_local and not seen_hp_local and _alive() and not _outside_fence():
                _center_lockon_strafe(max_steps=2)
                _dispatch_lmb(task, screen_guard=world_guard)
                time.sleep(0.20)
                f_ag = _grab_world()
                if f_ag is not None:
                    _update_pose(f_ag)
                    d_ag = _detect_combat_target(f_ag, target_name="", ocr=None)
                    if d_ag is not None and d_ag.get("in_combat"):
                        seen_hp_local = True
            return still_locked_local, seen_hp_local, last_in_ellipse_local, close_by_spin

        def _engage_locked_loop(init_det: dict[str, Any]) -> str:
            """锁定后一条龙（纯红血条作为进入战斗的唯一依据 + 远程拉怪角色 + 电子围栏越界硬拦截 + 首杀 10 分钟 CD）。"""
            nonlocal fights, zone_end, active_char, smart_char_entered_at, smart_mash_combo_idx, smart_mash_combo_unlock_at
            fight_t0 = time.perf_counter()
            det_cur: dict[str, Any] | None = init_det
            melee_ok = False
            seen_hp_bar = bool(init_det.get("in_combat", False))
            last_star_in_ellipse = True
            was_locked_any = bool(init_det.get("locked", False))
            no_hp_approach_tries = 0
            tried_ranged_pull = False
            switched_to_pull_next = False
            combo_tracker.reset()
            combat_ax, combat_ay = cur_pos[0], cur_pos[1]
            _set_combat_anchor(combat_ax, combat_ay, 20.0)
            try:
                while _alive() and time.perf_counter() < deadline and det_cur is not None:
                    if _outside_fence(extra_m=3.5 if seen_hp_bar else 1.5):
                        if was_locked_any:
                            _dispatch_mmb(task, screen_guard=world_guard)
                            time.sleep(0.14)
                        task.log_info(f"[围栏保护] 追怪超出电子围栏（R={r_m:.0f}m），中止索敌并解锁回中心")
                        return "out_of_fence"
                    fights += 1
                    is_locked = bool(det_cur.get("locked", False))
                    in_combat = bool(det_cur.get("in_combat", False))
                    if is_locked:
                        was_locked_any = True
                    if in_combat:
                        seen_hp_bar = True
                    hp_w_pre = int(det_cur.get("hp_total_width", 0) or 0)
                    # 远程拉怪角色：只要配置了远程拉怪角色且目标尚未近身（未出红血条，或血条仍较远），强制切到远程位先用 A/D 居中再平 A 拉怪
                    if ranged_pull_char and (not tried_ranged_pull) and ((not in_combat) or (0 < hp_w_pre < CLOSE_HP_WIDTH_PX)):
                        tried_ranged_pull = True
                        _stop_walking()
                        time.sleep(0.10)
                        # 不信任缓存且防刹步/后摇吞键：间隔 0.12s 连发 2 次切人键（已在目标位时再按无副作用）
                        _tap_key(ranged_pull_char, 0.10)
                        time.sleep(0.12)
                        _tap_key(ranged_pull_char, 0.10)
                        active_char = ranged_pull_char
                        smart_char_entered_at = time.perf_counter()
                        time.sleep(0.22)
                        _set_farm_state(f"{st['name']} · {ranged_pull_char}号位远程拉怪")
                        dist_edge_m = math.hypot(cur_pos[0] - cx, cur_pos[1] - cy) / units
                        near_fence_edge = dist_edge_m >= (r_m * 0.78)
                        EDGE_FACE_HP_PX = 82
                        if near_fence_edge:
                            task.log_info(f"【边缘试探拉怪】当前距中心 {dist_edge_m:.1f}m（≥78% 围栏半径），仅做 1 次试探拉怪防追圈外怪")
                        else:
                            task.log_info(f"【梯度远程拉怪】已切至 {ranged_pull_char}号位（A1标准步 → A2加长步 → A3标准步）")
                        det_cur = _center_lockon_strafe(det_cur, max_steps=1, flow_forward=True) or det_cur
                        rp_miss = 0
                        max_beats = 2 if near_fence_edge else 4
                        edge_tiny_hp = False
                        for rp_beat in range(max_beats):
                            if not _alive():
                                break
                            _dispatch_lmb(task, screen_guard=world_guard)
                            time.sleep(0.24)
                            f_rp = _grab_world()
                            if f_rp is None:
                                break
                            _update_pose(f_rp)
                            if _outside_fence():
                                _ensure_unlocked()
                                task.log_info(f"[围栏保护] 远程拉怪时超出电子围栏（R={r_m:.0f}m），解锁回中心")
                                return "out_of_fence"
                            d_rp = _detect_combat_target(f_rp, target_name="", ocr=None)
                            if d_rp is not None and d_rp.get("in_combat"):
                                rp_hp_w = int(d_rp.get("hp_total_width", 0) or 0)
                                if near_fence_edge and 0 < rp_hp_w < EDGE_FACE_HP_PX:
                                    edge_tiny_hp = True
                                    task.log_info(f"【边缘防追圈外】血条过小（{rp_hp_w}px < {EDGE_FACE_HP_PX}px），判定目标在圈外，取消锁定退回环线")
                                    break
                                det_cur = d_rp
                                in_combat = True
                                seen_hp_bar = True
                                # 只有整体血条总宽 >= CLOSE_HP_WIDTH_PX 才算已近身；整体偏小时切主C后先靠近再输出
                                melee_ok = (rp_hp_w >= CLOSE_HP_WIDTH_PX)
                                no_hp_approach_tries = 0
                                if ranged_pull_next_char:
                                    _tap_key(ranged_pull_next_char, 0.10)
                                    time.sleep(0.10)
                                    _tap_key(ranged_pull_next_char, 0.10)
                                    active_char = ranged_pull_next_char
                                    switched_to_pull_next = True
                                    smart_char_entered_at = time.perf_counter()
                                    smart_mash_combo_idx = 0
                                    time.sleep(0.18)
                                    task.log_info(f"【远程拉怪】{ranged_pull_char}号位命中并出现红血条（{rp_hp_w}px），切换至 {ranged_pull_next_char}号位开打")
                                else:
                                    task.log_info(f"【远程拉怪】{ranged_pull_char}号位命中并出现红血条，直接进入正常输出")
                                break
                            if d_rp is None or not d_rp.get("locked"):
                                rp_miss += 1
                                if rp_miss >= 2:
                                    break
                            else:
                                rp_miss = 0
                                det_cur = d_rp
                            if rp_beat < (max_beats - 1) and _alive() and not _outside_fence():
                                step_segs = (0.48, 0.48, 0.48) if ((not near_fence_edge) and rp_beat == 1) else (0.44, 0.42)
                                hit_during_step = False
                                for seg_i, seg_s in enumerate(step_segs):
                                    if not _alive() or _outside_fence():
                                        break
                                    _walk_forward(seg_s)
                                    if seg_i < len(step_segs) - 1:
                                        f_rpm = _grab_world()
                                        if f_rpm is not None:
                                            _update_pose(f_rpm)
                                            if _outside_fence():
                                                _ensure_unlocked()
                                                task.log_info(f"[围栏保护] 远程拉怪迈步超出电子围栏（R={r_m:.0f}m），解锁回中心")
                                                return "out_of_fence"
                                            d_rpm = _detect_combat_target(f_rpm, target_name="", ocr=None)
                                            if d_rpm is not None and d_rpm.get("in_combat"):
                                                rpm_hp_w = int(d_rpm.get("hp_total_width", 0) or 0)
                                                if near_fence_edge and 0 < rpm_hp_w < EDGE_FACE_HP_PX:
                                                    edge_tiny_hp = True
                                                    hit_during_step = True
                                                    break
                                                det_cur = d_rpm
                                                in_combat = True
                                                seen_hp_bar = True
                                                melee_ok = (rpm_hp_w >= CLOSE_HP_WIDTH_PX)
                                                no_hp_approach_tries = 0
                                                if ranged_pull_next_char:
                                                    _tap_key(ranged_pull_next_char, 0.10)
                                                    time.sleep(0.10)
                                                    _tap_key(ranged_pull_next_char, 0.10)
                                                    active_char = ranged_pull_next_char
                                                    switched_to_pull_next = True
                                                    smart_char_entered_at = time.perf_counter()
                                                    smart_mash_combo_idx = 0
                                                    time.sleep(0.18)
                                                    task.log_info(f"【远程拉怪】{ranged_pull_char}号位命中并出现红血条（{rpm_hp_w}px），切换至 {ranged_pull_next_char}号位开打")
                                                hit_during_step = True
                                                break
                                if hit_during_step:
                                    break
                        if near_fence_edge and (not in_combat or edge_tiny_hp):
                            _stop_walking()
                            _ensure_unlocked()
                            if _alive():
                                _tap_key("s", 0.45)
                            task.log_info(f"【边缘防追圈外】据点「{st['name']}」边缘试探未命中近身怪，已解锁后退并续跑原环线（保留已扫角度）")
                            return "edge_skip"
                    # 若已走完远程梯度拉怪仍未打出红血条，说明目标太远或被地形阻挡：直接解锁放弃，绝不对着空气硬冲
                    if tried_ranged_pull and not in_combat:
                        _ensure_unlocked()
                        task.log_info(f"【拉怪放弃】据点「{st['name']}」远程梯度拉怪未打出红血条，解锁继续绕圈")
                        return "abandoned"
                    hp_w = int(det_cur.get("hp_total_width", 0) or 0)
                    need_approach = (not in_combat) or (hp_w > 0 and hp_w < CLOSE_HP_WIDTH_PX and not melee_ok)
                    if need_approach:
                        _set_farm_state(f"{st['name']} · 贴近锁定目标")
                        reached, app_hp, app_in_ell, _ = _approach_target(3.6 if not in_combat else 2.0, locked=is_locked)
                        if app_hp:
                            in_combat = True
                            seen_hp_bar = True
                        last_star_in_ellipse = app_in_ell
                        if _outside_fence():
                            _ensure_unlocked()
                            task.log_info(f"[围栏保护] 靠近目标时超出电子围栏（R={r_m:.0f}m），中止索敌并解锁回中心")
                            return "out_of_fence"
                        if not reached:
                            melee_ok = False
                            no_hp_approach_tries = 0
                            tried_ranged_pull = False
                            det_cur = _relock_sector_180(force_unlock_first=False)
                            was_locked_any = bool(det_cur and det_cur.get("locked"))
                            seen_hp_bar = bool(det_cur and det_cur.get("in_combat"))
                            continue
                        if not in_combat:
                            # 仅允许 1 次贴近确认；未配远程拉怪且贴近仍无红血条时直接解锁放弃，绝不对空气开打
                            _ensure_unlocked()
                            task.log_info(f"【贴近放弃】据点「{st['name']}」贴近后仍未出红血条，解锁继续绕圈")
                            return "abandoned"
                        no_hp_approach_tries = 0
                        melee_ok = True
                    elif hp_w >= CLOSE_HP_WIDTH_PX:
                        melee_ok = True
                    # 严格进战闸门：只有真正打出红血条才切主C进大轴，绝不凭箭头旋转对着空气输出
                    if not in_combat:
                        continue
                    # 无论是远程4发命中还是贴近后打出的红血条，进战首拍统一按「拉怪后优先切」切到目标位并重置站场计时
                    if ranged_pull_next_char and not switched_to_pull_next:
                        switched_to_pull_next = True
                        if active_char != ranged_pull_next_char:
                            _tap_key(ranged_pull_next_char, 0.08)
                            active_char = ranged_pull_next_char
                            time.sleep(0.20)
                            task.log_info(f"【拉怪切人】已打出红血条，优先切换至 {ranged_pull_next_char}号位开打")
                        smart_char_entered_at = time.perf_counter()
                        smart_mash_combo_idx = 0
                        smart_mash_combo_unlock_at = 0.0
                        skill_ready_since.clear()
                    _stop_walking()
                    _set_farm_state(f"{st['name']} · 打轴输出（已遇敌 {fights}）")
                    _run_rotation_cycle(
                        on_far=lambda lk: _approach_target(1.6, locked=lk, allow_jump=False)[0],
                        min_hp_width=60,
                        is_out_of_fence=lambda: _outside_fence(extra_m=3.5),
                    )
                    f_post = _grab_world()
                    if f_post is not None:
                        _update_pose(f_post)
                        if _outside_fence(extra_m=3.5 if seen_hp_bar else 1.5):
                            _ensure_unlocked()
                            task.log_info(f"[围栏保护] 战斗移出电子围栏（R={r_m:.0f}m），解锁并回中心继续绕圈")
                            return "out_of_fence"
                        drift_m = math.hypot(cur_pos[0] - combat_ax, cur_pos[1] - combat_ay) / units
                        if drift_m > 20.0:
                            _clear_combat_anchor()
                            task.log_info(f"[战斗20m范围] 已远离原战斗点 {drift_m:.1f}m，触发 CNN 刷闪扫描…")
                            if _cnn_scan_burst(3):
                                return "shiny_stop"
                            combat_ax, combat_ay = cur_pos[0], cur_pos[1]
                            _set_combat_anchor(combat_ax, combat_ay, 20.0)
                        d_post = _detect_combat_target(f_post, target_name="", ocr=None)
                        if d_post is not None and (d_post.get("locked") or d_post.get("in_combat")):
                            rn_p, _, _ = _star_ellipse_norm(f_post, d_post)
                            last_star_in_ellipse = (rn_p <= 1.0)
                            if d_post.get("in_combat"):
                                seen_hp_bar = True
                            else:
                                # 刚击杀完一只怪，游戏自动锁定下一只较远奇波（仅有八角星无红血条）：重置进战与拉怪标记，先拉怪/靠近出红血条再打
                                if seen_hp_bar:
                                    _record_zone_kill(st)
                                    if _check_shiny_stop(f_post):
                                        return "shiny_stop"
                                seen_hp_bar = False
                                melee_ok = False
                                no_hp_approach_tries = 0
                                tried_ranged_pull = False
                                switched_to_pull_next = False
                            det_cur = d_post
                            continue
                        # 区分「正常击杀（曾出红血条且星在椭圆内消失）」与「意外脱锁/屏外失锁」
                        if seen_hp_bar and last_star_in_ellipse:
                            _record_zone_kill(st)
                            if _check_shiny_stop(f_post):
                                return "shiny_stop"
                            seen_hp_bar = False
                            was_locked_any = False
                            melee_ok = False
                            tried_ranged_pull = False
                            switched_to_pull_next = False
                            det_cur = _try_mmb_lock(attempts=3)
                            if det_cur is not None:
                                was_locked_any = bool(det_cur.get("locked"))
                                seen_hp_bar = bool(det_cur.get("in_combat"))
                                task.log_info(f"【中键续锁】据点「{st['name']}」锁定下一只奇波，继续拉怪靠近开打")
                            continue
                        # 意外脱锁或星在椭圆外消失：先不盲按中键解锁（防止中键开关把仍在锁定的目标关掉），直接 180° 扇形重锁
                        melee_ok = False
                        tried_ranged_pull = False
                        det_cur = _relock_sector_180(force_unlock_first=False)
                        was_locked_any = bool(det_cur and det_cur.get("locked"))
                        seen_hp_bar = bool(det_cur and det_cur.get("in_combat"))
                        continue
                    if time.perf_counter() >= zone_end:
                        return "cleared"
                    melee_ok = False
                    tried_ranged_pull = False
                    det_cur = _try_mmb_lock(attempts=3)
                return "cleared"
            finally:
                _clear_combat_anchor()
                # 战斗结束后补回战斗耗时，且保证至少留足 25s 完成一圈干净的 60% 环线复查
                now_fin = time.perf_counter()
                zone_end = min(deadline, max(zone_end + (now_fin - fight_t0), now_fin + 25.0))

        def _return_to_fence_center(reason: str) -> str:
            _stop_walking()
            _ensure_unlocked()
            _set_farm_state(f"{st['name']} · 越界回中心")
            task.log_info(f"【电子围栏回退】{reason}，先返回据点「{st['name']}」中心再重新绕围栏索敌")
            for attempt_ret in range(2):
                mv_back = _walk_to(cx, cy, arrive_m=min(4.0, max(2.5, r_m * 0.18)), timeout_s=16.0, allow_sprint=False)
                if mv_back == "shiny_stop":
                    return "shiny_stop"
                if mv_back == "arrived" or not _outside_fence(extra_m=0.0):
                    break
                # 首次回中心超时且仍在圈外：跳+侧绕脱困再强制拉回圈内
                if attempt_ret == 0 and _alive():
                    _tap_key("space", 0.08)
                    time.sleep(0.08)
                    _tap_key("d", 0.50)
            return "ok"

        task.log_info(f"进入电子围栏据点「{st['name']}」（R={r_m:.0f}m），开始绕外圈 + 中键索敌")
        mmb_abandon_until = 0.0
        # 进圈先按一次中键，脚边有怪直接开打（越界则立刻回中心）
        d0 = _try_mmb_lock(attempts=1)
        if d0 is not None:
            task.log_info(f"【中键索敌】据点「{st['name']}」命中锁定米字星，贴近开打")
            res_e0 = _engage_locked_loop(d0)
            if res_e0 == "shiny_stop":
                return "shiny_stop"
            if res_e0 == "out_of_fence":
                if _return_to_fence_center("进圈首战超出电子围栏") == "shiny_stop":
                    return "shiny_stop"
            elif res_e0 == "abandoned":
                mmb_abandon_until = time.perf_counter() + 4.0

        prog_pos = (cur_pos[0], cur_pos[1])
        prog_t = time.perf_counter()
        unstuck_side = 0
        w_pulse_on_since = 0.0
        in_ring_pulse_pause = False

        def _reset_after_combat(res_code: str) -> None:
            nonlocal clean_pts_done, merged_on_ring, ring_i, prog_pos, prog_t, last_mmb_probe_t, mmb_abandon_until, w_pulse_on_since, in_ring_pulse_pause
            now_rc = time.perf_counter()
            prog_pos = (cur_pos[0], cur_pos[1])
            prog_t = now_rc
            last_mmb_probe_t = now_rc
            w_pulse_on_since = 0.0
            in_ring_pulse_pause = False
            if res_code == "edge_skip":
                mmb_abandon_until = now_rc + 3.5
                return
            clean_pts_done = 0
            merged_on_ring = False
            setattr(_farm_inside_zone, "_cw_swept_deg", 0.0)
            ring_i = _pick_smooth_ring_index()
            if res_code == "abandoned":
                mmb_abandon_until = now_rc + 4.0

        try:
            while _alive() and time.perf_counter() < zone_end and clean_pts_done < len(ring_pts):
                now = time.perf_counter()
                frame = _grab_world()
                if frame is None:
                    _stop_walking()
                    w_pulse_on_since = 0.0
                    in_ring_pulse_pause = False
                    time.sleep(0.12)
                    continue
                _ensure_dismounted(task, flight, frame)
                _update_pose(frame)
                _maybe_switch_refresh_35m()
                if _check_shiny_stop(frame):
                    return "shiny_stop"

                # 严格电子围栏边界：绕圈期间绝不允许越界索敌，超出先返回据点中心再重绕一圈
                if _outside_fence():
                    if _return_to_fence_center("绕圈偏离超出电子围栏") == "shiny_stop":
                        return "shiny_stop"
                    _reset_after_combat("out_of_fence")
                    continue

                # 定时切人刷新（仅当配置了额外刷新间隔时触发）
                if refresh_interval_s > 0 and (now - last_refresh) >= refresh_interval_s:
                    rk = refresh_keys[refresh_pos % len(refresh_keys)]
                    refresh_pos += 1
                    last_refresh = now
                    _tap_key(rk, 0.05)
                    continue

                # 仅在已有真实红血条进战时自动切战斗；若画面上已经带着锁定八角星，也绝不再按中键（防止中键把刚锁上的怪关掉！）
                det_now = _detect_combat_target(frame, target_name="", ocr=None)
                if det_now is not None and det_now.get("in_combat"):
                    res_e = _engage_locked_loop(det_now)
                    if res_e == "shiny_stop":
                        return "shiny_stop"
                    if res_e == "out_of_fence":
                        if _return_to_fence_center("战斗追击超出电子围栏") == "shiny_stop":
                            return "shiny_stop"
                    _reset_after_combat(res_e)
                    continue

                # 若处于放弃冷却期却仍残留锁定星：立刻停步解锁，绝不带锁按 W 绕怪转圈
                if now < mmb_abandon_until and det_now is not None and det_now.get("locked"):
                    _stop_walking()
                    _ensure_unlocked()
                    continue
                # 若当前帧已检测到锁定八角星：先复检 1 帧确认不是单帧误报，确认后直接拉怪/贴近开打，绝不再按中键开关把它解锁！
                if now >= mmb_abandon_until and det_now is not None and det_now.get("locked"):
                    time.sleep(0.14)
                    f_lk = _grab_world()
                    d_lk = _detect_combat_target(f_lk, target_name="", ocr=None) if f_lk is not None else None
                    if d_lk is not None and (d_lk.get("locked") or d_lk.get("in_combat")):
                        task.log_info(f"【持续锁定】据点「{st['name']}」检测到已锁定目标，直接拉怪贴近（不重复按中键）")
                        res_e = _engage_locked_loop(d_lk)
                        if res_e == "shiny_stop":
                            return "shiny_stop"
                        if res_e == "out_of_fence":
                            if _return_to_fence_center("持续锁定追击超出电子围栏") == "shiny_stop":
                                return "shiny_stop"
                        _reset_after_combat(res_e)
                        continue

                # 边沿环线全速奔跑边按中键索敌（不停 W 急刹，跑动中直接触发中键；锁中后由下一拍/即时检测停步进战）
                if now >= mmb_abandon_until and now - last_mmb_probe_t >= 1.35:
                    last_mmb_probe_t = now
                    _dispatch_mmb(task, screen_guard=world_guard)
                    time.sleep(0.06)
                    f_probe = _grab_world()
                    if f_probe is not None:
                        _update_pose(f_probe)
                        cand = _detect_combat_target(f_probe, target_name="", ocr=None)
                        if cand is not None and (cand.get("in_combat") or cand.get("locked")):
                            _stop_walking()
                            task.log_info(f"【中键索敌】据点「{st['name']}」绕圈中锁中目标，贴近开打")
                            res_e = _engage_locked_loop(cand)
                            if res_e == "shiny_stop":
                                return "shiny_stop"
                            if res_e == "out_of_fence":
                                if _return_to_fence_center("中键索敌追击超出电子围栏") == "shiny_stop":
                                    return "shiny_stop"
                            _reset_after_combat(res_e)
                            continue

                # 防盲走保护：绕圈期间若视觉定位超过 1.8s 未刷新，立刻停步原地重定位，绝不按着 W 一路跑出围栏
                if localizer is not None and (now - last_fix_ok_t) >= 1.8:
                    _stop_walking()
                    w_pulse_on_since = 0.0
                    in_ring_pulse_pause = False
                    if now - last_blind_log_t >= 3.0:
                        last_blind_log_t = now
                        task.log_info("[定位保护] 绕圈时视觉定位短暂失锁，停步原地重定位（禁止盲走出圈）")
                    time.sleep(0.18)
                    continue

                # 仅在确实处于前走状态（含短暂 W 脉冲松键间隙）时才累计卡障计时，彻底杜绝原地转向/停步触发“反复跳跃微移”死循环
                moved_prog_m = math.hypot(cur_pos[0] - prog_pos[0], cur_pos[1] - prog_pos[1]) / units
                if moved_prog_m >= 0.9:
                    prog_pos = (cur_pos[0], cur_pos[1])
                    prog_t = now
                    setattr(_farm_inside_zone, "_ring_stalls", 0)
                elif (not is_walking) and (not in_ring_pulse_pause):
                    prog_pos = (cur_pos[0], cur_pos[1])
                    prog_t = now
                elif now - prog_t >= 1.65:
                    prog_t = now
                    prog_pos = (cur_pos[0], cur_pos[1])
                    ring_stalls = int(getattr(_farm_inside_zone, "_ring_stalls", 0)) + 1
                    setattr(_farm_inside_zone, "_ring_stalls", ring_stalls)
                    w_pulse_on_since = 0.0
                    in_ring_pulse_pause = False
                    if ring_stalls >= 2:
                        ring_i = (ring_i + 1) % len(ring_pts)
                        if merged_on_ring:
                            clean_pts_done += 1
                        setattr(_farm_inside_zone, "_ring_stalls", 0)
                        _farm_inside_zone._ring_pt_i = ring_i
                        _farm_inside_zone._ring_pt_t0 = now
                        task.log_info(f"[环线绕障] 当前环点被障碍阻挡，顺时针切往下一环点 {ring_i + 1}/{len(ring_pts)}")
                        _keep_walking(0.8)
                        _tap_key("space", 0.16)
                        time.sleep(0.10)
                        continue
                    skey = "a" if (unstuck_side % 2 == 0) else "d"
                    unstuck_side += 1
                    _keep_walking(0.8)
                    _tap_key("space", 0.16)
                    time.sleep(0.08)
                    _stop_walking()
                    _tap_key(skey, 0.50)
                    _walk_forward(0.45)
                    prog_t = time.perf_counter()
                    continue

                # 顺时针连续圆弧前瞻（Pure Pursuit）45% 同心圆巡逻：
                # 引导点始终位于当前极角顺时针前方 26°~32° 的圆弧上，全程边走边丝滑微调镜头，走标准圆弧不画折线、不切弦、不频繁刹车。
                dist_c_m = math.hypot(cur_pos[0] - cx, cur_pos[1] - cy) / units
                rad_err_m = abs(dist_c_m - ring_r_m)
                ang_now = math.degrees(math.atan2(cur_pos[1] - cy, cur_pos[0] - cx)) % 360.0
                if not merged_on_ring:
                    if rad_err_m <= max(3.5, r_m * 0.18):
                        merged_on_ring = True
                        ring_i = _pick_smooth_ring_index()
                        clean_pts_done = 0
                        setattr(_farm_inside_zone, "_cw_swept_deg", 0.0)
                        setattr(_farm_inside_zone, "_cw_prev_ang", ang_now)
                        setattr(_farm_inside_zone, "_ring_stalls", 0)
                        task.log_info(f"[环线并轨] 已平滑并入 50% 顺时针圆环（R={ring_r_m:.1f}m），开始连续圆弧绕圈")
                    else:
                        # 未上环时向目标圆环顺时针前方 34° 切入，平滑贴环
                        carrot_deg = (ang_now - 34.0) % 360.0
                        gx = cx + r_u * math.cos(math.radians(carrot_deg))
                        gy = cy + r_u * math.sin(math.radians(carrot_deg))
                        _set_farm_state(f"{st['name']} · 顺时针并轨进环（距中心 {dist_c_m:.0f}m）")
                if merged_on_ring:
                    prev_ang = getattr(_farm_inside_zone, "_cw_prev_ang", ang_now)
                    # 数学角顺时针为递减，计算本帧顺时针推进角（限制单帧跳变 <=45° 防定位抖动虚增）
                    step_cw = (prev_ang - ang_now) % 360.0
                    if 0.0 < step_cw <= 45.0 and dist_c_m >= max(2.5, ring_r_m * 0.40):
                        cw_swept = float(getattr(_farm_inside_zone, "_cw_swept_deg", 0.0)) + step_cw
                        setattr(_farm_inside_zone, "_cw_swept_deg", cw_swept)
                    else:
                        cw_swept = float(getattr(_farm_inside_zone, "_cw_swept_deg", 0.0))
                    setattr(_farm_inside_zone, "_cw_prev_ang", ang_now)
                    clean_pts_done = min(len(ring_pts), int(cw_swept // 56.0))
                    if cw_swept >= 340.0:
                        clean_pts_done = len(ring_pts)
                        continue
                    _set_farm_state(f"{st['name']} · 顺时针绕圈 {min(len(ring_pts), clean_pts_done + 1)}/{len(ring_pts)}（{cw_swept:.0f}° · 距中心 {dist_c_m:.0f}m）")
                    # 连续比例半径纠偏 + 外向曲率补偿：消除三段阶梯画折线，紧贴 50% 标准圆环
                    rad_diff = dist_c_m - ring_r_m
                    target_r_m = max(
                        ring_r_m * 0.72,
                        min(ring_r_m * 1.25, ring_r_m * 1.04 - rad_diff * 0.65),
                    )
                    if dist_c_m > r_m * 0.74:
                        target_r_m = min(target_r_m, ring_r_m * 0.80)
                    lookahead_deg = 14.0 if rad_err_m <= 2.5 else 18.0
                    carrot_deg = (ang_now - lookahead_deg) % 360.0
                    target_r_u = target_r_m * units
                    gx = cx + target_r_u * math.cos(math.radians(carrot_deg))
                    gy = cy + target_r_u * math.sin(math.radians(carrot_deg))
                bearing_g = math.degrees(math.atan2(gy - cur_pos[1], gx - cur_pos[0])) % 360.0
                delta_g = abs(((bearing_g - cur_heading + 180.0) % 360.0) - 180.0)
                if delta_g > 95.0:
                    # 仅接近掉头的超大角度偏差（>95°）才短停转正，日常绕圈全程不断 W 边跑边转
                    _stop_walking()
                    for _turn_step in range(3):
                        cur_heading = _turn_toward_bearing(task, cur_heading, bearing_g, px_per_deg=px_per_deg, deadband_deg=2.0)
                        setattr(_update_pose, "_turn_lock_until", time.perf_counter() + 0.35)
                        setattr(_update_pose, "_expected_turn_until", time.perf_counter() + 0.55)
                        setattr(_update_pose, "_pending_arrow_hdg", None)
                        time.sleep(0.02)
                        if abs(((bearing_g - cur_heading + 180.0) % 360.0) - 180.0) <= 35.0:
                            break
                    _keep_walking(1.2)
                    in_ring_pulse_pause = False
                    prog_t = time.perf_counter()
                    prog_pos = (cur_pos[0], cur_pos[1])
                    time.sleep(0.04)
                else:
                    # 全程持续按住 W + 1.5° 微死区连续微调，贴合圆弧不再直冲 8° 再拐
                    cur_heading = _turn_toward_bearing(task, cur_heading, bearing_g, px_per_deg=px_per_deg, deadband_deg=1.5)
                    _keep_walking(1.2)
                    in_ring_pulse_pause = False
                    time.sleep(0.04)
        finally:
            _stop_walking()
            _ensure_unlocked()

        # 一圈绕完或驻留时间到：若后续仍有据点/下一轮则先回中心；末站收尾直接结束不再折返
        if _alive() and time.perf_counter() < deadline:
            if not return_to_center:
                task.log_info(f"据点「{st['name']}」已清完（{clean_pts_done}/{len(ring_pts)}），末站收尾直接结束不回中心")
                return "done"
            _set_farm_state(f"{st['name']} · 清圈回中心")
            if clean_pts_done >= len(ring_pts):
                task.log_info(f"据点「{st['name']}」50% 环线已完整绕清（{clean_pts_done}/{len(ring_pts)}），返回据点中心后前往下一点")
            else:
                task.log_info(f"据点「{st['name']}」驻留时间到（已绕环线 {clean_pts_done}/{len(ring_pts)}），返回据点中心后前往下一点")
            mv_c = _walk_to(cx, cy, arrive_m=3.0, timeout_s=12.0, allow_sprint=False)
            if mv_c == "shiny_stop":
                return "shiny_stop"
        return "done"

    f0 = _grab_world()
    _ensure_dismounted(task, flight, f0)

    status = "complete"
    shiny_stopped = False
    try:
        while _alive() and rounds_done < max_rounds and time.perf_counter() < deadline:
            _publish_zone_cds()
            ready_zones = [s for s in stations if s["is_zone"] and _zone_cd_remaining(s) <= 0.0]
            for st_idx, st in enumerate(stations):
                if not _alive() or time.perf_counter() >= deadline:
                    break
                if st["is_zone"]:
                    rem_cd = _zone_cd_remaining(st)
                    if rem_cd > 0.0 and ready_zones:
                        mm_s = f"{int(rem_cd) // 60:02d}:{int(rem_cd) % 60:02d}"
                        task.log_info(f"【围栏冷却】据点「{st['name']}」冷却中（剩余 {mm_s}），跳过前往已刷新据点")
                        continue
                _set_farm_state(f"陆行赶路 -> {st['name']}")
                mv = _walk_to(st["x"], st["y"], arrive_m=3.5 if not st["is_zone"] else min(6.0, max(3.5, st["radius_m"] * 0.45)))
                if mv == "shiny_stop":
                    shiny_stopped = True
                    break
                if st["is_zone"]:
                    is_final_station = (st_idx == len(stations) - 1) and (loop_mode == "once" or (rounds_done + 1) >= max_rounds)
                    res_z = _farm_inside_zone(st, return_to_center=not is_final_station)
                    if res_z == "shiny_stop":
                        shiny_stopped = True
                        break
            if shiny_stopped:
                break
            rounds_done += 1
            task.log_info(f"刷怪工作站完成第 {rounds_done} 轮（累计遇敌 {fights} 次，动作 {actions_executed} 次）")
    finally:
        _stop_walking()
        _clear_combat_anchor()
        flight.release_all()

    report["farm_workstation"] = {
        "purpose": purpose,
        "rotation_name": rotation_name,
        "zones": zone_count,
        "rounds_done": rounds_done,
        "fights": fights,
        "actions_executed": actions_executed,
        "shiny_stopped": shiny_stopped,
        "elapsed_seconds": round(time.perf_counter() - started, 1),
    }
    return {
        "status": status,
        "shiny_stopped": shiny_stopped,
        "pulses": getattr(task, "_patrol_run_pulses", 0),
        "waypoints": len(route_entries),
        "passed": [{"point_id": e.get("point_id", ""), "kind": "farm_complete"} for e in route_entries],
    }
