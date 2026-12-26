import type { FarmOverrides, HomeOptions, Job, PartySlots, Snapshot, Summary } from './model'
import catalog from '../../src/Games/AzurPromilia/mapCatalog.json' with { type: 'json' }

export const kinds = ['farm_shiny', 'farm', 'patrol', 'loop', 'condition', 'wait', 'daily', 'mail', 'home', 'harvest', 'smelt', 'mill', 'hatch', 'dailyChests', 'egg', 'worldLevel', 'shutdown'] as const
export type Kind = typeof kinds[number]
export type Rule = { source: string; field: string; op: string; value: string; otherwise?: boolean; or?: boolean }
export type ModuleLog = { summary: string; warnings: string[]; plugin: string; category: string; stepId: string; status: string; durationMs: number
  attemptId?: number
  completedActions?: number
  sourcePack?: Job['sourcePack']
  routeId: string; round: number; repeat: number; jobRound: number; retry: number; startedAt: string; outputs: Record<string, unknown> }
export type Report = { succeeded: number; failed: number; retries: number; excluded: number; cancelled: number
  recent?: ModuleLog[] }
export const utilityKinds = ['egg', 'dailyChests', 'home', 'daily', 'mail', 'worldLevel'] as const satisfies readonly Kind[]
const regions: { id: string; levelShape?: string; maxLevel?: number }[] = catalog.maps
export const worldMaps = regions.filter(m => m.levelShape).map(m => m.id)
export const levelNames = catalog.levels
export function worldLevels(id?: string) {
  const region = regions.find(m => m.id === id && m.levelShape)
  return region ? levelNames.slice(0, region.maxLevel).map((_, i) => i + 1) : []
}
export type Row = {
  sourcePack?: Job['sourcePack']
  targets?: string[]
  home?: Job['home']
  orders?: Job['orders']
  bindings?: Record<string, Rule>; rules?: Rule[]; alternate?: Row[]
  binding?: Rule; target?: string; when?: Rule
  smart?: boolean; soft?: number; collect?: boolean; farmRoutes?: string[]; axis?: string[]; delay?: number; cooldown?: number; dwell?: number
  deathRetryCount?: number
  id: string; kind: Kind; enabled: boolean; repeats: number; gap: number; skip: boolean
  seconds: number; map?: string; route: string; rounds: number; confirm: boolean; resume: boolean; body: Row[]
  recipes: number[]; high: boolean; quantity: number; rescan: boolean; autoVisit?: boolean; millUntilEmpty?: boolean
  sharedFarm?: boolean
  lines?: string[]; intervalSec?: number
  loopSource?: LoopSource
}
export type Plan = { id: string; name: string; rows: Row[] }
export type Library = { plans: Plan[]; selected: string }
export function packLabel(pack: Job['sourcePack']) {
  return pack && `${pack.id}@${pack.version}`
}
// The farm batch keeps its own lines and its own loop, apart from the patrol page and apart from the farm task.
/** Where a sub-task takes its loop from: its own settings, or the workflow's. */
export type LoopSource = 'task' | 'workflow'
export type FarmLoop = { rounds: number; multi: boolean; cooldownMin: number; party?: PartySlots; settings?: FarmOverrides }

export function readParty(value: unknown): PartySlots | undefined {
  if (!value || typeof value !== 'object' || Array.isArray(value)) return
  const result: PartySlots = {}
  for (const key of ['pull', 'entry', 'main'] as const) {
    const slot = (value as PartySlots)[key]
    if (typeof slot === 'number' && Number.isInteger(slot) && slot >= (key === 'main' ? 1 : 0) && slot <= 3)
      result[key] = slot
  }
  return Object.keys(result).length ? result : undefined
}
export const farmShinyRoutesKey = 'farmShiny.routes.v1'
export const farmShinyLoopKey = 'farmShiny.loop.v1'
export const defaultFarmLoop: FarmLoop = { rounds: 1, multi: false, cooldownMin: 10 }
export function farmPreferences(loop: FarmLoop, reset?: 'axis' | 'general'): FarmLoop {
  // Older versions persisted the default checkbox even when untouched.
  const { smart, delay, axis, rotation, shinyAxis, pauseOnFind: _oldPause, ...general } = loop.settings ?? {}
  const party = reset === 'axis' ? undefined : loop.party
  const saved = smart != null && reset !== 'axis'
  const { dodge_ring: legacyDodge, ...skills } = rotation ?? {}
  const main = saved ? Number(rotation?.smart_mash_main_char ?? 1) : party?.main ?? 1
  const defaults = { smart_mash_main_s: 24, smart_mash_sub_s: 5, smart_mash_main_char: main, smart_mash_chars: [main],
    ranged_pull_char: party?.pull ?? 1, ranged_pull_next_char: party?.entry ?? 1,
    low_hp_switch: false, auto_f_break: true, auto_ult_switch: false,
    ring_action: saved && legacyDodge === true ? 'dodge' : 'off' }
  const output = saved ? { smart, delay, axis, rotation: { ...defaults, ...skills } }
    : { smart: true, delay: 140, rotation: defaults }
  return { ...(reset === 'general' ? defaultFarmLoop : loop), party: undefined,
    settings: { scan: false, refreshSeconds: 15, deathRetryCount: 0, patrolLanding: true,
      findAction: 'skip', requireWorld: false, minimapScore: 0,
      ...(reset === 'general' ? {} : general), ...output, shinyAxis: reset !== 'axis' && !!shinyAxis } }
}

export const farmLoopLimits = {
  rounds: { min: 0, max: 999 },
  cooldownMin: { min: 0.5, max: 1440 },
}

export function readChecked(text: string | null): string[] {
  try {
    const ids: unknown = JSON.parse(text || '[]')
    return Array.isArray(ids) && ids.every(id => typeof id === 'string') ? [...new Set(ids)] : []
  } catch { return [] }
}

export function groundDraft(defaults: Row & { overrideRounds?: boolean }, preset?: import('./model').Route['farmOptions']) {
  return preset ? { ...defaults, smart: preset.smart, delay: preset.delay, axis: preset.axis,
    rounds: defaults.overrideRounds ? defaults.rounds : preset.rounds, deathRetryCount: preset.deathRetryCount } : defaults
}

export function readFarmSettings(raw: unknown): FarmOverrides | undefined {
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) return
  const source = raw as FarmOverrides
  const out: FarmOverrides = {}
  if (source.bossVisit && ['dailyVisit','oneVisit','routeVisit'].includes(source.bossVisit)) out.bossVisit = source.bossVisit
  if (typeof source.stationSeconds === 'number' && Number.isInteger(source.stationSeconds) &&
    source.stationSeconds >= 30 && source.stationSeconds <= 86400) out.stationSeconds = source.stationSeconds
  const range = (n: unknown, max: number): n is number => typeof n === 'number' && n >= 0 && n <= max
  if (typeof source.smart === 'boolean' && range(source.delay, 5000) && Number.isInteger(source.delay) &&
      source.delay >= 40 && (source.axis === undefined || validAxis(source.axis))) {
    out.smart = source.smart
    out.delay = source.delay
    if (source.axis) out.axis = source.axis
    if (source.rotation && typeof source.rotation === 'object' && !Array.isArray(source.rotation))
      out.rotation = source.rotation
  }
  if (source.findAction === 'off' || source.findAction === 'skip' || source.findAction === 'pause')
    out.findAction = source.findAction
  else if (typeof source.pauseOnFind === 'boolean') out.pauseOnFind = source.pauseOnFind
  for (const key of ['shinyAxis', 'scan', 'patrolLanding', 'requireWorld'] as const)
    if (typeof source[key] === 'boolean') out[key] = source[key]
  if (range(source.minimapScore, 1)) out.minimapScore = source.minimapScore
  if (range(source.refreshSeconds, 180)) out.refreshSeconds = source.refreshSeconds
  if (range(source.deathRetryCount, 2) && Number.isInteger(source.deathRetryCount)) out.deathRetryCount = source.deathRetryCount
  return Object.keys(out).length ? out : undefined
}

export function readFarmLoop(text: string | null): FarmLoop {
  try {
    const raw = JSON.parse(text || 'null')
    const { rounds, multi, cooldownMin } = { ...defaultFarmLoop, ...(raw && typeof raw === 'object' ? raw : {}) }
    const party = readParty(raw?.party)
    const settings = readFarmSettings(raw?.settings)
    return {
      ...(party && { party }), ...(settings && { settings }),
      rounds: Number.isInteger(rounds) && rounds >= farmLoopLimits.rounds.min && rounds <= farmLoopLimits.rounds.max
        ? rounds : defaultFarmLoop.rounds,
      multi: typeof multi === 'boolean' ? multi : defaultFarmLoop.multi,
      cooldownMin: typeof cooldownMin === 'number' && cooldownMin >= farmLoopLimits.cooldownMin.min &&
        cooldownMin <= farmLoopLimits.cooldownMin.max ? cooldownMin : defaultFarmLoop.cooldownMin,
    }
  } catch { return { ...defaultFarmLoop } }
}

/**
 * The loop the farm batch runs with. On its own settings it is the rounds of its page, and the refresh
 * cooldown between rounds when the lines are looped across. On the workflow's settings the task has no
 * loop of its own: one round, and the workflow repeats it.
 */
export function farmJobLoop(loop: FarmLoop, source: LoopSource): { rounds: number; intervalSec: number } {
  if (source === 'workflow') return { rounds: 1, intervalSec: 0 }
  return { rounds: loop.rounds, intervalSec: loop.multi ? Math.round(loop.cooldownMin * 60) : 0 }
}

/** The farm batch: the lines checked on its page, one batch for each map that has checked lines. */
export function farmJobs(lines: Summary[], loop: FarmLoop, mapId?: string, source: LoopSource = 'task'): Job[] {
  const byMap = new Map<string, string[]>()
  for (const line of lines)
    if (!line.previewOnly && (!mapId || line.mapId === mapId)) byMap.set(line.mapId, [...(byMap.get(line.mapId) ?? []), line.id])
  const { rounds, intervalSec } = farmJobLoop(loop, source)
  const jobs: Job[] = []
  for (const [farmMap, named] of byMap) {
    const job: Job = { plugin: 'farm_shiny', routeId: '', lines: named, farmMap, rounds, resume: false, category: 'daily' }
    if (loop.settings && lines.some(line => line.mapId === farmMap && !line.previewOnly && (line.purpose === 'farm_mixed' || line.farmStations)))
      job.farmSettings = loop.settings
    else if (loop.settings?.findAction) job.farmSettings = { findAction: loop.settings.findAction }
    if (loop.settings?.smart == null && loop.party && lines.some(line => line.mapId === farmMap && !line.previewOnly && line.lineParty))
      job.party = { ...loop.party }
    jobs.push(intervalSec > 0 ? { ...job, intervalSec } : job)
  }
  return jobs
}

type Branch = { id: string; else: boolean; rules: Rule[] }
type Step = Pick<Row, 'bindings' | 'rules' | 'binding' | 'when' | 'target' | 'id' | 'repeats' | 'gap' | 'skip' | 'seconds' | 'confirm'> & { count: number; path?: Branch[] }
export type Schedule = { plan: string; name: string; clock: string; shutdown: number; groups: { rounds: number; gap: number; steps: Step[] }[] }
export type FlowProgress = {
  id: string; plan: string; name: string; started: string; step: string; round: number; repeat: number
  finished?: string; report?: Report; done: number; total: number; skipped: number; left: number; phase: string
}
export type RecordLine = Pick<Snapshot, 'state' | 'status'> & FlowProgress
export const facilities = {
  craft: ['bench', 'studio', 12, 24], cook: ['pot', 'kitchen', 40, 48],
  smelt: ['furnace', 'foundry', 4, 7], textile: ['spinner', 'weaver', 1, 2],
} as const
export const homeModules = ['seed', 'craft', 'cook', 'smelt', 'mill', 'hatch', 'textile'] as const
export const defaultSeed = { buy: true, add: true, high: false, intervalMinutes: 120 } as const
export function revisitModules(h: HomeOptions) {
  const repeats = h.repeatModules ?? (h.repeat ? h.modules : [])
  return h.seed?.add === false ? repeats.filter(m => m !== 'seed') : repeats
}
function validHome(h: Job['home']) {
  return !!h && typeof h.harvest === 'boolean' && typeof h.repeat === 'boolean' && Array.isArray(h.modules) &&
    (h.seed === undefined || !!h.seed && typeof h.seed.buy === 'boolean' && typeof h.seed.add === 'boolean' &&
      typeof h.seed.high === 'boolean' && range(h.seed.intervalMinutes, 1, 1440)) &&
    new Set(h.modules).size === h.modules.length && h.modules.every(key => homeModules.includes(key)) &&
    (h.repeatModules === undefined || Array.isArray(h.repeatModules) && new Set(h.repeatModules).size === h.repeatModules.length &&
      h.repeatModules.every(key => homeModules.includes(key))) &&
    (Object.keys(facilities) as (keyof typeof facilities)[]).every(key => Array.isArray(h[key]) && h[key].length === 12 &&
      h[key].every((o,i) => o && range(o.recipe, -1, facilities[key][i < 8 ? 2 : 3] - 1) && range(o.quantity, 0, 500) &&
        (o.high == null || typeof o.high === 'boolean')))
}
const retired = ['harvest','smelt','mill','hatch']
export function migrateHome(rows: Row[]): Row[] {
  const removed = new Set(flatten(rows).filter(r => retired.includes(r.kind)).map(r => r.id))
  const unavailable = new Set(removed)
  function keep(items: Row[]): Row[] {
    return items.filter(r => !removed.has(r.id)).map(r => {
      const dependent = [r.binding, r.when, ...r.rules ?? [], ...Object.values(r.bindings ?? {})].some(rule => rule && unavailable.has(rule.source))
      if (dependent) for (const child of flatten([r])) unavailable.add(child.id)
      return { ...r, enabled: r.enabled && !dependent, body: keep(r.body), ...(r.alternate && { alternate: keep(r.alternate) }) }
    })
  }
  return removed.size ? keep(rows) : rows
}
export function row(kind: Kind): Row {
  const slots = () => Array.from({ length: 12 }, () => ({ recipe: -1, quantity: 0 }))
  return { id: crypto.randomUUID(), kind, ...(kind === 'farm' ? {smart:true, collect:false} : {}), enabled: kind !== 'shutdown', repeats: kind === 'loop' ? 2 : 1,
    gap: 0, skip: false, seconds: kind === 'shutdown' ? 30 : kind === 'farm' ? 90 : 10, route: '', rounds: kind === 'farm' || utilityKinds.some(k => k === kind) ? 1 : 0, confirm: false,
    ...(kind === 'home' && { home: { modules: [], harvest: false, repeat: false, repeatModules: [], seed: { ...defaultSeed }, craft: slots(), cook: slots(), smelt: slots(), textile: slots() } }),
    ...(kind === 'smelt' && { orders: Array.from({length: 12}, () => ({ recipe: -1, quantity: 0 })) }),
    ...(kind === 'worldLevel' && { map: worldMaps[0] }),
    resume: kind === 'dailyChests', body: [], recipes: [1, 2, 3, 4, 5, 6], high: false, quantity: kind === 'worldLevel' ? 1 : 0, rescan: false }
}
// The tool remembers previous targets, but only the selected map belongs to a workflow row.
export function switchWorldMap(draft: Row, map: string, levels: Record<string, number> = {}) {
  const saved = { ...levels, [draft.map!]: draft.quantity }
  return { ...draft, map, quantity: worldLevels(map).includes(saved[map]) ? saved[map] : 1, levels: saved }
}
export function seedAction(h: HomeOptions, action: 'buy' | 'add') {
  const item = row('home')
  item.home!.modules = ['seed']
  item.home!.seed = { ...h.seed ?? defaultSeed, buy: action === 'buy', add: action === 'add' }
  return item
}
export function copy(r: Row): Row {
  return copyRows([r])[0]
}
export function flatten(rows: Row[], enabledOnly = false): Row[] {
  return rows.flatMap(r => enabledOnly && !r.enabled ? [] :
    [r, ...flatten(r.body, enabledOnly), ...flatten(r.alternate ?? [], enabledOnly)])
}
export function copyRows(rows: Row[]) {
  const ids = new Map(flatten(rows).map(r => [r.id, crypto.randomUUID()]))
  const remap = (rule: Rule) => ({ ...rule, source: ids.get(rule.source) ?? rule.source })
  function clone(r: Row): Row {
    return { ...r, id: ids.get(r.id)!, body: r.body.map(clone), enabled: r.enabled && r.kind !== 'shutdown',
      ...(r.lines && { lines: [...r.lines] }),
      ...(r.home && { home: structuredClone(r.home), recipes: [...r.recipes] }),
      ...(r.orders && { orders: r.orders.map(order => ({ ...order })) }),
      ...(r.alternate && { alternate: r.alternate.map(clone) }),
      ...(r.rules && { rules: r.rules.map(remap) }),
      ...(r.bindings && { bindings: Object.fromEntries(Object.entries(r.bindings).map(([k,v]) => [k,remap(v)])) }),
      ...(r.when && { when: remap(r.when) }), ...(r.binding && { binding: remap(r.binding) }) }
  }
  return rows.map(clone)
}
function ruleShape(r: Row) {
  if (r.rules !== undefined && (!Array.isArray(r.rules) || !r.rules.length || r.rules.length > 32 || r.rules[0]?.or || r.when)) return false
  if (r.bindings !== undefined && (!r.bindings || typeof r.bindings !== 'object' || Array.isArray(r.bindings) || r.binding ||
      Object.values(r.bindings).some(v => v?.op !== 'bind'))) return false
  if (r.kind === 'condition' && (r.when || r.binding || r.bindings)) return false
  return (!r.binding || typeof r.target === 'string' && r.binding.op === 'bind') &&
    [r.binding, r.when, ...r.rules ?? [], ...Object.values(r.bindings ?? {})].every(x => x === undefined || !!x && !['loop','shutdown'].includes(r.kind) &&
      [x.source,x.field,x.op,x.value].every(s => typeof s === 'string') && (x.or === undefined || typeof x.or === 'boolean') && (x.otherwise === undefined || typeof x.otherwise === 'boolean'))
}
export const battleKeys = ['attack', 'hold', 'E', 'Q', 'R', '1', '2', '3', '4', 'Shift', 'F']
export function validAxis(axis: unknown): axis is string[] {
  return Array.isArray(axis) && axis.length > 0 && axis.length <= 48 && axis.every(key => {
    if (typeof key !== 'string') return false
    if (battleKeys.includes(key)) return true
    if (!/^wait:(?:\d+\.?\d*|\.\d+)$/.test(key)) return false
    const n = Number(key.slice(5))
    return n >= .05 && n <= 10
  })
}

function range(n: number, min: number, max: number) {
  return Number.isInteger(n) && n >= min && n <= max
}

export function validFarmOptions(r: Pick<Job, 'smart' | 'collect' | 'soft' | 'deathRetryCount' | 'axis' | 'delay' | 'cooldown' | 'dwell'>) {
  return (r.smart === undefined || typeof r.smart === 'boolean') && (r.collect === undefined || typeof r.collect === 'boolean') &&
    range(r.soft ?? 0, 0, 500) && range(r.deathRetryCount ?? 0, 0, 2) &&
    (r.axis === undefined || validAxis(r.axis)) && range(r.delay ?? 300, 180, 5000) &&
    range(r.cooldown ?? 5, 0, 180) && range(r.dwell ?? 0, 0, 600)
}

export function valid(data: Library): boolean {
  const ids = new Set<string>()
  const routeList = (list: string[]) => Array.isArray(list) && list.length <= 256 &&
    new Set(list).size === list.length && list.every(id => typeof id === 'string' && id.trim())
  function unique(id: string) {
    if (!id || typeof id !== 'string' || ids.has(id)) return false
    ids.add(id)
    return true
  }
  function rows(list: Row[], depth: number, root = false): boolean {
    return Array.isArray(list) && list.every((r, i) => r && unique(r.id) && ruleShape(r) && kinds.includes(r.kind) &&
      (r.kind === 'home' ? validHome(r.home) && r.rounds > 0 : r.home === undefined) &&
      (r.kind === 'smelt' ? Array.isArray(r.orders) && r.orders.length === 12 && r.orders.every((o, index) =>
        o && range(o.recipe, -1, index < 8 ? 3 : 6) && range(o.quantity, 0, 500)) : r.orders === undefined) &&
      (r.kind !== 'farm' || (validFarmOptions(r) && (r.farmRoutes === undefined || routeList(r.farmRoutes)))) &&
      (r.lines === undefined ? r.intervalSec === undefined : r.kind === 'farm_shiny' && routeList(r.lines) &&
        r.lines.length > 0 && (r.intervalSec === undefined || range(r.intervalSec, 0, 86400))) &&
      (r.autoVisit === undefined || (r.kind === 'hatch' && typeof r.autoVisit === 'boolean')) &&
      (r.millUntilEmpty === undefined || (r.kind === 'mill' && typeof r.millUntilEmpty === 'boolean' &&
        (!r.millUntilEmpty || (r.rounds === 1 && !r.bindings?.rounds && !(r.binding && r.target === 'rounds'))))) &&
      [r.enabled, r.skip, r.confirm, r.resume, r.high, r.rescan].every(v => typeof v === 'boolean') &&
      (r.sharedFarm === undefined || r.kind === 'farm' && typeof r.sharedFarm === 'boolean') &&
      (r.loopSource === undefined || r.loopSource === 'task' || r.loopSource === 'workflow') &&
      (r.kind !== 'egg' || r.rounds === 1 && !r.route && (!r.map || ['sprout-valley', 'felis'].includes(r.map))) &&
      (r.kind !== 'worldLevel' || r.rounds === 1 && !r.route && !r.resume &&
        worldLevels(r.map).includes(r.quantity) && !r.binding && !Object.keys(r.bindings ?? {}).length) &&
      (r.targets === undefined || r.kind === 'egg' && Array.isArray(r.targets) && r.targets.length > 0 &&
        r.targets.length <= 128 && new Set(r.targets).size === r.targets.length && r.targets.every(v => typeof v === 'string' && v.length > 0 && v.length <= 100)) &&
      (r.map === undefined || typeof r.map === 'string') && typeof r.route === 'string' && range(r.repeats, 1, r.kind === 'loop' ? 999 : 99) &&
      range(r.gap, 0, 3600) && range(r.rounds, 0, 999) && (r.kind === 'worldLevel' || range(r.quantity, 0, 99)) &&
      Array.isArray(r.recipes) && r.recipes.length > 0 && r.recipes.every(n => range(n, 0, 6)) &&
      new Set(r.recipes).size === r.recipes.length && range(r.seconds, 1, r.kind === 'farm' ? 600 : 86400) &&
      (r.kind !== 'shutdown' || (root && i === list.length - 1 && range(r.seconds, 15, 300))) &&
      (r.kind === 'condition' ? depth < 8 && rows(r.body, depth+1) && rows(r.alternate ?? [], depth+1)
        : r.alternate === undefined && (r.kind === 'loop' ? root && rows(r.body, 0) : Array.isArray(r.body) && !r.body.length)))
  }
  return Array.isArray(data?.plans) && data.plans.every(p => p && unique(p.id) && typeof p.name === 'string' && p.name.trim() && rows(p.rows, 0, true))
    && data.plans.some(p => p.id === data.selected)
}
export function branchDepth(list: Row[], target: string, depth = 0): number {
  for (const r of list) {
    const next = depth + Number(r.kind === 'condition')
    if (r.id === target || 'else:'+r.id === target) return next
    const found = branchDepth(r.body,target,next) || branchDepth(r.alternate ?? [],target,next)
    if (found) return found
  }
  return 0
}
export function insert(list: Row[], item: Row, target = ''): Row[] {
  if (target) return list.map(s => {
    if (['shutdown','loop'].includes(item.kind)) return s
    if (s.id === target && ['loop','condition'].includes(s.kind)) return { ...s, body: [...s.body,item] }
    if (s.kind === 'condition' && target === 'else:'+s.id) return { ...s, alternate: [...s.alternate ?? [],item] }
    return { ...s, body: insert(s.body,item,target), ...(s.alternate && { alternate: insert(s.alternate,item,target) }) }
  })
  if (list.at(-1)?.kind !== 'shutdown') return [...list, item]
  return item.kind === 'shutdown' ? list : [...list.slice(0, -1), item, ...list.slice(-1)]
}
export function runnable(r: Row): boolean {
  return r.enabled && (!['loop','condition'].includes(r.kind) || r.body.some(runnable) || !!r.alternate?.some(runnable))
}
export function patrolSelection(r: Row, routes: Summary[], checked: Summary[]) {
  return r.route ? routes.filter(s => s.id === r.route) : checked.filter(s => !r.map || s.mapId === r.map)
}
// Older copies lost the batch. Never substitute the current page selection, even on export.
function checkBatch(r: Row) {
  if (r.kind === 'farm_shiny' && r.sourcePack && !r.lines?.length) throw new Error('pack.routeUnavailable')
}
export function compile(plan: Plan, patrol: Job[], clock: string, routes: Summary[] = [],
  farmShiny?: { lines: Summary[]; loop: FarmLoop }) {
  const byId = new Map(routes.map(s => [s.id, s]))
  const available = new Set<string>()
  const jobs: Job[] = []
  const workflow: Schedule = { plan: plan.id, name: plan.name, clock, shutdown: 0, groups: [] }
  function step(r: Row, path: Branch[]): Step {
    const inherited = r.kind === 'patrol' && !r.route ? patrol.filter(j => !r.map || byId.get(j.routeId)?.mapId === r.map) : []
    if ([r.binding,r.when,...r.rules ?? [],...Object.values(r.bindings ?? {})].some(rule => rule && !available.has(rule.source))) throw new Error('wf.invalidVariable')
    if (r.kind !== 'wait') available.add(r.id)
    const first = jobs.length
    const base: Job = { plugin: 'rewards', routeId: '', category: 'daily', rounds: r.rounds || 1, resume: false }
    switch (r.kind) {
      case 'farm': {
        const compatible = (id: string) => {
          const line = byId.get(id)
          return !line || (!line.flight && !line.spatialVersion && (line.purpose ?? 'patrol') === 'patrol')
        }
        const selected = r.farmRoutes?.length ? r.farmRoutes : r.route ? [r.route] : patrol
          .filter(job => compatible(job.routeId)).map(job => job.routeId)
        if (!selected.every(compatible)) throw new Error('wf.missingRoutes')
        if (!selected.length) throw new Error('wf.noRoute')
        jobs.push(...selected.map(routeId => ({ ...base, plugin: 'farm' as const, routeId, fightSeconds: r.seconds,
          ...(r.sharedFarm && farmShiny?.loop.settings && { farmSettings: farmShiny.loop.settings }),
          deathRetryCount:r.deathRetryCount,
          smart:r.smart, soft:r.soft, collect:r.collect ?? (r.smart === undefined), axis: r.axis, delay: r.delay, cooldown: r.cooldown, dwell: r.dwell })))
        break
      }
      case 'farm_shiny': {
        checkBatch(r)
        if (r.lines) {
          if (!r.rounds) throw new Error('wf.farmShinyUnbounded')
          jobs.push({ ...base, plugin: 'farm_shiny', lines: [...r.lines], intervalSec: r.intervalSec,
            ...(farmShiny?.loop.settings && { farmSettings: farmShiny.loop.settings }) })
          break
        }
        // The farm batch is what its page has checked. It loops on its own settings unless the row says the
        // workflow's loop is used: then it runs one round here and the workflow repeats it.
        const batch = farmJobs(farmShiny?.lines ?? [], farmShiny?.loop ?? defaultFarmLoop, r.map, r.loopSource ?? 'task')
        if (!batch.length) throw new Error('wf.noFarmShinyLines')
        // An unbounded inner loop never finishes a step. The workflow's own repeats carry the looping.
        if ((r.loopSource ?? 'task') === 'task' && (farmShiny?.loop ?? defaultFarmLoop).rounds === 0)
          throw new Error('wf.farmShinyUnbounded')
        jobs.push(...batch)
        break
      }
      case 'patrol': {
        const list: Job[] = r.route ? [{ ...base, plugin: 'patrol', routeId: r.route, resume: r.resume }] : inherited
        if (!list.length) throw new Error('wf.noRoute')
        jobs.push(...list.map(j => ({ ...j, rounds: r.rounds || j.rounds })))
        break
      }
      case 'mail': case 'daily': jobs.push({ ...base, category: r.kind }); break
      case 'worldLevel': jobs.push({ ...base, plugin: r.kind, category: r.map!, quantity: r.quantity }); break
      case 'home':
        if (!r.home || !r.home.modules.length && !r.rescan && !r.home.harvest) throw new Error('hub.selectModule')
          if (r.home.modules.includes('seed') && r.home.seed && !r.home.seed.add && !r.home.seed.buy) throw new Error('hub.seed.select')
          jobs.push({ ...base, plugin: 'home', home: structuredClone({ ...r.home, ...(r.home.modules.includes('seed') && {seed: r.home.seed ?? defaultSeed}), repeat: false, repeatModules: revisitModules(r.home) }), recipes: [...r.recipes], rescan: r.rescan,
          quantity: r.quantity, preferHighQuality: r.high }); break
      case 'mill': jobs.push({ ...base, plugin: 'mill', recipe: r.recipes[0], recipes: r.recipes,
        quantity: r.quantity, preferHighQuality: r.high, ...(r.millUntilEmpty && { millUntilEmpty: true, rounds: 1 }) }); break
      case 'smelt': jobs.push({ ...base, plugin: 'smelt', orders: r.orders }); break
      case 'harvest': jobs.push({ ...base, plugin: 'harvest' }); break
      case 'egg': jobs.push({ ...base, plugin: 'egg', rounds: 1, category: r.map || 'sprout-valley',
        targets: r.targets, rescan: r.rescan }); break
      case 'dailyChests': jobs.push({ ...base, plugin: 'daily-chests', routeId: r.route, category: r.map ?? '', resume: r.resume }); break
      case 'hatch': jobs.push({ ...base, plugin: 'hatch', rescan: r.rescan, ...(r.autoVisit && { autoVisit: true }) }); break
      case 'wait': break
      default: throw new Error('error.job')
    }
    // A single row may expand into several jobs, including dynamically selected routes.
    if (r.sourcePack) for (let i = first; i < jobs.length; i++) jobs[i].sourcePack = r.sourcePack
    return { ...(path.length && { path }), ...(r.bindings && { bindings: r.bindings }), ...(r.rules && { rules: r.rules }),
      ...(r.binding && { binding: r.binding, target: r.target }), ...(r.when && { when: r.when }), id: r.id, count: jobs.length - first, repeats: r.repeats, gap: r.gap, skip: r.skip,
      confirm: r.kind === 'patrol' && r.confirm, seconds: r.kind === 'wait' ? r.seconds : 0 }
  }
  function emit(list: Row[], path: Branch[] = []): Step[] {
    return list.filter(runnable).flatMap(r => {
      if (r.kind !== 'condition') return [step(r,path)]
      if (!r.rules?.length || r.rules.some(rule => !available.has(rule.source))) throw new Error('wf.invalidVariable')
      const branch = { id: r.id, rules: r.rules }
      const before = new Set(available)
      const yes = emit(r.body,[...path,{ ...branch, else: false }])
      const added = [...available].filter(id => !before.has(id))
      for (const id of added) available.delete(id)
      const no = emit(r.alternate ?? [],[...path,{ ...branch, else: true }])
      for (const id of added) available.add(id)
      return [...yes,...no]
    })
  }
  for (const r of plan.rows.filter(runnable)) {
    if (r.kind === 'shutdown') { workflow.shutdown = r.seconds; continue }
    const loop = r.kind === 'loop'
    const steps = emit(loop ? r.body : [r])
    workflow.groups.push({ rounds: loop ? r.repeats : 1, gap: loop ? r.gap : 0, steps })
  }
  if (!workflow.groups.length) throw new Error(workflow.shutdown ? 'wf.powerOnly' : 'wf.noTasks')
  return { jobs, workflow }
}

// Compile once for both the confirmation and the ZIP. Keep only the shared loop parameters.
export function playlistForExport(plan: Plan, patrol: Job[], routes: Summary[], lines: Summary[],
  { rounds, multi, cooldownMin }: FarmLoop) {
  const { jobs } = compile(plan, patrol, '', routes, { lines, loop: { rounds, multi, cooldownMin } })
  const byId = new Map(routes.map(route => [route.id, route]))
  // Match RoutePurpose.Named and the order in which the pack assigns filenames.
  const ids = new Set(jobs.flatMap(job => job.plugin === 'farm_shiny' ? job.lines ?? [] :
    job.plugin === 'patrol' || job.plugin === 'farm' ? [job.routeId] : []))
  const included = [...ids].map(id => {
    const route = byId.get(id)
    if (!route) throw new Error('wf.missingRoutes')
    return route
  })
  return { jobs, routes: included }
}

export function fromJob(job: Job): Row {
  const kind = job.plugin === 'rewards' ? (job.category === 'mail' ? 'mail' : 'daily') :
    job.plugin === 'daily-chests' ? 'dailyChests' : job.plugin
  const item = row(kind)
  return { ...item, enabled: !job.loop, seconds: job.fightSeconds ?? item.seconds,
    ...(kind === 'farm_shiny' && (job.sourcePack ? { lines: job.lines?.slice(), intervalSec: job.intervalSec }
      : { map: job.farmMap, loopSource: 'task' as const })),
    ...(job.sourcePack && { sourcePack: job.sourcePack }),
    ...(kind === 'farm' && job.farmSettings && { sharedFarm: true }),
    ...(kind === 'egg' && { map: job.category, targets: job.targets }),
    ...((kind === 'worldLevel' || kind === 'dailyChests' && job.category) && { map: job.category }),
    ...(job.home && { home: structuredClone(job.home) }),
    ...(job.orders && { orders: job.orders }),
    deathRetryCount:job.deathRetryCount,
    smart:job.smart, soft:job.soft, collect:job.collect, axis: job.axis, delay: job.delay, cooldown: job.cooldown, dwell: job.dwell, route: kind === 'farm_shiny' ? '' : job.routeId || '', rounds: job.rounds, resume: job.resume,
    recipes: job.recipes ?? (job.recipe == null ? item.recipes : [job.recipe]),
    ...(job.millUntilEmpty && { millUntilEmpty: true }),
    high: !!job.preferHighQuality, quantity: job.quantity ?? 0, rescan: !!job.rescan, ...(job.autoVisit && { autoVisit: true }) }
}

export function appendJobs(data: Library, jobs: Job[]): Library {
  // The page submits one selection split by map. A single dynamic row keeps its rounds together.
  const items = jobs.length > 1 && jobs.every(job => job.plugin === 'farm_shiny' && !job.sourcePack)
    ? [{ ...jobs[0], farmMap: undefined }] : jobs
  return { ...data, plans: data.plans.map(plan => plan.id !== data.selected ? plan : {
    ...plan, rows: items.reduce((rows, job) => insert(rows, fromJob(job)), plan.rows)
  }) }
}

export type WorkflowFile = { format: 'apap-next.workflow'; version: 1 | 2 | 3; plan: Plan; clock: string }
export const maxWorkflowBytes = 2 * 1024 * 1024
export function workflowFile(plan: Plan, clock: string): WorkflowFile {
  // Provenance is local. Older readers reject unknown row fields, including inside branches.
  function shared(item: Row): Row {
    checkBatch(item)
    const { sourcePack: _sourcePack, ...r } = item
    Reflect.deleteProperty(r, 'hard')
    return { ...r, body: r.body.map(shared), ...(r.alternate && { alternate: r.alternate.map(shared) }) }
  }
  const rows = flatten(plan.rows)
  const version = rows.some(r => r.kind === 'condition' || r.rules || r.bindings) ? 3 : rows.some(r => r.binding || r.when) ? 2 : 1
  if (rows.some(r => r.sourcePack || "hard" in r)) plan = { ...plan, rows: plan.rows.map(shared) }
  return { format: 'apap-next.workflow', version, plan, clock }
}

export function readWorkflow(text: string, plans: Plan[]) {
  let file: WorkflowFile
  try { file = JSON.parse(text) }
  catch { throw new Error('wf.badFile') }
  if (file?.format !== 'apap-next.workflow' || ![1,2,3].includes(file.version) ||
      typeof file.clock !== 'string' || (file.clock && !/^([01]\d|2[0-3]):[0-5]\d$/.test(file.clock)) ||
      !file.plan || !valid({ plans: [file.plan], selected: file.plan.id })) throw new Error('wf.badFile')
  const source = file.plan
  const fields = new Set([...Object.keys(row('wait')), 'home', 'lines', 'intervalSec', 'loopSource', 'autoVisit', 'millUntilEmpty', 'sharedFarm', 'orders', 'map', 'targets', 'smart', 'soft', 'hard', 'collect', 'farmRoutes', 'axis', 'delay', 'cooldown', 'dwell', 'deathRetryCount', 'when', 'binding', 'target', 'alternate', 'bindings', 'rules'])
  const all = flatten(source.rows)
  if (all.some(r => Object.keys(r).some(key => !fields.has(key)))) throw new Error('wf.badFile')
  for (const r of all) Reflect.deleteProperty(r, 'hard')
  if (workflowFile(source, file.clock).version !== file.version) throw new Error('wf.badFile')
  const base = source.name.trim()
  let name = base
  for (let i = 2; plans.some(p => p.name === name); i++) name = base + ' (' + i + ')'
  return {
    plan: { id: crypto.randomUUID(), name, rows: copyRows(migrateHome(source.rows)) },
    clock: file.clock,
    disarmed: source.rows.some(r => r.kind === 'shutdown' && r.enabled),
  }
}
