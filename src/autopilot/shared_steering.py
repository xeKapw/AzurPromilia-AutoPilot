"""巡航、刷闪、录制共用的鼠标转向灵敏度（PPD）与定位后端判定底座。"""
from __future__ import annotations

import json
from pathlib import Path

LINEAR_MAX_YAW_PIXELS = 200
PPD_MIN = 4.0
PPD_MAX = 45.0
ACTIVE_LOCALIZER_BACKENDS = ("sift", "sift_b", "phase_f", "direct_d", "spectral_e")


def is_real_fix_source(source: object) -> bool:
    """判断定位帧是否来自真实视觉匹配（排除纯里程/推算点）。"""
    return source not in (None, "", "estimated", "dead_reckoning")


def resolve_learned_ppd_path(task) -> Path | None:
    root = getattr(task, "storage_root", None)
    if not root:
        return None
    return Path(root) / "special_kibo_outputs" / "learned_ppd.json"


def load_effective_ppd(task, raw_cfg_ppd: float) -> float:
    """统一读取本机自适应学习到的镜头灵敏度（像素/度）；若用户改过基础配置则尊重手动值。"""
    raw = float(raw_cfg_ppd or 15.0)
    mem = getattr(task, "_patrol_learned_ppd", None)
    if isinstance(mem, dict):
        base = mem.get("base_config_ppd")
        val = mem.get("ppd")
        if (isinstance(val, (int, float)) and PPD_MIN <= float(val) <= PPD_MAX
                and (base is None or abs(float(base) - raw) < 0.05)):
            return float(val)
    p = resolve_learned_ppd_path(task)
    if p is not None and p.is_file():
        try:
            data = json.loads(p.read_text(encoding="utf-8"))
            base = data.get("base_config_ppd")
            val = data.get("ppd")
            if (isinstance(val, (int, float)) and PPD_MIN <= float(val) <= PPD_MAX
                    and (base is None or abs(float(base) - raw) < 0.05)):
                try:
                    task._patrol_learned_ppd = data
                except Exception:
                    pass
                return float(val)
        except Exception:
            pass
    return raw


def compute_linear_turn_dx(
    cur_heading_deg: float,
    target_deg: float,
    px_per_deg: float,
    *,
    deadband_deg: float = 8.0,
    max_pixels: int = LINEAR_MAX_YAW_PIXELS,
) -> tuple[int, float]:
    """在线性区限幅内计算鼠标水平位移 dx 与推算后的新朝向（东=0°, 北=90°）。"""
    delta = (target_deg - cur_heading_deg + 180.0) % 360.0 - 180.0
    if abs(delta) < deadband_deg:
        return 0, cur_heading_deg
    ppd = max(1.0, float(px_per_deg))
    cap = float(max(1, int(max_pixels)))
    dx = int(round(max(-cap, min(cap, -delta * ppd))))
    if dx == 0:
        return 0, cur_heading_deg
    return dx, (cur_heading_deg - dx / ppd) % 360.0
