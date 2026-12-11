import type { Discovery, DiscoveryData } from '@/lib/types'
import { located } from '@/features/map/data'
import type { EvidenceTarget } from './evidence'

export const isSuspectedDiscovery = (item: Discovery) =>
  !located(item)
  || Boolean(item.suspected)
  || Boolean(item.boss_suspect)
  || item.classification === 'special_kibo_suspected'
  || item.classification === 'unknown_flashing'

export function discoveryEntries(mid: string, sightings?: DiscoveryData, eggs?: DiscoveryData): EvidenceTarget[] {
  const groupedSightingRefs = new Set(
    (sightings?.groups ?? []).flatMap((g) => g.members?.map((m) => m.ref) ?? [g.ref]),
  )
  // 补齐未进入 groups 的疑似特殊奇波与纯闪烁未知记录，保证顶部主列表同时涵盖：已确认、疑似、未知闪烁三类
  const extraSuspectedSightings: EvidenceTarget[] = (sightings?.sightings ?? [])
    .filter((item) => {
      if (item.map_id !== mid || item.dismissed || groupedSightingRefs.has(item.ref)) return false
      if (item.classification === 'egg' || item.classification === 'puzzle' || item.classification === 'background') return false
      return item.suspected === true
        || item.classification === 'special_kibo_suspected'
        || item.classification === 'unknown_flashing'
    })
    .map((item) => ({
      item: { ...item, group_kind: 'sensing_batch', member_count: 1, suspected_review: true },
      kind: 'sightings' as const,
      excluded: false,
    }))
  const entries: EvidenceTarget[] = [
    ...(sightings?.groups ?? []).map((item) => ({ item, kind: 'sightings' as const, excluded: false })),
    ...(eggs?.groups ?? []).map((item) => ({ item, kind: 'eggs' as const, excluded: false })),
  ].sort((a, b) => (b.item.last_seen ?? 0) - (a.item.last_seen ?? 0))
  const groupedEggRefs = new Set(
    (eggs?.groups ?? []).flatMap((g) => g.members?.map((m) => m.ref) ?? [g.ref]),
  )
  const pendingEntries: EvidenceTarget[] = (eggs?.pending ?? [])
    .filter((item) => !item.dismissed && !groupedEggRefs.has(item.ref))
    .map((item) => ({ item: { ...item, suspected_review: true }, kind: 'eggs' as const, excluded: false }))
  const itemTime = (d: Discovery) => Number(d.last_seen ?? d.first_seen ?? 0)
  return [...entries, ...pendingEntries, ...extraSuspectedSightings]
    .sort((a, b) => itemTime(b.item) - itemTime(a.item))
}
