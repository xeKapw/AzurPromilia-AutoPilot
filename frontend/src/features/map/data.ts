import type {
  Discovery,
  MapGeometry,
  MapPointDetails,
  RouteStore,
  WorldPoint,
  Snapshot,
  TrajectoryPoint,
} from '@/lib/types'

import { cycleStart } from '@/lib/refresh-cycle'
export { cycleStart }
export const isFresh = (d: Discovery, cycle = cycleStart()) =>
  typeof d.cycle_start === 'number' && d.cycle_start === cycle
export const located = (d: Discovery): d is Discovery & { position: [number, number] } =>
  d.position_allowed && Array.isArray(d.position) && d.position.length === 2 && d.position.every(Number.isFinite)

/** 仅连接连续的估计点；实测点独立，不能跨传送、失效坐标或证据类型连线。 */
export function trajectorySegments(points: TrajectoryPoint[]) {
  const groups: TrajectoryPoint[][] = []
  let current: TrajectoryPoint[] | null = null
  for (const point of points) {
    if (!Number.isFinite(point.x) || !Number.isFinite(point.y)) {
      current = null
      continue
    }
    if (
      !current ||
      point.kind === 'verified' ||
      current[0].kind !== point.kind ||
      current[0].segment_id !== point.segment_id
    ) {
      current = []
      groups.push(current)
    }
    current.push(point)
  }
  return groups
}

/** 引擎角度东=0、北=90；CSS 向上的三角形采用顺时针旋转。 */
export const headingRotation = (heading: number) => (((90 - heading) % 360) + 360) % 360

/** 引擎确实以中文 info 字符串发布此估计值；不是绝对可信定位，不从历史点猜玩家位置。 */
export function playerPose(snapshot: Snapshot, context: { mapId: string; mapName: string; taskMap: unknown }) {
  if (context.taskMap !== context.mapId && context.taskMap !== context.mapName) return null
  if (!snapshot.running && !snapshot.paused) return null
  const match = /^\s*(-?\d+(?:\.\d+)?)\s*,\s*(-?\d+(?:\.\d+)?)\s*$/.exec(String(snapshot.info['当前坐标'] ?? ''))
  if (!match) return null
  // 镜头巡航起飞对齐期间角色朝向“未确认”：位置仍可显示/跟随，箭头退回镜头先验，都没有就不画方向。
  const confirmed = /^(-?\d+(?:\.\d+)?)°$/.exec(String(snapshot.info['当前朝向'] ?? '').trim())
  const prior = /^(-?\d+(?:\.\d+)?)°/.exec(String(snapshot.info['镜头先验'] ?? '').trim())
  const heading = confirmed ?? prior
  const pose = {
    x: Number(match[1]),
    y: Number(match[2]),
    heading: heading ? Number(heading[1]) : null,
    headingConfirmed: Boolean(confirmed),
  }
  return Number.isFinite(pose.x) && Number.isFinite(pose.y) && (pose.heading === null || Number.isFinite(pose.heading))
    ? pose
    : null
}

/** 地图预览遵循实际执行范围：空选全部，录制只参考激活航线。 */
export function plannedRouteIds(mode: unknown, scan: unknown, selected: unknown, store?: RouteStore) {
  if (String(scan).includes('奇波')) return new Set<string>()
  if (mode === '录制模式') return new Set(store?.active_route_id ? [store.active_route_id] : [])
  if (mode !== '全地图巡航') return new Set<string>()
  const ids = Array.isArray(selected) ? selected.filter((id): id is string => typeof id === 'string') : []
  return new Set(ids.length ? ids : store?.routes.map((route) => route.id))
}

/** 静态目录搜索不从未经门控的发现原始坐标生成位置。 */
export function searchableMapPoints(geometry: MapGeometry): MapPointDetails[] {
  return [
    ...geometry.spawns.map((point) => ({
      id: point.point_id,
      mapId: geometry.id,
      name: point.name,
      category: point.category,
      kind: 'spawn' as const,
      x: point.x,
      y: point.y,
      habitat: point.habitat,
    })),
    ...geometry.teleports.map((point, index) => ({
      ...point,
      id: `teleport:${index}`,
      mapId: geometry.id,
      kind: 'teleport' as const,
    })),
    ...geometry.bosses.map((point, index) => ({
      ...point,
      id: `boss:${index}`,
      mapId: geometry.id,
      kind: 'boss' as const,
    })),
    ...(geometry.minor_bosses ?? []).map((point, index) => ({
      ...point,
      id: `minor-boss:${index}`,
      mapId: geometry.id,
      category: '小Boss（不可TP）',
      kind: 'boss' as const,
    })),
  ].filter((point) => Number.isFinite(point.x) && Number.isFinite(point.y))
}
export function filterMapPoints(points: MapPointDetails[], query: string) {
  const words = query.trim().toLocaleLowerCase().split(/\s+/).filter(Boolean)
  return words.length
    ? points.filter((point) =>
        words.every((word) => `${point.name} ${point.id} ${point.category ?? ''} ${point.habitat?.species.map((species) => species.name).join(' ') ?? ''}`.toLocaleLowerCase().includes(word)),
      )
    : []
}

/** 到达航点的 ground_arrival 决定前一航段；连续同类型合并减少图层开销。 */
export function routeLegs<T extends WorldPoint & { ground_arrival?: boolean }>(points: T[]) {
  const legs: { points: T[]; ground: boolean }[] = []
  for (let index = 1; index < points.length; index++) {
    const ground = points[index].ground_arrival === true
    const last = legs.at(-1)
    if (last && last.ground === ground) last.points.push(points[index])
    else legs.push({ points: [points[index - 1], points[index]], ground })
  }
  return legs
}

/** 仅在航段内部投影，不生成重复端点；阈值由视口像素换算为世界单位。 */
export function nearestRouteSegment(points: WorldPoint[], position: WorldPoint, maxDistance: number) {
  if (!Number.isFinite(maxDistance) || maxDistance < 0) return null
  let best: { index: number; point: WorldPoint; distance: number } | null = null
  for (let index = 0; index < points.length - 1; index++) {
    const a = points[index],
      b = points[index + 1]
    const dx = b.x - a.x,
      dy = b.y - a.y,
      length = dx * dx + dy * dy
    if (!Number.isFinite(length) || length <= 0) continue
    const t = ((position.x - a.x) * dx + (position.y - a.y) * dy) / length
    if (t <= 1e-6 || t >= 1 - 1e-6) continue
    const point = { x: a.x + t * dx, y: a.y + t * dy }
    const distance = Math.hypot(point.x - position.x, point.y - position.y)
    if (distance <= maxDistance && (!best || distance < best.distance)) best = { index, point, distance }
  }
  return best
}

const object = (value: unknown): Record<string, unknown> =>
  value && typeof value === 'object' && !Array.isArray(value) ? (value as Record<string, unknown>) : {}
const pair = (value: unknown): WorldPoint | null =>
  Array.isArray(value) &&
  value.length === 2 &&
  value.every((number) => typeof number === 'number' && Number.isFinite(number) && Math.abs(number) <= 1e12)
    ? { x: value[0], y: value[1] }
    : null
const finite = (value: unknown): number | null => (typeof value === 'number' && Number.isFinite(value) ? value : null)

/** 目录TP与缓存观测分开；不把复用、其他地图或未确认来源当作新的实测。 */
export function tpDiagnostics(data: unknown, geometry: MapGeometry) {
  const map = object(object(object(data).maps)[geometry.id])
  if (map.map_id !== geometry.id) return []
  return Object.entries(object(map.teleporters))
    .slice(0, 200)
    .flatMap(([id, raw]) => {
      const profile = object(raw),
        catalog = pair(profile.tp_xy)
      if (
        !catalog ||
        ![...geometry.teleports, ...geometry.bosses].some(
          (point) => Math.hypot(point.x - catalog.x, point.y - catalog.y) < 1e-6,
        )
      )
        return []
      const samples = (Array.isArray(profile.samples) ? profile.samples : [])
        .slice(-32)
        .map(object)
        .filter((sample) => {
          const context = object(sample.context)
          return (
            context.map_id === geometry.id &&
            typeof sample.session_id === 'string' &&
            Boolean(sample.session_id.trim()) &&
            context.actual_teleport === true &&
            pair(sample.actual_player_xy) &&
            (finite(sample.timestamp) ?? 0) > 0
          )
        })
      const sample = [...samples].sort((a, b) => Number(b.timestamp) - Number(a.timestamp))[0]
      if (!sample) return []
      const point = pair(sample.actual_player_xy)!,
        quality = object(sample.heading_quality),
        context = object(sample.context)
      const rawHeading = finite(sample.heading_deg)
      const heading =
        quality.accepted === true &&
        quality.source === 'same_arrival_snapshot_actual_arrow' &&
        rawHeading !== null &&
        rawHeading >= 0 &&
        rawHeading < 360
          ? rawHeading
          : null
      const dispersion = object(profile.dispersion)
      return [
        {
          id,
          point,
          catalog,
          heading,
          sessions: new Set(samples.map((item) => item.session_id).filter((item) => typeof item === 'string' && item))
            .size,
          timestamp: Number(sample.timestamp),
          qualityAccepted: quality.accepted === true,
          uncertainty: finite(context.uncertainty_world),
          positionSpread: finite(dispersion.position_max_distance),
          headingSpread: finite(dispersion.heading_max_deviation_deg),
          sourceConsistent: profile.consistent === true,
          cameraId: typeof context.camera_id === 'string' ? context.camera_id : null,
          qualityScore: finite(quality.score),
        },
      ]
    })
}

/** 只画已通过独立实测端点门控的误差；被拒绝的记录仍可在诊断JSON查看。 */
export function motionDiagnostics(data: unknown, mapId: string) {
  return (Array.isArray(data) ? data : []).slice(-200).flatMap((raw, index) => {
    const item = object(raw)
    if (item.accepted !== true || object(item.context).map_id !== mapId) return []
    const predicted = pair(item.predicted_xy),
      measured = pair(item.measured_xy)
    if (!predicted || !measured) return []
    return [
      {
        id: String(index),
        predicted,
        measured,
        dx: measured.x - predicted.x,
        dy: measured.y - predicted.y,
        distance: Math.hypot(measured.x - predicted.x, measured.y - predicted.y),
      },
    ]
  })
}
