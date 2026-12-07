import type { Discovery } from './types'

export function isValidXY(v: unknown): v is [number, number] {
  return Array.isArray(v) && v.length === 2 && v.every((n) => typeof n === 'number' && Number.isFinite(n))
}

/**
 * 2D 地图 / 3D 地形 / 发现面板共用的统一发现解析器，避免三端对坐标、确认态、区域合并口径打架。
 */
export function resolveDiscoveryDisplay(item: Discovery) {
  const isUnknownFlash = (item as { classification?: string }).classification === 'unknown_flashing'
  const isRegionMerged = !isUnknownFlash && Boolean(item.region_merged)
  const regionSiteCount = Number(item.region_site_count ?? 0)
  const isLocated =
    isValidXY(item.position) &&
    (item.discovery_state === 'located' || item.position_allowed === true || isRegionMerged)
  const fallbackPos: [number, number] | null =
    (isValidXY(item.position) ? item.position : null) ??
    (isValidXY(item.estimated_position) ? item.estimated_position : null) ??
    (isValidXY(item.player_pose) ? item.player_pose : null) ??
    (isValidXY(item.estimated_player_pose) ? item.estimated_player_pose : null)
  const pos = isLocated && isValidXY(item.position) ? item.position : fallbackPos
  const isSuspected =
    !isUnknownFlash &&
    !isRegionMerged &&
    (!isLocated || Boolean(item.suspected) || Boolean((item as { boss_suspect?: unknown }).boss_suspect))
  const isResolved = Boolean(pos && (isLocated || isRegionMerged) && !isSuspected)
  return {
    pos,
    isLocated,
    isSuspected,
    isRegionMerged,
    regionSiteCount,
    isUnknownFlash,
    isResolved,
  }
}

/** 北向顺时针方位角 (0°=N, 90°=E) -> 世界数学角 (0°=E, 90°=N) */
export function bearingNorthCwToWorldDeg(bearingDeg: number): number {
  return (90 - bearingDeg + 360) % 360
}

/** 兼容 bearing_track 中历史 pose 与 player_pose 两种键名 */
export function getBearingTrackPose(entry: { pose?: unknown; player_pose?: unknown }): [number, number] | null {
  if (isValidXY(entry.pose)) return entry.pose
  if (isValidXY(entry.player_pose)) return entry.player_pose
  return null
}

/** 统一计算电子围栏与 60% 同心巡逻环线及 6 等分环点（与后端 farm_route_runner 严格一致） */
export function computeFenceRing(cx: number, cy: number, fenceRadiusM: number, upm: number) {
  const fenceRadiusU = fenceRadiusM * upm
  const ringRadiusU = Math.max(4.5, fenceRadiusM * 0.6) * upm
  const ringPoints = [0, 60, 120, 180, 240, 300].map((deg) => {
    const rad = (deg * Math.PI) / 180
    return { deg, x: cx + ringRadiusU * Math.cos(rad), y: cy + ringRadiusU * Math.sin(rad) }
  })
  return { fenceRadiusU, ringRadiusU, ringPoints }
}
