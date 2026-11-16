/** 每个任务页独立的显示偏好；只影响图层，不改业务数据或统计。 */
export const MAP_VIEWS = ['patrol', 'discoveries', 'routes', 'history'] as const
export type MapViewPage = (typeof MAP_VIEWS)[number]
export type LayerFlags = Record<string, boolean>
export type LayerProfiles = Partial<Record<MapViewPage, LayerFlags>>
export const PAGE_TITLES: Record<MapViewPage, string> = {
  patrol: '巡航',
  discoveries: '发现',
  routes: '航线',
  history: '记录',
}
const base: LayerFlags = {
  diagnostics: false,
  bounds: true,
  origin: true,
  grid: false,
  names: false,
  tp: true,
  target: false,
  coverage: false,
  estimated: false,
  estCoverage: false,
  otherRoutes: false,
  visited: false,
  spawns: false,
  planned: false,
  sightings: false,
  eggs: false,
}
const presets: Record<MapViewPage, LayerFlags> = {
  patrol: {
    ...base,
    target: true,
    planned: true,
    coverage: true,
    estimated: true,
    estCoverage: true,
    visited: true,
    spawns: true,
    eggs: true,
    sightings: true,
  },
  discoveries: { ...base, sightings: true, eggs: true },
  routes: { ...base, planned: true, spawns: true, visited: true },
  history: { ...base, planned: true, coverage: true, estimated: true, estCoverage: true, target: true },
}
export const isMapView = (value: unknown): value is MapViewPage => MAP_VIEWS.some((page) => page === value)
export const mapViewFor = (page: unknown, previous: unknown = 'patrol'): MapViewPage =>
  isMapView(page) ? page : isMapView(previous) ? previous : 'patrol'
export function boolFlags(value: unknown): LayerFlags {
  if (!value || typeof value !== 'object' || Array.isArray(value)) return {}
  return Object.fromEntries(Object.entries(value).filter(([, flag]) => typeof flag === 'boolean'))
}
export function cleanProfiles(value: unknown): LayerProfiles {
  if (!value || typeof value !== 'object') return {}
  const record = value as Record<string, unknown>
  return Object.fromEntries(MAP_VIEWS.filter((page) => page in record).map((page) => [page, boolFlags(record[page])]))
}
export const resolveLayers = (
  page: MapViewPage,
  defaults: LayerFlags = {},
  overrides: LayerFlags = {},
): LayerFlags => ({ ...defaults, ...presets[page], ...boolFlags(overrides) })
export function migrateLayers(value: unknown) {
  const state = value && typeof value === 'object' ? (value as Record<string, unknown>) : {}
  const page = mapViewFor(state.page, state.layerProfilePage)
  const profiles = state.layerProfiles ? cleanProfiles(state.layerProfiles) : { [page]: boolFlags(state.layers) }
  return { ...state, layerProfilePage: page, layerProfiles: profiles }
}
const shared = { title: '地图辅助', keys: ['tp', 'bounds', 'origin', 'grid', 'names'] }
const catalog = { title: '刷新点', keys: ['spawns', 'visited'] }
const evidence = { title: '发现证据', keys: ['sightings', 'eggs'] }
const live = { title: '航线与覆盖', keys: ['planned', 'target', 'coverage', 'otherRoutes'] }
const actual = { title: '轨迹与诊断', keys: ['estimated', 'estCoverage', 'diagnostics'] }
export const LAYER_GROUPS: Record<MapViewPage, { title: string; keys: string[] }[]> = {
  patrol: [live, catalog, actual, evidence, shared],
  discoveries: [evidence, shared, catalog, actual, live],
  routes: [{ ...live, title: '编辑与参考' }, catalog, shared, evidence, actual],
  history: [{ ...actual, title: '本次记录' }, { ...live, title: '报告计划与覆盖' }, shared, evidence, catalog],
}
