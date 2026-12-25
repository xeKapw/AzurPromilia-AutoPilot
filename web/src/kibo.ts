import type { Discovery, HabitatMatch, Point } from './model'

// Project a marker only when the backend resolved a unique site. Raw measurements are immutable.
export function displayPoint(item: Discovery): Point {
  return item.kind === 'discovery.special' && item.counts?.key !== 'discovery.moving' && item.association === 'matched' && item.habitat
    ? item.habitat : item.position
}

export type KiboSpecies = {
  id: string; name: string; number: number | null
  portrait: string | null; probability: number | null; time: string
}
export type KiboSite = Point & {
  taken?: boolean
  id: string; kind: 'special' | 'egg' | 'boss' | 'tp'; tier?: 'minor' | 'elite' | 'world'; label: string; category: string
  altitude: number | null; capacity: number; teleportable: boolean; species: KiboSpecies[]
}
export type KiboCatalog = { mapId: string; version: string; sites: KiboSite[] }
export type KiboEvidence = Point & { url: string; time: string; world: boolean; reason: string }
export type KiboDetail = HabitatMatch & {
  sites: KiboSite[]; evidence: KiboEvidence[]; routeName: string
  source: string; runId: number | null; observations: number
}

declare module './model' {
  interface Commands {
    kiboCatalog: [{ mapId: string }, KiboCatalog]
    visitedSites: [{ mapId: string }, string[]]
    kiboDetail: [{ mapId: string; id: number }, KiboDetail]
  }
}

export function localImage(url: string | null) {
  if (!url) return undefined
  try {
    const parsed = new URL(url)
    return parsed.origin === 'https://atlas.next.invalid' && !parsed.username && !parsed.password ? parsed.href : undefined
  } catch { return undefined }
}
