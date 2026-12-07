"""Clean Unified Autopilot V2（极简统一飞控内核）

设计原则：
1. 零历史继承链：不依赖旧 runner / aa_runner / brain / 40+ 严格回放证明屏障；结构清晰，方便后续 1:1 迁入 C#。
2. 黄金法则（只信游戏画面与真实位移反馈）：所有按键/鼠标下发均为 fire-and-forget，绝不因按键接口返回 False
   或偶发延迟而阻断任务；唯一阻断来源是用户停机、连续多帧画面离开世界/失焦，或真实位置停滞。
3. 真实飞行物理（镜头角与角色箭头分离）：空中松开 W 悬停时转鼠标只转镜头、不转角色箭头，按住 W 飞行时角色箭头
   才追随镜头；因此用 camera_heading 跟踪鼠标实时转角，大角转向 0.15s 内对准镜头后立刻按 W 走，直飞稳态时用
   真实小地图箭头平滑校准 camera_heading，彻底杜绝原地转圈。
4. C# 原生 30us 内联守卫优先 + 异步 Phase-F（+SIFT+频谱三层兜底）定位 + 独立异步发现线程。
"""
from __future__ import annotations

import math
import time
from uuid import uuid4

from src.autopilot.arrow import ArrowReader
from src.autopilot.experimental_localizers import PhaseCorrelateLocalizer
from src.autopilot.geometry import angle_diff, bearing, unit, wrap360
from src.autopilot.localizer import CorridorImage
from src.autopilot.pipeline import LatestWorker
from src.image.flight_pixel_detector import detect_flight_pixels
from src.map.geometry import Point
from src.map.wasd_navigation import Measurement, NavigationError


class CleanAutopilotV2:
    """极简统一飞控执行器（~25Hz 主闭环 + 异步 Phase-F 定位 + 异步发现 + C# 内联守卫）。"""

    TICK_SECONDS = 0.04          # 目标 ~25Hz 主循环
    FIX_INTERVAL_S = 0.07        # ~14Hz 提交一次异步 Phase-F 定位
    DISCOVERY_INTERVAL_S = 0.14  # ~7Hz 提交一次异步奇波/蛋/HUD 识别
    TRACE_INTERVAL_S = 0.20      # ~5Hz 发布前端轨迹点

    STUCK_SECONDS = 4.5          # 持续按 W 且真实位移 < 2.5m 超过 4.5s -> 真卡墙，触发重锚
    STUCK_MIN_M = 2.5
    LOST_FIX_SECONDS = 6.5       # 连续 6.5s 无有效定位 -> 触发大地图重锚
    MAX_REANCHORS = 5

    SHARP_TURN_DEG = 72.0        # 镜头与目标夹角 >72° 时先松 W 快速把镜头转到位，<=72° 持 W 连续过弯
    YAW_DEADBAND_DEG = 3.5       # 直飞稳态 3.5° 内零鼠标微动，彻底消除镜头来回抖动
    YAW_KP = 0.38                # 柔和阻尼增益，避免过冲摆头
    YAW_KD = 0.04
    YAW_MAX_PX = 150             # 单拍最大转向像素

    def __init__(self, task, controller, route, origin, error, *, start_counter=0,
                 localizer=None, arrow_reader=None, sleep_fn=time.sleep, clock=time.perf_counter):
        self.task = task
        self.controller = controller
        self.route = list(route or [])
        self.origin = origin
        self.error = float(error or 10.0)
        self.start_counter = start_counter
        self._sleep = sleep_fn
        self._clock = clock

        self.units = float(getattr(task, "_patrol_units", 3.2768) or 3.2768)
        self.cfg = getattr(task, "config", None) or {}
        ctrl = getattr(task, "_patrol_control_settings", None) or task._patrol_control_config()
        self.ppd = float(ctrl.get("pixels_per_degree", 15.0) or 15.0)
        self.invert_mouse = bool(ctrl.get("invert_mouse_x", False))

        # 键位（与现有飞行配置一致）
        flight = getattr(task, "_flight", None)
        self.fwd_key = getattr(flight, "forward_key", "W") or "W"
        self.ascend_key = getattr(flight, "ascend_key", "space") or "space"
        self.descend_key = getattr(flight, "descend_key", "ctrl") or "ctrl"

        # 航速先验（地图单位/秒）
        spd_u = float(getattr(task, "_patrol_speed_units", 0.0) or 0.0)
        if not (20.0 <= spd_u <= 1200.0):
            spd_u = float(self.cfg.get("飞行速度(单位)", 900.0) or 900.0) / 30.0 * self.units
        self.speed_u = max(30.0, min(200.0, spd_u))

        # 状态估计（位置 Alpha-Beta + 镜头角/角色箭头分离）
        p0 = origin.position
        self.x = float(p0.x)
        self.y = float(p0.y)
        self.vx = 0.0
        self.vy = 0.0
        init_h = wrap360(float(getattr(controller, "heading", 0.0) or 0.0))
        self.char_heading = init_h
        self.camera_heading = init_h
        self.last_yaw_at = 0.0
        self.w_started_at = 0.0

        now = self._clock()
        self.last_t = now
        self.last_fix_at = now
        self.last_fix_submit = 0.0
        self.last_disc_submit = 0.0
        self.last_trace_pub = 0.0

        # 控制状态
        self.holding_w = False
        self.vertical_key: str | None = None
        self.vertical_end_at: float = 0.0
        self.prev_err_deg: float | None = None
        self.cte_ema: float = 0.0
        self.reanchors = 0
        self.neg_guard_streak = 0
        self.progress_x = self.x
        self.progress_y = self.y
        self.progress_at = now
        self._logged_errors: set[str] = set()

        # 异步工作器 + 统一 Phase-F 定位器 + 箭头 CNN
        self.fix_worker = LatestWorker("v2_fix")
        self.disc_worker = LatestWorker("v2_disc")
        self.localizer = localizer if localizer is not None else self._build_localizer()
        self.arrow_reader = arrow_reader if arrow_reader is not None else ArrowReader(cnn_enabled=True)

    def _log_once(self, tag: str, msg: str) -> None:
        if tag not in self._logged_errors:
            self._logged_errors.add(tag)
            self.task.log_info(f"[V2飞控] {msg}")

    # ── 底层组件构建（使用已验证的真实签名） ──

    def _build_localizer(self):
        """统一构建 Phase-F（+ SIFT + 频谱三层兜底）定位器。"""
        task = self.task
        matcher = getattr(task, "_minimap_matcher", None)
        if matcher is None:
            self._log_once("no_matcher", "当前未加载小地图走廊匹配器，将仅用航位推算+大地图重锚")
            return None
        try:
            corridor = CorridorImage.from_matcher(matcher)
            mask_on = bool(getattr(task, "_patrol_mask_snapshot", True))
            return PhaseCorrelateLocalizer(corridor, icon_mask_enabled=mask_on)
        except Exception as exc:
            self._log_once("loc_init", f"Phase-F 定位器构建失败（{type(exc).__name__}: {exc}）")
            return None

    # ── 黄金法则：Fire-and-Forget 键鼠下发（绝不因返回值阻断任务） ──

    def _alive(self) -> bool:
        t = self.task
        if not getattr(t, "enabled", True):
            return False
        ex = getattr(t, "executor", None)
        if ex is not None and (getattr(ex, "paused", False) or getattr(ex, "exiting", False)):
            return False
        return True

    def _key_down(self, key: str) -> None:
        try:
            self.task.send_key_down(key, activate=False)
        except Exception as exc:
            self._log_once(f"kd_{key}", f"按键按下异常({key}): {exc}")

    def _key_up(self, key: str) -> None:
        try:
            self.task.send_key_up(key)
        except Exception as exc:
            self._log_once(f"ku_{key}", f"按键松开异常({key}): {exc}")

    def _set_w(self, hold: bool, now: float) -> None:
        if hold and not self.holding_w:
            self._key_down(self.fwd_key)
            self.holding_w = True
            self.w_started_at = now
        elif (not hold) and self.holding_w:
            self._key_up(self.fwd_key)
            self.holding_w = False

    def _stop_vertical(self) -> None:
        if self.vertical_key is not None:
            self._key_up(self.vertical_key)
            self.vertical_key = None
            self.vertical_end_at = 0.0

    def _start_vertical(self, seconds: float, now: float) -> None:
        if abs(seconds) < 0.08:
            return
        self._stop_vertical()
        key = self.ascend_key if seconds > 0 else self.descend_key
        self._key_down(key)
        self.vertical_key = key
        self.vertical_end_at = now + abs(seconds)

    def _release_all(self) -> None:
        self._stop_vertical()
        self._set_w(False, self._clock())
        try:
            fl = getattr(self.task, "_flight", None)
            if fl is not None:
                fl.release_all()
        except Exception:
            pass

    def _yaw_deg(self, delta_ccw_deg: float, now: float) -> float:
        """转向 delta_ccw_deg（正=左转/逆时针，负=右转/顺时针），立即更新 camera_heading。"""
        raw_dx = -float(delta_ccw_deg) * self.ppd
        if self.invert_mouse:
            raw_dx = -raw_dx
        dx = int(round(max(-self.YAW_MAX_PX, min(self.YAW_MAX_PX, raw_dx))))
        if dx == 0:
            return 0.0
        try:
            self.task.active_and_send_mouse_delta(dx=dx, dy=0, activate=False, delay=0.0, steps=1)
        except Exception as exc:
            self._log_once("yaw", f"鼠标转向异常: {exc}")
        # 无论返回如何，按已发出的像素同步更新镜头角，避免悬停时箭头不动导致无限转圈
        eff_dx = -dx if self.invert_mouse else dx
        actual_ccw = -float(eff_dx) / max(1.0, self.ppd)
        self.camera_heading = wrap360(self.camera_heading + actual_ccw)
        if abs(actual_ccw) >= 2.0:
            self.last_yaw_at = now
        return actual_ccw

    # ── C# 原生 30us 内联守卫优先 ──

    def _check_guard(self, frame) -> tuple[bool, bool]:
        """返回 (in_world_fg, airborne)。优先读 C# 共享内存 30us 守卫位，无阻塞。"""
        cap = getattr(self.task, "capture_method", None)
        wgc = getattr(cap, "_wgc", None) if cap is not None else None
        if wgc is not None and hasattr(wgc, "read_inline_guard"):
            g = wgc.read_inline_guard()
            if g is not None and g.get("valid"):
                fg = bool(g.get("foreground", True))
                not_ld = bool(g.get("not_loading", True))
                airborne = bool(g.get("airborne", False))
                return (fg and not_ld), airborne
        try:
            scr = self.task._diagnostic_screen(frame)
            if scr != "world":
                return False, False
            air = detect_flight_pixels(frame).status == "airborne"
            return True, air
        except Exception:
            return True, True

    # ── 异步定位 & 异步发现 ──

    def _fix_job(self, frame, stamp: float, prior: tuple[float, float], radius_u: float):
        if self.localizer is None:
            return None
        try:
            return self.localizer.locate(frame, stamp, prior=prior, search_radius=radius_u)
        except Exception as exc:
            self._log_once("fix_job", f"Phase-F 定位单帧异常: {type(exc).__name__}: {exc}")
            return None

    def _disc_job(self, frame, stamp: float, pose: tuple[float, float], airborne: bool):
        t = self.task
        try:
            t._patrol_last_world_frame = frame
            t._patrol_last_world_stamp = stamp
            if hasattr(t, "_special_capture"):
                t._special_capture(frame, pose=pose, pose_error=6.0, pose_verified=False, frame_stamp=stamp)
            if hasattr(t, "_publish_hud"):
                t._publish_hud(frame, airborne=airborne, captured_at=stamp)
        except Exception:
            pass
        return None

    def _consume_fix(self, now: float) -> None:
        fix = self.fix_worker.take()
        if fix is None or not getattr(fix, "accepted", False) or fix.position is None:
            return
        fx, fy = float(fix.position[0]), float(fix.position[1])
        if not (math.isfinite(fx) and math.isfinite(fy)):
            return
        jump_m = math.hypot(fx - self.x, fy - self.y) / self.units
        if jump_m > 45.0 and (now - self.last_fix_at) < 2.0:
            return
        dt_f = max(0.04, now - self.last_fix_at)
        rx = fx - self.x
        ry = fy - self.y
        self.x += 0.80 * rx
        self.y += 0.80 * ry
        self.vx += (0.22 / dt_f) * rx
        self.vy += (0.22 / dt_f) * ry
        spd = math.hypot(self.vx, self.vy)
        if spd > self.speed_u * 1.6:
            s = (self.speed_u * 1.6) / spd
            self.vx *= s
            self.vy *= s
        self.last_fix_at = now
        self.error = min(12.0, max(2.0, float(getattr(fix, "sigma", 6.0) or 6.0)))

    def _predict_pose(self, now: float) -> None:
        dt = max(0.0, min(0.25, now - self.last_t))
        self.last_t = now
        if self.holding_w:
            ux, uy = unit(self.char_heading)
            self.vx = 0.65 * self.vx + 0.35 * (ux * self.speed_u)
            self.vy = 0.65 * self.vy + 0.35 * (uy * self.speed_u)
            self.x += self.vx * dt
            self.y += self.vy * dt
        else:
            self.vx *= 0.5
            self.vy *= 0.5

    # ── 航点动作与几何判定 ──

    @staticmethod
    def _extract_vertical_seconds(entry: dict) -> float:
        total = 0.0
        for act in (entry.get("actions") or []):
            if not isinstance(act, dict):
                continue
            k = str(act.get("kind", "")).lower()
            s = float(act.get("seconds", 0.0) or 0.0)
            if k == "ascend" and s > 0:
                total += s
            elif k == "descend" and s > 0:
                total -= s
        if abs(total) < 0.01:
            leg = float(entry.get("altitude_seconds", 0.0) or 0.0)
            if abs(leg) >= 0.01:
                total = leg
        return total

    @staticmethod
    def _has_action(entry: dict, kind: str) -> bool:
        return any(
            isinstance(a, dict) and str(a.get("kind", "")).lower() == kind
            for a in (entry.get("actions") or [])
        )

    def _guidance_bearing(self, cursor: int) -> tuple[float, float]:
        """高精度 Stanley 中线贴合 + 弯前提前入弯（Corner Lead-in）：
        - 直线巡航：用低通平滑后的 cte_ema 柔和回线（|cte_ema|<0.8m 不掰镜头），彻底消除镜头来回抖；
        - 弯前提前入弯：若当前航点处存在 >=25° 折弯且非必达/终点，按转弯角和航速提前切入下一航段方向，
          消灭高速过弯时冲出 20~30m 的外甩小突出。
        返回 (target_bearing_deg, abs_cte_m)。
        """
        wp = self.route[cursor]
        tx, ty = float(wp["x"]), float(wp["y"])
        dist_m = math.hypot(tx - self.x, ty - self.y) / self.units
        speed_m = max(12.0, self.speed_u / self.units)
        direct_brg = bearing(tx - self.x, ty - self.y)

        cte_m = 0.0
        seg_brg = direct_brg
        if cursor > 0:
            prev = self.route[cursor - 1]
            px, py = float(prev["x"]), float(prev["y"])
            sx, sy = tx - px, ty - py
            slen = math.hypot(sx, sy)
            if slen > 1e-3:
                ux, uy = sx / slen, sy / slen
                cte_m = ((self.x - px) * (-uy) + (self.y - py) * ux) / self.units
                seg_brg = bearing(sx, sy)

        # 低通平滑横向偏差，过滤单帧定位抖动（防止镜头左右来回摆）
        self.cte_ema = 0.35 * cte_m + 0.65 * self.cte_ema

        # 弯前提前入弯（Corner Lead-in）：距航点进入提前量区间时，平滑将目标朝向过渡到下一航段
        if (cursor + 1 < len(self.route)
                and not (wp.get("must_reach") or wp.get("ground_arrival") or self._has_action(wp, "land"))):
            nxt = self.route[cursor + 1]
            nx, ny = float(nxt["x"]), float(nxt["y"])
            nsx, nsy = nx - tx, ny - ty
            if math.hypot(nsx, nsy) > 1e-3:
                nxt_brg = bearing(nsx, nsy)
                turn_deg = abs(angle_diff(nxt_brg, seg_brg))
                if turn_deg >= 25.0:
                    lead_m = min(14.0, max(5.0, (turn_deg / 90.0) * speed_m * 0.35))
                    if dist_m <= lead_m:
                        blend = max(0.0, min(0.75, (1.0 - dist_m / lead_m) * 0.85))
                        blended = wrap360(seg_brg + blend * angle_diff(nxt_brg, seg_brg))
                        return blended, abs(cte_m)

        if cursor > 0 and dist_m > 12.0:
            # 0.8m 内柔和死区，不因微小定位噪点频繁微调镜头
            eff_cte = 0.0 if abs(self.cte_ema) < 0.8 else (self.cte_ema - math.copysign(0.8, self.cte_ema))
            corr_deg = max(-35.0, min(35.0, -math.degrees(math.atan2(0.85 * eff_cte, speed_m))))
            return wrap360(seg_brg + corr_deg), abs(cte_m)
        return direct_brg, abs(cte_m)

    def _waypoint_passed(self, cursor: int) -> bool:
        wp = self.route[cursor]
        tx, ty = float(wp["x"]), float(wp["y"])
        dist_m = math.hypot(tx - self.x, ty - self.y) / self.units
        is_final = (cursor == len(self.route) - 1)
        arr_m = 4.0 if (is_final or wp.get("must_reach")) else 5.5
        if dist_m <= arr_m:
            return True
        if (not is_final) and (not wp.get("must_reach")) and cursor > 0 and dist_m <= 13.0:
            prev = self.route[cursor - 1]
            sx = tx - float(prev["x"])
            sy = ty - float(prev["y"])
            slen = math.hypot(sx, sy)
            if slen > 1e-3:
                along = ((self.x - tx) * sx + (self.y - ty) * sy) / slen
                if along >= -2.0 * self.units:
                    return True
        return False

    def _reanchor_bigmap(self, reason: str) -> None:
        self._release_all()
        self.reanchors += 1
        if self.reanchors > self.MAX_REANCHORS:
            raise NavigationError(f"[V2飞控] 本航线重锚超过上限（{reason}）；安全停止")
        self.task.log_info(f"[V2飞控] 大地图重锚（{reason}，第 {self.reanchors}/{self.MAX_REANCHORS} 次）")
        obs = self.task._patrol_observe_with_retry(f"v2_anchor_{self.reanchors}", attempts=2, leave_map_open=False)
        if obs is None or obs[0] is None:
            raise NavigationError(f"[V2飞控] 大地图重锚失败（{reason}）")
        m, err = obs[0], float(obs[1] or 8.0)
        self.x, self.y = float(m.position.x), float(m.position.y)
        self.vx = self.vy = 0.0
        self.error = err
        now = self._clock()
        self.last_t = self.last_fix_at = self.progress_at = now
        self.progress_x, self.progress_y = self.x, self.y

    # ── 主执行闭环 ──

    def run(self):
        task = self.task
        if not self.route:
            return dict(status="complete", pulses=self.start_counter, passed=[], waypoints=0)

        task.log_info(f"[V2飞控] 极简统一飞控启动：共 {len(self.route)} 个航点，定位=Phase-F+SIFT+频谱，C#内联守卫就绪")
        passed: list[str] = []
        cte_samples: list[float] = []

        # 起点（航点 0）起飞与初始升降预处理
        wp0 = self.route[0]
        passed.append(str(wp0.get("point_id") or wp0.get("id") or "wp0"))
        if self._has_action(wp0, "takeoff"):
            f0 = task.next_frame()
            _, already_air = self._check_guard(f0) if f0 is not None else (True, False)
            if not already_air and hasattr(task, "_patrol_takeoff"):
                try:
                    task._patrol_takeoff(ascent=0.0)
                except Exception as exc:
                    self._log_once("takeoff0", f"起点起飞调用异常: {exc}")
        pending_vert_s = self._extract_vertical_seconds(wp0)
        cursor = 1

        try:
            while cursor < len(self.route):
                if not self._alive():
                    raise NavigationError("任务已停止/暂停")
                if hasattr(task, "_patrol_budget"):
                    task._patrol_budget()

                wp = self.route[cursor]
                # 陆行航段无缝委托给已修稳的陆行闭环
                if bool(wp.get("ground_arrival")):
                    self._release_all()
                    cur_m = Measurement(Point(self.x, self.y), self._clock(), f"v2-{uuid4().hex}",
                                        self.origin.context, False, source="dead_reckoning")
                    cur_m, self.error = task._patrol_walk_leg(
                        self.controller, None, self.route, cursor, cur_m, self.error,
                        keep_moving_on_exit=(cursor + 1 < len(self.route) and bool(self.route[cursor + 1].get("ground_arrival"))),
                    )
                    self.x, self.y = float(cur_m.position.x), float(cur_m.position.y)
                    now_g = self._clock()
                    self.last_t = self.last_fix_at = self.progress_at = now_g
                    self.progress_x, self.progress_y = self.x, self.y
                    passed.append(str(wp.get("point_id") or wp.get("id") or f"wp{cursor}"))
                    cursor += 1
                    continue

                now = self._clock()
                frame = task.next_frame()
                if frame is None:
                    self._sleep(0.02)
                    continue
                meta = task.metadata_for_frame(frame) if hasattr(task, "metadata_for_frame") else None
                stamp = float(meta.timestamp) if (meta is not None and getattr(meta, "timestamp", None) is not None) else now

                # 1. C# 30us 内联守卫（仅连续 4 帧真离开世界/失焦才中止，零误杀）
                in_world, airborne = self._check_guard(frame)
                if not in_world:
                    self.neg_guard_streak += 1
                    if self.neg_guard_streak >= 4:
                        self._release_all()
                        raise NavigationError("[V2飞控] 连续 4 帧未在游戏世界前台画面；安全停止")
                    self._sleep(self.TICK_SECONDS)
                    continue
                self.neg_guard_streak = 0

                # 2. 消费异步定位 + 航位推算 + 真实小地图箭头读数
                self._consume_fix(now)
                self._predict_pose(now)
                try:
                    ar = self.arrow_reader.read_frame(frame)
                    if ar is not None and getattr(ar, "accepted", False) and ar.heading is not None:
                        self.char_heading = wrap360(float(ar.heading))
                        self.controller.heading = self.char_heading
                        # 仅在持 W 直飞稳态且偏差 >=4° 时缓慢回正 camera_heading，彻底过滤 3° 箭头量化抖动
                        if self.holding_w and (now - self.w_started_at) >= 0.45 and (now - self.last_yaw_at) >= 0.45:
                            diff_cc = angle_diff(self.char_heading, self.camera_heading)
                            if abs(diff_cc) >= 4.0:
                                self.camera_heading = wrap360(self.camera_heading + 0.08 * diff_cc)
                except Exception as exc:
                    self._log_once("arrow_read", f"箭头读数异常: {type(exc).__name__}: {exc}")

                # 3. 派发下一轮异步 Phase-F 定位 & 异步发现
                if self.localizer is not None and (now - self.last_fix_submit) >= self.FIX_INTERVAL_S and self.fix_worker.idle:
                    self.last_fix_submit = now
                    rad_u = min(120.0 * self.units, max(38.0 * self.units, self.error * 4.0))
                    self.fix_worker.submit(self._fix_job, frame.copy(), stamp, (self.x, self.y), rad_u)
                if (now - self.last_disc_submit) >= self.DISCOVERY_INTERVAL_S and self.disc_worker.idle:
                    self.last_disc_submit = now
                    self.disc_worker.submit(self._disc_job, frame.copy(), stamp, (self.x, self.y), airborne)
                self.disc_worker.take()

                # 4. 定期上报前端轨迹（~5Hz）
                if (now - self.last_trace_pub) >= self.TRACE_INTERVAL_S:
                    self.last_trace_pub = now
                    if hasattr(task, "_patrol_trace"):
                        task._patrol_trace(Point(self.x, self.y), self.error, "estimated", label="v2", captured_at=now)

                # 5. 非阻塞平滑升降计时释放
                if self.vertical_key is not None and now >= self.vertical_end_at:
                    self._stop_vertical()

                # 6. 航点到达判定
                if self._waypoint_passed(cursor):
                    passed.append(str(wp.get("point_id") or wp.get("id") or f"wp{cursor}"))
                    task.log_info(f"[V2飞控] 通过航点 {cursor + 1}/{len(self.route)}")
                    if self._has_action(wp, "land"):
                        self._release_all()
                        if hasattr(task, "_patrol_ensure_grounded"):
                            try:
                                task._patrol_ensure_grounded(f"v2_land_{cursor}")
                            except Exception:
                                pass
                    elif self._has_action(wp, "takeoff"):
                        self._release_all()
                        if hasattr(task, "_patrol_takeoff"):
                            try:
                                task._patrol_takeoff(ascent=0.0)
                            except Exception:
                                pass
                    vert_next = self._extract_vertical_seconds(wp)
                    if abs(vert_next) >= 0.08:
                        pending_vert_s = vert_next
                    cursor += 1
                    self.progress_x, self.progress_y, self.progress_at = self.x, self.y, now
                    continue

                # 7. 真卡死 / 真失锁检测 -> 仅在必要时开大地图重锚
                moved_m = math.hypot(self.x - self.progress_x, self.y - self.progress_y) / self.units
                if moved_m >= self.STUCK_MIN_M:
                    self.progress_x, self.progress_y, self.progress_at = self.x, self.y, now
                elif self.holding_w and (now - self.progress_at) >= self.STUCK_SECONDS:
                    self._reanchor_bigmap("疑似撞障位置无进展")
                    continue
                if self.localizer is not None and (now - self.last_fix_at) >= self.LOST_FIX_SECONDS:
                    self._reanchor_bigmap("连续定位缺失")
                    continue

                # 8. Pure Pursuit + Stanley 横向纠偏 + 平滑 PD 镜头转向
                tgt_brg, abs_cte_m = self._guidance_bearing(cursor)
                if self.holding_w:
                    cte_samples.append(abs_cte_m)
                cam_err = angle_diff(tgt_brg, self.camera_heading)
                abs_err = abs(cam_err)

                if abs_err > self.SHARP_TURN_DEG:
                    # 先松 W，2~4 拍把镜头对准目标方向，随后立刻按 W 走
                    self._set_w(False, now)
                    self._yaw_deg(cam_err * 0.75, now)
                else:
                    self._set_w(True, now)
                    if abs_err > self.YAW_DEADBAND_DEG:
                        d_err = (cam_err - self.prev_err_deg) if self.prev_err_deg is not None else 0.0
                        cmd_deg = cam_err * self.YAW_KP + d_err * self.YAW_KD
                        self._yaw_deg(cmd_deg, now)
                    # 镜头基本对准后，无缝叠加边飞边升降
                    if abs(pending_vert_s) >= 0.08 and self.vertical_key is None and abs_err <= 40.0:
                        self._start_vertical(pending_vert_s, now)
                        pending_vert_s = 0.0
                self.prev_err_deg = cam_err

                self._sleep(self.TICK_SECONDS)

            # 终点收尾（严格返回与 follow_autopilot_route 同结构的 dict）
            self._release_all()
            if cte_samples:
                avg_cte = sum(cte_samples) / len(cte_samples)
                max_cte = max(cte_samples)
                task.log_info(f"[V2飞控] 航线完成：平均偏航 {avg_cte:.2f}m，最大偏航 {max_cte:.2f}m，重锚 {self.reanchors} 次")
            return dict(
                status="complete",
                pulses=self.start_counter,
                passed=passed,
                waypoints=len(self.route),
            )
        finally:
            self._release_all()
            self.fix_worker.stop(timeout=1.5)
            self.disc_worker.stop(timeout=1.5)


def follow_clean_v2_route(task, controller, learning, route, origin, error, *, start_counter=0):
    """极简统一飞控 V2 入口（与 follow_aa_route / follow_autopilot_route 完全同签名）。"""
    if learning is not None and hasattr(learning, "reset"):
        learning.reset()
    return CleanAutopilotV2(task, controller, route, origin, error, start_counter=start_counter).run()


__all__ = ["CleanAutopilotV2", "follow_clean_v2_route"]
