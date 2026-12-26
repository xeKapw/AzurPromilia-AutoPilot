import type { DailyChestMarker, DailyChestSegment } from '../model'

export const isUnopened = (chest: DailyChestMarker) => !chest.done && chest.record?.unopened === true

export function chestRecords(plan: DailyChestSegment[]) {
  const seen = new Set<string>()
  const rows = plan.flatMap(segment => segment.chests.flatMap((chest, index) => {
    if (!chest.record || seen.has(chest.id)) return []
    seen.add(chest.id)
    return [{ segment, chest, index, entry: chest.record, unopened: isUnopened(chest) }]
  })).sort((a, b) => Date.parse(b.entry.recordedAtUtc) - Date.parse(a.entry.recordedAtUtc))
  return {
    rows,
    opened: rows.filter(({ entry }) => entry.status === 'CollectedNormal' || entry.status === 'CollectedMimic').length,
    unopened: rows.filter(row => row.unopened).length,
    empty: rows.filter(row => !row.unopened && row.entry.status === 'Empty').length,
    segments: [...new Set(rows.map(row => row.segment))].map(segment => {
      const chests = rows.filter(row => row.segment === segment).map(row => row.chest)
      return { ...segment, points: [], chests }
    }),
  }
}
