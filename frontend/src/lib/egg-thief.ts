import type { Discovery } from './types'
import { isValidXY } from './discovery-utils'

export type EggThiefRevision = string | number
export interface EggThiefResult {
  target_id: string
  site_id: string
  source_refs: string[]
  position: [number, number]
  status: 'success' | 'failed' | 'skipped'
  reason_code: string | null
  detail: string | null
  attempt_id: string | null
  updated_at: number | string
}
export interface EggThiefCandidate {
  target_id: string
  site_id: string | null
  label: string
  position: [number, number] | null
  z: number | null
  source_refs: string[]
  confirmed: boolean
  eligible: boolean
  reason: string | null
  result: EggThiefResult | null
}
export interface EggThiefCandidates {
  map_id: string
  cycle_start: number
  revision: EggThiefRevision
  items: EggThiefCandidate[]
}
export interface EggThiefResults {
  map_id: string
  cycle_start: number
  revision: EggThiefRevision
  items: EggThiefResult[]
}
export interface EggThiefHistoryItem {
  target_id: string
  site_id: string
  position: [number, number] | null
  cycle_start: number
  expired: boolean
  status: 'success'
  label: string
  egg_name: string | null
  updated_at: number | string
  evidence_url: string | null
}
export interface EggThiefHistory {
  map_id: string
  cycle_start: number
  total_count: number
  items: EggThiefHistoryItem[]
}
export interface EggThiefLeg {
  target_id: string
  from: [number, number, number]
  to: [number, number, number]
  cruise_z: number
  distance_m: number
  coverage?: {
    mesh: boolean | 'partial'
    warnings: string[]
  }
  clearance?: {
    ceiling_z: number | null
  }
  departure: {
    kind: 'teleport' | 'continue'
    name: string
    position: [number, number]
    z: number
    departure_ref?: { map_id: string; kind: string; x: number; y: number } | null
  }
}
export interface EggThiefPlan {
  plan_id: string
  map_id: string
  cycle_start: number
  revision: EggThiefRevision
  created_at: number | string
  expires_at: number | string
  targets: EggThiefCandidate[]
  legs: EggThiefLeg[]
  blocked: { target_id: string; reason: string; detail?: string | null }[]
  summary: Record<string, unknown>
}
export interface EggThiefStatus {
  run_id: string | null
  map_id: string
  cycle_start: number
  status: 'idle' | 'preparing' | 'running' | 'cancelling' | 'completed' | 'cancelled' | 'failed'
  phase: string
  current_target_id: string | null
  attempt_id: string | null
  completed: number
  total: number
  success_count: number
  failed_count: number
  results_revision: EggThiefRevision
  reason: string | null
  detail?: string | null
  updated_at?: number | string
  cancel_requested?: boolean
  skip_requested?: boolean
}
export const eggThiefActive = (status?: EggThiefStatus | null) =>
  status?.status === 'preparing' || status?.status === 'running' || status?.status === 'cancelling'

const phases: Record<string, string> = {
  idle: '等待开始', preparing: '准备偷蛋', planning: '规划路线', teleporting: '前往传送点',
  climbing: '爬升中', flying: '飞往蛋巢', aligning: '对准蛋巢', dropping: '下降到蛋巢',
  gathering: '拾取奇波蛋', completed: '本轮完成', failed: '任务失败', cancelled: '已停止', skipped: '已跳过',
}
export const eggThiefPhase = (status?: EggThiefStatus | null) => {
  if (!status) return '读取任务状态…'
  if (status.status === 'cancelling') return '正在停止…'
  return phases[status.phase] ?? phases[status.status] ?? '执行中'
}
const reasons: Record<string, string> = {
  missing_z: '缺少蛋巢高度，暂不能执行', missingZ: '缺少蛋巢高度，暂不能执行',
  missing_position: '缺少准确位置，暂不能执行', invalid_position: '位置尚未确认',
  multi_site_region: '区域内有多处蛋巢，需明确目标后再执行', region_merged: '区域内有多处蛋巢，需明确目标后再执行',
  multiple_sites: '区域内有多处蛋巢，需明确目标后再执行', ambiguous_site: '蛋巢位置尚不唯一',
  suspected: '疑似蛋，勾选“包含疑似”后可选择', unconfirmed: '尚未确认是蛋',
  already_success: '今日已偷到', already_succeeded: '今日已偷到', success: '已偷到',
  expired: '本日发现已过期', vanished: '蛋已消失', no_departure: '没有可用的出发点',
  no_targets: '没有可执行的蛋巢', unsupported_map: '当前仅支持新芽山谷',
  skipped: '本次已跳过', cancelled: '任务已停止', timeout: '等待超时',
  catalog_position_or_altitude_missing: '蛋巢位置或高度缺失，暂不能执行',
  already_successful: '今日已偷到', catalog_unavailable: '蛋巢目录尚不可用',
  no_unique_site_binding: '尚未明确唯一蛋巢，暂不能执行',
  no_catalog_site_near_trusted_position: '此位置附近未匹配到蛋巢',
  teleport_table_missing_or_invalid: '传送点信息不可用', no_usable_teleports: '没有可用的传送出发点',
  terrain_missing: '缺少地形数据，暂不能规划', terrain_invalid: '地形数据不可用',
  nav_unavailable: '飞行障碍数据不可用', nav_root_mismatch: '飞行数据与地图不一致',
  terrain_out_of_coverage: '航段超出地形覆盖范围', terrain_hole: '航段经过地形缺失区域',
  terrain_invalid_sample: '航段地形高度不可用', airwall: '航段被空气墙阻挡',
  outside_boundary: '蛋巢或出发点在可飞行范围外', boundary_crossing: '航段穿过地图边界',
  hole_crossing: '航段穿过禁飞区域', unreliable_endpoint: '出发或落点高度不可靠',
  ceiling_exceeded: '所需飞行高度超过上限', altitude_ceiling: '所需飞行高度超过上限',
  plan_missing_or_expired: '路线预览已过期，请重新预览',
  candidates_changed: '蛋巢记录已变化，请重新预览', config_changed: '配置已变化，请重新预览',
  egg_not_collected: '本次未能拾取，可重新尝试', incomplete_run: '任务未全部完成',
  flight_incomplete: '本段飞行未完成', tp_unverified: '传送落点尚未确认',
  alignment_unverified: '尚未对准蛋巢并停稳', altitude_unknown: '当前高度未确认',
  plan_cycle_changed: '当天已刷新，请重新选择蛋巢并预览',
  plan_map_changed: '地图已变化，请重新预览', plan_config_changed: '配置已变化，请重新预览',
  plan_catalog_changed: '蛋巢目录已变化，请重新预览', plan_targets_changed: '蛋巢记录已变化，请重新预览',
  unknown_or_stale_target: '所选蛋巢已更新，请刷新后重新选择',
  plan_has_no_executable_targets: '路线中没有可执行的蛋巢',
  stale_skip_identity: '目标已切换，请等待状态刷新后重试', run_active: '请先停止当前偷蛋任务',
}
/** 只展示可读原因；未知内部枚举不进入产品文案。 */
export function eggThiefReason(reason?: string | null, detail?: string | null, fallback = '暂不能执行，请刷新后重试') {
  const readable = (text?: string | null) => {
    if (!text?.trim() || !/[\u3400-\u9fff]/.test(text) || /^\s*[[{]/.test(text)) return ''
    return text.replace(/^[a-zA-Z_][\w.-]*:\s*/, '')
  }
  if (readable(detail)) return readable(detail)
  if (!reason) return ''
  return reasons[reason.split(':', 1)[0]] ?? (readable(reason) || fallback)
}
export const eggThiefResultLabel = (result: EggThiefResult) =>
  result.status === 'success' ? '已偷到' : result.status === 'failed' ? '偷蛋失败' : '本次已跳过'
export const eggThiefResultCross = (result?: EggThiefResult | null) =>
  result?.status === 'success'
export const eggThiefSelectable = (item: EggThiefCandidate, includeSuspected: boolean) =>
  item.eligible && (item.confirmed || includeSuspected) && item.result?.status !== 'success' &&
  isValidXY(item.position) && typeof item.z === 'number' && Number.isFinite(item.z)
export const eggThiefDefaultSelected = (item: EggThiefCandidate) => eggThiefSelectable(item, false)
export function eggThiefCandidateReason(item: EggThiefCandidate) {
  if (item.result?.status === 'success') return '今日已偷到'
  if (!item.eligible && item.reason) return eggThiefReason(item.reason)
  if (!isValidXY(item.position)) return '缺少准确位置，暂不能执行'
  if (item.z === null || !Number.isFinite(item.z)) return '缺少蛋巢高度，暂不能执行'
  return item.eligible ? '' : '暂不能执行，请刷新发现后重试'
}
export const eggThiefTime = (time: number | string): number => typeof time === 'number'
  ? time < 100_000_000_000 ? time * 1000 : time
  : /^\d+(\.\d+)?$/.test(time) ? eggThiefTime(Number(time)) : Date.parse(time)
export const eggThiefPlanCurrent = (plan: EggThiefPlan | null | undefined, mid: string, cycle: number) =>
  !!plan && plan.map_id === mid && plan.cycle_start === cycle && !!plan.plan_id &&
  eggThiefTime(plan.expires_at) > Date.now()
export const eggThiefPlanUsable = (plan: EggThiefPlan | null | undefined, mid: string, cycle: number) =>
  eggThiefPlanCurrent(plan, mid, cycle) && !!plan?.targets.length && !!plan.legs.length
/** 已消费计划仅作本周期线路对照；保留显示不能延长可提交预览的有效期。 */
export const eggThiefPlanForDisplay = (plan: EggThiefPlan | null, consumed: boolean, mid: string, cycle: number) =>
  plan?.map_id === mid && plan.cycle_start === cycle && (consumed || eggThiefPlanCurrent(plan, mid, cycle)) ? plan : null

/** 跨04:00仍在清理的任务保留控制权；旧周期的终态不带入当天记录。 */
export function currentEggThiefStatus(mid: string, cycle: number, ...values: (EggThiefStatus | null | undefined)[]) {
  return values.filter((value): value is EggThiefStatus => !!value && value.map_id === mid &&
    (value.cycle_start === cycle || (value.cycle_start < cycle && eggThiefActive(value))))
    .reduce<EggThiefStatus | undefined>((latest, value) => {
      if (!latest) return value
      const time = eggThiefTime(value.updated_at ?? 0), lastTime = eggThiefTime(latest.updated_at ?? 0)
      return time > lastTime || (time === lastTime && value.status === 'cancelling') ? value : latest
    }, undefined)
}
export const sameEggThiefAttempt = (a?: EggThiefStatus, b?: EggThiefStatus) =>
  !!a?.run_id && !!a.current_target_id && !!a.attempt_id && a.map_id === b?.map_id &&
  a.run_id === b.run_id && a.current_target_id === b.current_target_id && a.attempt_id === b.attempt_id

export interface EggThiefResultIndex {
  bySite: Map<string, EggThiefResult>
  byRef: Map<string, EggThiefResult[]>
}
export function indexEggThiefResults(items: EggThiefResult[] = []): EggThiefResultIndex {
  const bySite = new Map<string, EggThiefResult>(), byRef = new Map<string, EggThiefResult[]>()
  for (const result of items) {
    if (!result.site_id || !isValidXY(result.position)) continue
    const previous = bySite.get(result.site_id)
    if (!previous || eggThiefTime(result.updated_at) >= eggThiefTime(previous.updated_at)) bySite.set(result.site_id, result)
  }
  for (const result of bySite.values()) for (const ref of result.source_refs ?? []) {
    if (ref) byRef.set(ref, [...(byRef.get(ref) ?? []), result])
  }
  return { bySite, byRef }
}
const record = (value: unknown): Record<string, unknown> =>
  value && typeof value === 'object' && !Array.isArray(value) ? value as Record<string, unknown> : {}
const discoveryEvidence = (item: Discovery) => {
  const raw = record(item.raw_record)
  return [item, raw, record(item.fixed_site_binding), record(item.fixed_site_association),
    record(raw.fixed_site_binding), record(raw.fixed_site_association)]
}
const stringRefs = (value: unknown) => Array.isArray(value) ? value.filter((ref): ref is string => typeof ref === 'string' && ref.length > 0) : []
const discoveryRefs = (item: Discovery) => [...new Set([
  ...stringRefs(item.source_refs), ...stringRefs(item.raw_record?.source_refs),
  ...(item.members ?? []).map(member => member.ref), item.representative_ref, item.ref, item.raw_record?.ref,
].filter((ref): ref is string => typeof ref === 'string' && ref.length > 0 && ref !== item.group_id))]
const discoverySites = (item: Discovery) => [...new Set(discoveryEvidence(item)
  .flatMap(value => [value.site_id, value.fixed_site_id, ...stringRefs(value.region_site_ids)])
  .filter((site): site is string => typeof site === 'string' && site.length > 0))]
export const multiSiteEggDiscovery = (item: Discovery) => discoverySites(item).length > 1 ||
  discoveryEvidence(item).some(value => Number(value.region_site_count ?? 0) > 1 || Number(value.total_candidates ?? 0) > 1 ||
    ((value.region_merged === true || value.status === 'region_merged' || value.position_source === 'region_merged_evidence') &&
      value.region_site_count !== 1))
/** 多巢区域不借用代表站点；其各成员结果单独列出，地图仍画各自结果点。 */
export function eggThiefResultsForDiscovery(index: EggThiefResultIndex, item: Discovery): EggThiefResult[] {
  const sites = discoverySites(item)
  if (!multiSiteEggDiscovery(item) && sites.length === 1) {
    const result = index.bySite.get(sites[0])
    return result ? [result] : []
  }
  const matches = new Map<string, EggThiefResult>()
  for (const ref of discoveryRefs(item)) for (const result of index.byRef.get(ref) ?? []) {
    matches.set(result.target_id, result)
  }
  return [...matches.values()]
}
export function eggThiefResultForDiscovery(index: EggThiefResultIndex, item: Discovery) {
  if (multiSiteEggDiscovery(item)) return null
  const matches = eggThiefResultsForDiscovery(index, item)
  return matches.length === 1 ? matches[0] : null
}

/** 使用全部候选判定身份唯一性，不能因只勾选一个成员就把多巢组视作单巢。 */
export function eggThiefTargetForDiscovery(targets: EggThiefCandidate[], item: Discovery) {
  if (multiSiteEggDiscovery(item)) return null
  const sites = discoverySites(item), refs = new Set(discoveryRefs(item))
  const matches = targets.filter(target => target.site_id && isValidXY(target.position) &&
    (sites.length === 1 ? target.site_id === sites[0] : target.source_refs.some(ref => refs.has(ref))))
  return matches.length === 1 ? matches[0] : null
}
