import type { Discovery, DiscoveryData, RunSummary } from '@/lib/types'

export type DiscoveryKind = 'sightings' | 'eggs'
export interface EvidenceTarget {
  item: Discovery
  kind: DiscoveryKind
  excluded: boolean
}
export const discoveryStateLabel = (item: Pick<Discovery, 'discovery_state' | 'position_allowed'>) =>
  item.discovery_state === 'pending' ? '待确认'
    : item.discovery_state === 'located' ? '已定位'
      : item.discovery_state === 'unlocated' ? '未定位' : item.position_allowed ? '已定位' : '未定位'

export const discoveryKey = (kind: DiscoveryKind, item: Discovery, excluded = false) =>
  `${excluded ? 'excluded:' : ''}${kind}:${excluded ? item.ref : (item.group_id ?? item.ref)}`

/** 来源按种类和地图隔离；重分类蛋不能误取发现接口中的同ref副本。 */
export function evidenceRecords(data: DiscoveryData | undefined, kind: DiscoveryKind, mapId: string) {
  return (kind === 'eggs' ? (data?.records ?? []) : (data?.sightings ?? [])).filter((row) => row.map_id === mapId)
}
export function excludedEvidence(sightings?: DiscoveryData, eggs?: DiscoveryData): EvidenceTarget[] {
  return [
    ...(sightings?.excluded ?? [])
      .filter((item) => item.classification !== 'egg')
      .map((item) => ({ item, kind: 'sightings' as const, excluded: true })),
    ...(eggs?.excluded ?? []).filter((item) => item.classification_excluded !== false)
      .map((item) => ({ item, kind: 'eggs' as const, excluded: true })),
  ]
}
export function evidenceMembers(item: Discovery, records: Discovery[]) {
  const members = item.members?.length ? item.members : [{ ref: item.representative_ref ?? item.ref }]
  const byRef = new Map<string, Discovery | null>()
  for (const record of records) {
    if (record.map_id === item.map_id) byRef.set(record.ref, byRef.has(record.ref) ? null : record)
  }
  return [...new Map(members.map((member) => [member.ref, member])).values()].map((member) => {
    // 缺失/重复来源不能用组代表记录填补，否则会把别人的坐标和依据借给此成员。
    const record = byRef.get(member.ref) ?? null
    return {
      ref: member.ref,
      summary: member,
      record,
      representative: member.ref === (item.representative_ref ?? item.ref),
    }
  })
}
export function canVisitEvidence(record: Pick<Discovery, 'map_id' | 'run_id'> | null, mapId: string, runs: RunSummary[]) {
  return Boolean(record && record.map_id === mapId && runs.some((run) => run.id === record.run_id))
}
const classifications: Record<string, string> = {
  special: '特殊奇波',
  egg: '奇波蛋',
  puzzle: '谜题',
  background: '背景',
  unknown: '未确定',
}
export const classificationLabel = (value: unknown) =>
  typeof value === 'string'
    ? Object.hasOwn(classifications, value)
      ? classifications[value]
      : `未识别标签（${value}）`
    : '未提供'
const sources: Record<string, string> = {
  coordinate_anchor: '近中心锚点快照',
  best_interior_estimate: '历史内部估计快照',
  estimated_world: '发现记录世界估计',
  world_estimate: '蛋记录世界估计',
  user_confirmed_sidecar: '人工确认修正',
  fixed_site_catalog: '目录关联推测，坐标来自固定站点目录',
}
export const coordinateSource = (value: string | null | undefined) =>
  value ? (Object.hasOwn(sources, value) ? sources[value] : `未识别来源（${value}）`) : '未提供'
export const isCatalogAssociated = (record: Pick<Discovery, 'position_source' | 'coordinate_status'>) =>
  record.position_source === 'fixed_site_catalog' || record.coordinate_status === 'catalog_associated'

const reasons: Record<string, string> = {
  within_trusted_radius: '通过来源门控',
  screen_marker_only: '仅屏幕标记，不能定位',
  edge_bearing_only: '边缘压缩，仅保留方向',
  missing_minimap_pixel_geometry: '缺少小地图像素几何',
  outside_trusted_radius: '超出可信半径',
  coordinate_ineligible: '来源明确禁止定位',
  invalid_coordinate_policy: '坐标策略证据无效',
  pose_unverified: '玩家位姿未经验证',
  pose_uncertain: '玩家位姿误差超限或缺失',
  inconsistent_pixel_distance: '像素与记录距离不一致',
  no_recorded_coordinate: '未记录坐标',
  missing_coordinate_timestamp: '缺少坐标时间',
  cross_refresh_coordinate: '坐标跨刷新周期',
  missing_source_player_pose: '缺少来源位姿',
  coordinate_observation_mismatch: '坐标与来源投影不一致',
  run_review_unconfirmed: '会话复核未确认此记录',
}
export const gateReason = (value: string | null | undefined) =>
  value ? (Object.hasOwn(reasons, value) ? reasons[value] : `未识别原因（${value}）`) : '未提供'
export const evidenceStamp = (value: number | null | undefined) =>
  typeof value === 'number' && Number.isFinite(value) && !Number.isNaN(new Date(value * 1000).getTime())
    ? new Date(value * 1000).toLocaleString('zh-CN', { hour12: false })
    : '未提供'
export function evidenceValue(value: unknown): string {
  if (value === null || value === undefined || value === '') return '未提供'
  if (typeof value === 'boolean') return value ? '是' : '否'
  if (typeof value === 'number') return Number.isFinite(value) ? String(value) : '无效数值'
  if (typeof value === 'string') return value
  return JSON.stringify(value)
}
export function positionText(value: unknown) {
  return Array.isArray(value) && value.length === 2 && value.every((n) => typeof n === 'number' && Number.isFinite(n))
    ? value.map((n: number) => n.toFixed(1)).join(', ')
    : '未提供'
}
export function sourceLocation(file?: string | null, pointer?: string | null) {
  return file ? `${file}${pointer ? '#' + pointer : ''}` : null
}

/** 仅翻译确有含义的原字段；未知字段保留键名，原始JSON仍可核对。 */
export function classificationFields(evidence: Record<string, unknown>): [string, string][] {
  const labels: Record<string, string> = {
    classification: '记录分类',
    reason: '记录说明',
    threshold: '记录阈值',
    score: '记录分数',
    confidence: '记录置信度',
    source: '依据来源',
    method: '记录方法',
    note: '补充说明',
  }
  return Object.entries(evidence).map(([key, value]) => [
    Object.hasOwn(labels, key) ? labels[key] : `原字段：${key}`,
    key === 'classification' ? classificationLabel(value) : evidenceValue(value),
  ])
}
