import type { KiboSite } from '../kibo'
import type { EggPreview } from '../model'

export type MapPage = 'patrol' | 'farm' | 'patrolEdit' | 'farmEdit' | 'discover' | 'history' | 'egg' | 'chest'

export const sections = {
  base: ['image', 'specialSites', 'eggSites', 'bossSites', 'tpSites'],
  routes: ['path', 'points', 'otherRoutes', 'sweep', 'limits', 'features', 'nests', 'taken', 'chests'],
  live: ['player', 'measured', 'coverage', 'prediction', 'rejoin', 'target', 'cooldown'],
  discoveries: ['special', 'egg', 'suspect', 'farmShiny', 'manual'],
} as const
export type Layer = typeof sections[keyof typeof sections][number]
export type Layers = Record<Layer, boolean>

const fixed = sections.base
const route = ['path', 'points', 'otherRoutes', 'features'] as const
const live = ['player', 'measured', 'coverage', 'prediction', 'rejoin', 'target'] as const
const edit = ['player', 'measured'] as const
const battle = ['sweep', 'limits', 'cooldown'] as const
const finds = sections.discoveries
export const available: Record<MapPage, readonly Layer[]> = {
  patrol: [...fixed, ...route, ...live, ...finds],
  farm: [...fixed, ...route, ...live, ...battle, ...finds],
  patrolEdit: [...fixed, ...route, ...edit, ...finds],
  farmEdit: [...fixed, ...route, ...edit, ...battle, ...finds],
  discover: [...fixed, 'player', ...finds],
  history: ['image', 'path', 'points', 'measured', 'coverage'],
  egg: ['image', 'tpSites', 'eggSites', 'path', 'player', 'nests', 'taken'],
  chest: ['image', 'tpSites', 'path', 'player', 'points', 'chests'],
}
const enabled: Record<MapPage, readonly Layer[]> = {
  patrol: ['tpSites', 'specialSites', 'eggSites', ...route, ...live, ...finds],
  farm: ['tpSites', 'path', 'points', 'otherRoutes', ...live, 'sweep', 'cooldown', 'farmShiny'],
  patrolEdit: ['path', 'points', 'features', 'specialSites', 'eggSites', 'tpSites', 'player', 'manual'],
  farmEdit: ['path', 'points', 'features', 'specialSites', 'bossSites', 'tpSites', 'player', 'manual', 'sweep', 'limits'],
  discover: ['player', ...finds],
  history: ['path', 'points', 'measured'],
  egg: ['tpSites', 'eggSites', 'player', 'path', 'nests', 'taken'],
  chest: ['tpSites', 'player', 'path', 'points', 'chests'],
}

export function isTeleport(site: Pick<KiboSite, 'kind' | 'teleportable'>) {
  return site.kind === 'tp' || site.kind === 'boss' && site.teleportable
}

export function siteVisible(site: Pick<KiboSite, 'kind' | 'teleportable'>, layers: Layers) {
  return layers[`${site.kind}Sites`] || layers.tpSites && isTeleport(site)
}

export function eggMarkers(plan: EggPreview | undefined, nests: boolean, taken: boolean, focus: string) {
  const order = new Map(plan?.stops.map((stop, i) => [stop.id, i + 1]))
  const targets = plan?.sites.filter(site => nests || order.has(site.id) || site.id === focus) ?? []
  const receipts = taken ? plan?.taken ?? [] : []
  const covered = new Set([...targets, ...receipts].map(site => site.id))
  return { order, targets, receipts, covered }
}

export const mapLayerVersion = 3

export function readMapLayers(page: MapPage, saved: unknown): Layers {
  // Older snapshots included implicit false values. Keep explicit choices after each page gained the default.
  const since = page === 'patrol' ? 2 : page === 'egg' || page === 'chest' || page === 'farm' ? 1 : 0
  if (since && saved && typeof saved === 'object') {
    const version = 'mapLayerVersion' in saved && typeof saved.mapLayerVersion === 'number' ? saved.mapLayerVersion :
      'teleportLayerVersion' in saved && typeof saved.teleportLayerVersion === 'number' ? saved.teleportLayerVersion : 0
    const layers = mapLayers(page, saved)
    if (version < since) layers.tpSites = true
    if (page === 'egg' && version < 3) layers.eggSites = true
    return layers
  }
  return mapLayers(page, saved)
}

export function mapLayers(page: MapPage, saved?: unknown): Layers {
  const values = saved && typeof saved === 'object' ? saved as Partial<Layers> : {}
  const result = {} as Layers
  for (const key of Object.values(sections).flat()) {
    const value = values[key]
    result[key] = available[page].includes(key) && (
      page.endsWith('Edit') && (key === 'path' || key === 'points') ? true :
      typeof value === 'boolean' ? value : key === 'image' || enabled[page].includes(key))
  }
  return result
}
