"""从追踪目标的 3D 直线距离反解玩家 Z 高度。

几何：锚点 ``(x0, y0, z0)``、玩家 ``(x, y)``、屏幕追踪距离 ``d``（米，整数显示），
水平距离 ``r = hypot(x-x0, y-y0)``；垂直差 ``A = sqrt(d**2 - r**2)``；
玩家 ``Z = z0 ± A``。符号由 ``prev_z`` 连续性决定，无 ``prev_z`` 时默认取 ``+``
（玩家在锚点上方）。

坐标是地图单位、高度是米：``meters_per_unit`` 为 1 地图单位对应的米数，必须传
``1.0 / 地图的 units_per_meter``（后者见 ``src/map/terrain.py`` 的
``resolve_map_units_per_meter``）。如 felis 的 units_per_meter = 3.2768，则
``meters_per_unit = 1.0 / 3.2768``；误传 3.2768 会把水平半径放大 3.28 倍。
距离标签只显示整数米，故各 σ 默认取 0.5 米的量化最坏值。数据只进不出，本模块
不发输入、不依赖画面。
"""

from __future__ import annotations

import math
from dataclasses import dataclass


@dataclass(frozen=True)
class ZObservation:
    """一次 Z 反解结果。

    ``z``：玩家 Z；``sigma``：1σ 估计（米）；``anchor_key``：调用方锚点标识，原样带回。
    """

    z: float
    sigma: float
    anchor_key: str = ""


def solve_player_z(
    anchor_xyz: tuple[float, float, float],
    player_xy: tuple[float, float],
    distance_m: float,
    *,
    prev_z: float | None = None,
    prev_sigma: float | None = None,
    meters_per_unit: float = 1.0,
    min_vertical_m: float = 15.0,
    max_distance_m: float = 250.0,
    max_r_over_d: float = 0.995,
    max_jump_m: float = 25.0,
    sigma_d_m: float = 0.5,
    sigma_r_m: float = 0.5,
    sigma_z0_m: float = 0.5,
    anchor_key: str = "",
) -> ZObservation | None:
    """由已知锚点、玩家 XY 与 3D 直线距离解出玩家 Z；病态或离群返回 ``None``。

    丢弃条件：非有限输入；``distance_m`` 不在 [1, max_distance_m]；
    ``r_m`` 超过 ``max_r_over_d * distance_m``（A≈0，误差被放大）；
    ``A < min_vertical_m``；有 ``prev_z`` 时选中分支跳变超过 ``max_jump_m``；
    ``prev_sigma`` 有限且 ``A < 2 * prev_sigma``（先验太不确定时 ±A 两个分支
    都落在先验误差内，符号不可判定）。
    """
    x0, y0, z0 = anchor_xyz
    x, y = player_xy
    if not all(math.isfinite(v) for v in (
        x0, y0, z0, x, y, distance_m, meters_per_unit, min_vertical_m,
        max_distance_m, max_r_over_d, max_jump_m, sigma_d_m, sigma_r_m, sigma_z0_m,
    )):
        return None
    if prev_z is not None and not math.isfinite(prev_z):
        return None
    # 非数值（Mock/None）或非有限 σ 视为未知先验，不做符号歧义门控。
    if isinstance(prev_sigma, bool) or not isinstance(prev_sigma, (int, float)):
        prev_sigma = None
    elif not math.isfinite(prev_sigma):
        prev_sigma = None
    if meters_per_unit <= 0.0 or distance_m < 1.0 or distance_m > max_distance_m:
        return None
    r_m = math.hypot(x - x0, y - y0) * meters_per_unit
    if r_m > max_r_over_d * distance_m:
        return None
    vertical_m = math.sqrt(max(0.0, distance_m * distance_m - r_m * r_m))
    if vertical_m <= 0.0 or vertical_m < min_vertical_m:
        return None
    if prev_sigma is not None and vertical_m < 2.0 * prev_sigma:
        # 先验 σ 大于半个垂直差时，±A 两个分支都在先验误差内，符号不可靠。
        return None
    if prev_z is None:
        z = z0 + vertical_m
    else:
        # 平局时取 +A 分支（玩家在锚点上方）。
        z = min((z0 + vertical_m, z0 - vertical_m), key=lambda candidate: abs(candidate - prev_z))
        if abs(z - prev_z) > max_jump_m:
            return None
    sigma = math.sqrt(
        (distance_m / vertical_m * sigma_d_m) ** 2
        + (r_m / vertical_m * sigma_r_m) ** 2
        + sigma_z0_m ** 2
    )
    return ZObservation(z=z, sigma=sigma, anchor_key=anchor_key)