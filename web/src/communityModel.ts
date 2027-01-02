import { initialDashboard, type DashboardState, type DashboardView } from './communityDashboardModel.ts'
import type { CodexEntry, Job, Point } from './model'

export interface CommunityItem {
  id: string; version: string; digest: string; title: string; author: string; description: string
  capabilities: string[]; minHost: string; workspace?: "chestRoute" | null
}
export interface CommunityRow { source: 'local' | 'hub'; item: CommunityItem; enabled: boolean; blocked: boolean }
export type CommunityKey = { source: CommunityRow['source']; digest: string }
export interface CommunityList { installed: CommunityRow[]; available: CommunityItem[]; imported?: CommunityKey | null }

export function compareVersion(left: string, right: string) {
  const a = left.split('.').map(Number)
  const b = right.split('.').map(Number)
  return a[0] - b[0] || a[1] - b[1] || a[2] - b[2]
}

export function communityCards(list: CommunityList) {
  const groups = new Map<string, { rows: CommunityRow[]; offer?: CommunityItem }>()
  function group(id: string) {
    if (!groups.has(id)) groups.set(id, { rows: [] })
    return groups.get(id)!
  }
  // On equal versions the last local rebuild is the first candidate. Never hide the active build.
  for (const row of list.installed) group(row.item.id).rows.unshift(row)
  for (const item of list.available) group(item.id).offer = item
  return Array.from(groups, ([id, { rows, offer }]) => {
    rows.sort((a, b) => Number(a.blocked) - Number(b.blocked) || compareVersion(b.item.version, a.item.version))
    const current = rows.find(row => row.enabled && !row.blocked) ?? rows.at(0)
    const history = rows.filter(row => row !== current)
    const installed = offer && rows.find(r => r.item.digest === offer.digest && !r.blocked)
    const download = offer && !installed && (!current || current.blocked ||
      compareVersion(offer.version, current.item.version) > 0 ||
      (current.source === 'local' && offer.version === current.item.version && offer.digest !== current.item.digest))
      ? offer : undefined
    const newer = current && history.find(r => !r.blocked && compareVersion(r.item.version, current.item.version) > 0)
    const alternative = current && installed && current.item.digest !== installed.item.digest &&
      current.item.version === installed.item.version && installed.source === 'hub' ? installed : undefined
    return { id, current, history, download, newer: newer ?? alternative, offer }
  })
}

export function updateCount(list: CommunityList) {
  return communityCards(list).filter(card => card.current && (card.download || card.newer)).length
}
export type CommunityState = string[] | number[][] | DashboardState
type Param = { label: string; type: 'integer' | 'boolean'; min?: number; max?: number; default: number | boolean }
export type Args = Record<string, number | boolean>
export type Presets = Record<string, Args[]>
type Location = { mapId: string; mapVersion: string; x: number; y: number; distanceM: number | null }
type Patrol = { mapId: string; routeId: string }
export type Reward = 'daily' | 'mail'
export type CommunityStart = { communityTask: string; kind: 'patrol' | 'dailyChests' | 'chestRoute' | Reward }
type TaskStatus = 'done' | 'partial' | 'failed' | 'unavailable' | 'stopped'
type TaskObservation = { node: string; action: string; sourceNode: string
  task: { status: TaskStatus; attemptId: number; durationMs: number; retry: number
    count: number | null; total: number | null; skipped: number | null; received: boolean | null } | null }
type SceneObservation = { node: string; attempt: number; page?: string | null; matched?: boolean | null; location?: Location | null }
export type ChestRequest = { mapId: string; limit: number; distanceCm: number; fanDeg: number }
export type Outcome = { status: 'success' | 'partial' | 'confirmation'; values: Args
  chests?: ChestRequest & { token: string; lines?: RoutePoint[] } | null
  reward?: { category: Reward; token: string } | null
  patrol?: Patrol & { token: string; name: string; points: number; flight: boolean; teleport: boolean
    mapVersion: string; target?: Target<number> | null } | null
  observations?: (SceneObservation | TaskObservation)[] }
type Signals = ({ enemyBar: true; combat?: true } | { enemyBar?: never; combat?: boolean }) & Partial<Record<'bossBar' | 'skillHud' | 'mounted' | 'flying' | 'interact', boolean>>
type SceneNode = { timeoutMs: number | { param: string }; stableFrames?: number; attempts?: number; onTimeout: string }
type Target<T> = { x: T; y: T; radiusM: T }
type NavStep = { mapId: string; mapVersion: string; target?: Target<number> }
type Destination<T> = { mapId: string; mapVersion: string; target: Target<T> }
type ResultSource = { action: string; node: string; maxAgeSec: number }
type ActionNode = { op: 'finish' } | { op: 'branch'; onTrue: string; onFalse: string }
  | { op: 'task.daily' } | { op: 'task.mail' }
  | (ChestRequest & { op: 'task.chests' })
  | (Patrol & { op: 'task.patrol' })
  | (Destination<number | { param: string }> & { op: 'nav.goto' })
  | { op: 'task.result'; action: string; node: string; maxAgeSec?: number; routes: Record<TaskStatus | 'missing', string> }
  | (SceneNode & { op: 'nav.locate'; mapId: string; mapVersion: string; target?: Target<number | { param: string }>
    onMatch: string; onMismatch?: string })
  | (SceneNode & { op: 'scene.wait'; page: string; onMatch: string })
  | (SceneNode & { op: 'scene.select'; routes: Record<string, string> })
  | (SceneNode & { op: 'scene.match'; where: Signals; onMatch: string; onMismatch?: string })
export type Action = {
  label?: string; parameters: Record<string, Param>; outputLabels?: Record<string, string>
  entry: string; nodes: Record<string, ActionNode>
}

// The host checks the graph before opening the panel. Shared tails count once per path.
export function observationPlan(action: Action, args: Args) {
  const steps = new Map<string, { pages: string[]; ms: number; frames: number; attempts: number; where?: Signals; nav?: NavStep }>()
  const chests: ChestRequest[] = []
  const patrols: Patrol[] = []
  const rewards: Reward[] = []
  const destinations: Destination<number>[] = []
  const results: ResultSource[] = []
  const number = (value: number | { param: string }) => typeof value === 'number' ? value : Number(args[value.param])
  const target = (value: Target<number | { param: string }>) =>
    ({ x: number(value.x), y: number(value.y), radiusM: number(value.radiusM) })
  const costs = new Map<string, number>()
  function visit(id: string): number {
    const prior = costs.get(id)
    if (prior !== undefined) return prior
    const node = action.nodes[id]
    let cost = 0
    if (node.op === 'branch') cost = Math.max(visit(node.onTrue), visit(node.onFalse))
    else if (node.op === 'task.daily' || node.op === 'task.mail') rewards.push(node.op === 'task.daily' ? 'daily' : 'mail')
    else if (node.op === 'task.chests') chests.push(node)
    else if (node.op === 'task.patrol') patrols.push({ mapId: node.mapId, routeId: node.routeId })
    else if (node.op === 'nav.goto') destinations.push({ mapId: node.mapId, mapVersion: node.mapVersion, target: target(node.target) })
    else if (node.op === 'task.result') {
      results.push({ action: node.action, node: node.node, maxAgeSec: node.maxAgeSec ?? 3600 })
      cost = Math.max(...Object.values(node.routes).map(visit))
    } else if (node.op !== 'finish') {
      const pages = node.op === 'scene.select' ? Object.keys(node.routes) : [node.op === 'scene.wait' ? node.page : 'ap.world']
      const targets = node.op === 'scene.select' ? Object.values(node.routes) : [node.onMatch]
      if ((node.op === 'scene.match' || node.op === 'nav.locate') && node.onMismatch) targets.push(node.onMismatch)
      const ms = number(node.timeoutMs)
      const attempts = node.attempts ?? 1
      steps.set(id, { pages, ms, frames: node.op === 'nav.locate' ? 2 : node.stableFrames ?? 1, attempts,
        ...(node.op === 'nav.locate' && { nav: { mapId: node.mapId, mapVersion: node.mapVersion,
          target: node.target && target(node.target) } }),
        ...(node.op === 'scene.match' && { where: node.where }) })
      cost = ms * attempts + Math.max(visit(node.onTimeout), ...targets.map(visit))
    }
    costs.set(id, cost)
    return cost
  }
  const budget = visit(action.entry)
  return { budget, steps: [...steps.entries()], patrols, destinations, rewards, results, chests }
}
export type Filter = 'unowned' | 'owned' | 'unreached' | 'needStarBond' | 'variant' | 'normal' | 'watched'
export type CommunityView = DashboardView | { source: 'codex'; filters: Filter[]; sort: 'id' | 'missing' | 'name' }
  | { source: 'draft'; groups: string[]; slots: number; choices: string[] }
export type ChestVisit = {
  id: string; at: string; status: 'taken' | 'unopened' | 'empty' | 'review'; reason: string; mimic: boolean
  yuni?: number; essence: number; materials?: { name: string; count: number; kind: 'material' | 'essence' }[]
}
export function chestReceipt(visit: ChestVisit) {
  const materials = visit.materials?.filter(m => Number.isSafeInteger(m.count) && m.count > 0) ?? []
  return {
    yuni: Number.isSafeInteger(visit.yuni) && (visit.yuni ?? 0) >= 200 ? visit.yuni : undefined,
    essence: visit.essence > 0 && !materials.some(m => m.kind === 'essence'),
    materials,
  }
}
// Older hosts recorded rejected teleport landings as chest attempts.
export function chestAttempts(history: ChestVisit[]) {
  return new Map(history.filter(h => !(h.status === 'review' && h.reason === 'nav.originFar'))
    .map(h => [h.id, h.status]))
}

export function validChestLines(lines: RoutePoint[] | undefined, checked: Set<string>) {
  return Array.isArray(lines) && lines.length === checked.size && lines.length > 0 &&
    lines.every(p => p && checked.has(p.id) && [p.x, p.y, p.z].every(Number.isFinite) &&
      Array.isArray(p.path) && p.path.length > 0 && p.path.every((at: Point) =>
        at && Number.isFinite(at.x) && Number.isFinite(at.y))) &&
    new Set(lines.map(p => p.id)).size === checked.size
}

export type RouteUi = {
  mapOrder: string[]
  header: ('maps' | 'tabs' | 'controls')[]
  details: ('identity' | 'coordinates' | 'segment')[]
  arrows: 'current' | 'off'
}

export const defaultRouteUi: RouteUi = {
  mapOrder: ['sprout-valley', 'felis'], header: ['maps', 'tabs', 'controls'],
  details: ['identity', 'coordinates', 'segment'], arrows: 'current',
}

export function routeMaps(entries: { mapId: string }[], order: string[]) {
  const maps = new Set(entries.map(e => e.mapId))
  return [...order.filter(id => maps.has(id)), ...[...maps].filter(id => !order.includes(id))]
}

export function routeEntry<T extends { id: string; mapId: string }>(
  entries: T[], maps: string[], currentMap?: string, runningEntry?: string,
) {
  return entries.find(e => e.id === runningEntry) ??
    entries.find(e => e.mapId === currentMap) ?? entries.find(e => e.mapId === maps[0]) ?? entries[0]
}

export type RoutePoint = { id: string; connected: boolean; path: import('./model').Point[]; segment: number; x: number; y: number; z: number; cave: boolean; walk: boolean }
export type CommunityPlan = { id: string; label: string } & (
  | { op: 'task.patrol'; mapId: 'sprout-valley' | 'felis'; routeId: string }
  | { op: 'task.daily' | 'task.mail' }
  | { op: 'task.home'; module: 'mill'; recipe: number; quantity: number; revisit: boolean }
  | { op: 'task.home'; module: 'hatch'; revisit: boolean }
)
export type ScreenRow = {
  layout: 'row' | 'split' | 'stack' | 'card' | 'grid' | 'tabs' | 'list'
  when: string
  items: string[]
}
export function visibleScreen(rows: ScreenRow[], visible: ReadonlySet<string>) {
  return rows.filter(row => row.when === 'always' || visible.has(row.when))
}
export function screenText(template: string, data: Record<string, string | number>) {
  return template.replace(/\{([a-z0-9_]+)\}/g, (_, key) => Object.hasOwn(data, key) ? String(data[key]) : '')
}

export type RouteControls = {
  screen?: ScreenRow[] | null
  ui?: RouteUi | null
  controls: ('all' | 'clear' | 'continue' | 'retry')[]
  retry: ChestVisit['status'][]
}
export interface CommunityPanel {
  routes?: Record<string, { points?: RoutePoint[]; history?: ChestVisit[]; mesh?: boolean; error?: string }>
  program: { routine?: RouteControls | null; schemaVersion?: 1 | 2; plans?: CommunityPlan[] | null; actions: Record<string, Action>; view?: CommunityView; presets?: boolean }
  presets?: Presets
  presetRevision?: string
  entries?: CodexEntry[]
  state?: CommunityState
  revision?: string
}
export type CommunityRequest = { action: 'list' | 'refresh' } | { action: 'download'; digest: string }
  | (CommunityKey & ({ action: 'enable' | 'disable' | 'remove' | 'open' }
    | { action: 'authorizePlan'; plan: string }
    | { action: 'applyLayerUpdate'; targetDigest: string }
    | { action: 'save'; state: CommunityState; revision: string }
    | { action: 'savePresets'; state: Presets; revision: string }))

export function authorizedJob(data: CommunityPanel | CommunityList | Job, row: CommunityRow, plan: string) {
  if (!('plugin' in data)) throw new Error('community.schema')
  const binding = data.community
  if (!binding || binding.source !== row.source || binding.digest !== row.item.digest || binding.plan !== plan)
    throw new Error('community.expired')
  return data
}

export function defaults(action: Action): Args {
  return Object.fromEntries(Object.entries(action.parameters).map(([k, p]) => [k, p.default]))
}

export function initialPresets(panel: CommunityPanel): Presets {
  return Object.fromEntries(Object.entries(panel.program.actions).map(([k, action]) => [
    k, panel.presets && Object.hasOwn(panel.presets, k) ? panel.presets[k].map(args => ({ ...args })) : [defaults(action)],
  ]))
}

export function validArgs(action: Action, args: Args) {
  return Object.entries(action.parameters).every(([name, p]) => {
    const value = args[name]
    return p.type === 'boolean' ? typeof value === 'boolean' :
      typeof value === 'number' && Number.isInteger(value) && value >= p.min! && value <= p.max!
  })
}

export function initialPanel(panel: CommunityPanel): CommunityState {
  const view = panel.program.view
  if (panel.state == null) {
    if (view?.source === 'dashboard') return initialDashboard(view)
    return view?.source === 'draft' ? [Array(view.slots * view.groups.length).fill(0)] : []
  }
  if (!panel.entries || !view || view.source === 'draft') return panel.state
  const available = new Set(panel.entries.map(entry => entry.id))
  // Keep the original reference unless the next explicit save will remove stale watches.
  function current(watched: string[]) {
    const valid = watched.filter(id => available.has(id))
    return valid.length === watched.length ? watched : valid
  }
  if (view.source === 'codex') return current(panel.state as string[])

  let state = panel.state as DashboardState
  for (const { blocks } of view.tabs) for (const block of blocks) {
    if (block.kind !== 'codex') continue
    const watched = state[block.key] as string[]
    const valid = current(watched)
    if (valid === watched) continue
    if (state === panel.state) state = { ...state }
    state[block.key] = valid
  }
  return state
}

export function codexCards(rows: CodexEntry[], watched: string[], query: string, filters: Filter[], sort: string) {
  const q = query.trim().toLowerCase()
  const selected = new Set(watched)
  const cards = rows.filter(r => [r.id, r.name, r.element].some(field => field.toLowerCase().includes(q))
    && filters.every(key => ({
      owned: r.owned, unowned: !r.owned, unreached: !r.reached, needStarBond: r.needsStarBond,
      watched: selected.has(r.id), normal: !r.isVariant, variant: r.isVariant,
    })[key]))
  if (sort === 'name') cards.sort((a, b) => a.name.localeCompare(b.name, 'zh-CN'))
  if (sort === 'missing') cards.sort((a, b) => (b.skillGoal - b.skillCount) - (a.skillGoal - a.skillCount))
  return cards
}

export function copyDraft(drafts: number[][], index: number) {
  return [...drafts, [...drafts[index]]]
}

export function toggleFilter(filters: Filter[], key: Filter) {
  if (filters.includes(key)) return filters.filter(f => f !== key)
  const opposite: Partial<Record<Filter, Filter>> = {
    owned: 'unowned', unowned: 'owned', variant: 'normal', normal: 'variant',
  }
  return [...filters.filter(f => f !== opposite[key]), key]
}
