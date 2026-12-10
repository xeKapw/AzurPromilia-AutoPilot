import { isFresh } from '@/features/map/data'
import { getBearingTrackPose, isValidXY } from '@/lib/discovery-utils'
import { isSuspectedDiscovery } from './discovery-entries'
import { discoveryKey, type EvidenceTarget } from './evidence'

export const layerNames = { special: '特殊奇波', egg: '奇波蛋', suspected: '疑似' }
export type GameMapLayer = keyof typeof layerNames
export type Projection = [number, number, number, number, number, number]

export function gameMapMarkers(entries: EvidenceTarget[], mapId: string, projection: Projection,
  reviews: Record<string, { status: string }>, cycle: number) {
  const [a, b, c, d, e, f] = projection
  return entries.flatMap(({ item, kind, excluded }) => {
    const key = discoveryKey(kind, item)
    if (excluded || item.map_id !== mapId || item.dismissed || item.vanished || !isFresh(item, cycle)
        || reviews[key]?.status === 'false_positive' || reviews[key]?.status === 'captured') return []
    const layer: GameMapLayer = isSuspectedDiscovery(item) ? 'suspected' : kind === 'eggs' ? 'egg' : 'special'
    const track = item.bearing_track?.at(-1)
    const bearing = item.bearing_deg ?? track?.bearing_deg
    const target = isValidXY(item.position) ? item.position : isValidXY(item.estimated_position) ? item.estimated_position : null
    const origin = track && getBearingTrackPose(track) || (isValidXY(item.player_pose) ? item.player_pose : null)
      || (isValidXY(item.estimated_player_pose) ? item.estimated_player_pose : null)
    const directionOnly = !target && layer === 'suspected' && typeof bearing === 'number' && Number.isFinite(bearing)
    const pos = target ?? (directionOnly ? origin : null)
    if (!pos) return []
    const x = a * pos[0] + b * pos[1] + c
    const y = d * pos[0] + e * pos[1] + f
    if (!Number.isFinite(x) || !Number.isFinite(y) || x <= 0 || y <= 0 || x >= 1 || y >= 1) return []
    return [{ key, x, y, layer, label: layerNames[layer] + (directionOnly ? ' · 观测点，方向 ' + Math.round(bearing!) + '°' : '')
      + ' · ' + (item.id ?? item.ref), bearing: directionOnly ? bearing : null }]
  })
}
