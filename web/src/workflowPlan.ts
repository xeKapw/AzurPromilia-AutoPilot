import type { FarmAxis, FarmOverrides, HomeOptions, Job, PartySlots, Snapshot, Summary } from './model'
import { routesFor } from './routes.ts'
import catalog from '../../src/Games/AzurPromilia/mapCatalog.json' with { type: 'json' }
import kiboRules from '../../src/Plugins/KiboRelease/kiboReleaseRules.json' with { type: 'json' }

export const kinds = ['farm_shiny', 'farm', 'patrol', 'loop', 'condition', 'wait', 'daily', 'mail', 'home', 'harvest', 'smelt', 'mill', 'hatch', 'dailyChests', 'egg', 'worldLevel', 'kiboRelease', 'duel', 'shutdown'] as const
export type Kind = typeof kinds[number]
export type Rule = { source: string; field: string; op: string; value: string; otherwise?: boolean; or?: boolean }
export type ModuleLog = { summary: string; warnings: string[]; plugin: string; category: string; stepId: string; status: string; durationMs: number
  attemptId?: number
  completedActions?: number
  sourcePack?: Job['sourcePack']
  routeId: string; round: number; repeat: number; jobRound: number; retry: number; startedAt: string; outputs: Record<string, unknown> }
export type Report = { succeeded: number; failed: number; retries: number; excluded: number; cancelled: number
  recent?: ModuleLog[] }
export const utilityKinds = ['egg', 'dailyChests', 'home', 'daily', 'mail', 'worldLevel', 'kiboRelease', 'duel'] as const satisfies readonly Kind[]
export const duelModes = ['matches', 'win', 'map', 'daily', 'weekly'] as const
export const defaultDuel = { fill: false, replace: true, claim: false, lossLimit: 2 }
const regions: { id: string; levelShape?: string; maxLevel?: number }[] = catalog.maps
export const worldMaps = regions.filter(m => m.levelShape).map(m => m.id)
export const defaultKiboWhitelist: string[] = kiboRules.defaultWhitelist
export const levelNames = catalog.levels
export function worldLevels(id?: string) {
  const region = regions.find(m => m.id === id && m.levelShape)
  return region ? levelNames.slice(0, region.maxLevel).map((_, i) => i + 1) : []
}
export type Row = {
  community?: Job['community']
  duelMode?: string
  duel?: Job['duel']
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
  // Local selections can span maps. Imported playlist lines are a single, ordered engine batch.
  routeIds?: string[]; lines?: string[]; intervalSec?: number
  loopSource?: LoopSource | 'custom'
}
// Plan edits preserve this symbol. Only the local library saves the notice, outside the plan.
export const homeMigration = Symbol('homeMigration')
export type Plan = { id: string; name: string; rows: Row[]; [homeMigration]?: { removed: Kind[]; disabled: Kind[] } }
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
// The legacy key is shared with route files. Only E and R have recovery time.
export function skillRecovery(raw?: unknown) {
  const rows = raw as Record<number, { e?: number; r?: number }> | undefined
  function seconds(value: unknown, fallback: number) {
    const n = typeof value === 'string' && value.trim() ? Number(value) : value
    return typeof n === 'number' && Number.isFinite(n) ? Math.max(0, Math.min(n, 10)) : fallback
  }
  return Object.fromEntries([1, 2, 3].map(slot => [slot, {
    e: seconds(rows?.[slot]?.e, 2), r: seconds(rows?.[slot]?.r, 5),
  }]))
}
export function farmAxis({ smart, delay, axis, rotation }: Partial<FarmAxis> = {}, party?: PartySlots): FarmAxis {
  const saved = smart != null
  const { dodge_ring: legacyDodge, skill_cooldowns: recovery, ...skills } = rotation ?? {}
  const main = saved ? Number(rotation?.smart_mash_main_char ?? 1) : party?.main ?? 1
  const defaults = { smart_mash_main_s: 18, smart_mash_sub_s: 5, smart_mash_main_char: main, smart_mash_chars: [main],
    ranged_pull_char: party?.pull ?? 1, ranged_pull_next_char: party?.entry ?? 1,
    low_hp_switch: false, auto_f_break: true, auto_ult_switch: false,
    skill_cooldowns: skillRecovery(saved ? recovery : undefined),
    ring_action: !saved ? 'guard' : legacyDodge === true ? 'dodge' : 'off' }
  return saved ? { smart, delay: delay ?? 140, ...(axis && { axis }), rotation: { ...defaults, ...skills } }
    : { smart: true, delay: 140, rotation: defaults }
}
export function farmPreferences(loop: FarmLoop, reset?: 'axis' | 'general'): FarmLoop {
  // Retired walking switches may still be present in saved queues.
  const { smart, delay, axis, rotation, shinyAxis, bossAxis, preferRouteAxis, pauseOnFind: oldPause,
    scan: _scan, refreshSeconds: _refresh, ...general } = loop.settings ?? {}
  const output = reset === 'axis' ? farmAxis() : farmAxis({ smart, delay, axis, rotation }, loop.party)
  return { ...(reset === 'general' ? defaultFarmLoop : loop), party: undefined,
    settings: { deathRetryCount: 0, patrolLanding: true, bossVisit: 'dailyVisit', fullSearch: true, verifyTeam: false, ignoreErrors: false,
      findAction: reset !== 'general' && oldPause === true ? 'pause' : 'skip', requireWorld: true, minimapScore: 0,
      ...(reset === 'general' ? {} : general), ...output, shinyAxis: reset !== 'axis' && !!shinyAxis,
      ...(reset !== 'axis' && bossAxis && { bossAxis: farmAxis(bossAxis) }),
      ...(reset !== 'axis' && preferRouteAxis && { preferRouteAxis }) } }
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

export function readFarmAxis(raw: unknown): FarmAxis | undefined {
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) return
  const { smart, delay, axis, rotation } = raw as FarmAxis
  if (typeof smart !== 'boolean' || !range(delay, 40, 5000) || axis !== undefined && !validAxis(axis)) return
  return { smart, delay, ...(axis && { axis }),
    ...(rotation && typeof rotation === 'object' && !Array.isArray(rotation) && { rotation }) }
}

export function readFarmSettings(raw: unknown): FarmOverrides | undefined {
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) return
  const source = raw as FarmOverrides
  const out: FarmOverrides = {}
  if (source.bossVisit && ['dailyVisit','oneVisit','routeVisit'].includes(source.bossVisit)) out.bossVisit = source.bossVisit
  if (typeof source.stationSeconds === 'number' && Number.isInteger(source.stationSeconds) &&
    source.stationSeconds >= 30 && source.stationSeconds <= 86400) out.stationSeconds = source.stationSeconds
  const range = (n: unknown, max: number): n is number => typeof n === 'number' && n >= 0 && n <= max
  const normal = readFarmAxis(source)
  if (normal) {
    Object.assign(out, normal)
    const boss = readFarmAxis(source.bossAxis)
    if (boss) out.bossAxis = boss
  }
  if (source.findAction === 'off' || source.findAction === 'skip' || source.findAction === 'pause')
    out.findAction = source.findAction
  else if (typeof source.pauseOnFind === 'boolean') out.pauseOnFind = source.pauseOnFind
  for (const key of ['shinyAxis', 'preferRouteAxis', 'scan', 'patrolLanding', 'requireWorld', 'fullSearch', 'verifyTeam', 'ignoreErrors'] as const)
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

/** Keep page combat settings even when a step owns the selection and the loop. */
export function farmJobs(lines: Summary[], loop: FarmLoop, mapId?: string,
  source: LoopSource | Pick<Row, 'rounds' | 'intervalSec'> = 'task'): Job[] {
  const byMap = new Map<string, string[]>()
  for (const line of lines)
    if (!line.previewOnly && (!mapId || line.mapId === mapId)) byMap.set(line.mapId, [...(byMap.get(line.mapId) ?? []), line.id])
  const { rounds, intervalSec = 0 } = typeof source === 'string' ? farmJobLoop(loop, source) : source
  const jobs: Job[] = []
  for (const [farmMap, named] of byMap) {
    const job: Job = { plugin: 'farm_shiny', routeId: '', lines: named, farmMap, rounds, resume: false, category: 'daily' }
    // MixedRoute.Upgrade also executes spatial S lines as mixed stations.
    if (loop.settings && lines.some(line => line.mapId === farmMap && !line.previewOnly &&
      (line.purpose === 'farm_mixed' || line.farmStations || (line.purpose === 'farm_shiny' && line.spatialVersion === 1))))
      job.farmSettings = loop.settings
    else if (loop.settings?.findAction || loop.settings?.fullSearch === false || loop.settings?.verifyTeam || loop.settings?.ignoreErrors)
      job.farmSettings = {
        ...(loop.settings.findAction && { findAction: loop.settings.findAction }),
        ...(loop.settings.fullSearch === false && { fullSearch: false }),
        ...(loop.settings.verifyTeam && { verifyTeam: true }),
        ...(loop.settings.ignoreErrors && { ignoreErrors: true }),
      }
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
export function migrateHome(rows: Row[]): Pick<Plan, 'rows' | typeof homeMigration> {
  const old = flatten(rows).filter(r => retired.includes(r.kind))
  if (!old.length) return { rows }
  const removed = new Set(old.map(r => r.id))
  const disabled: Kind[] = []
  const unavailable = new Set(removed)
  function keep(items: Row[]): Row[] {
    return items.filter(r => !removed.has(r.id)).map(r => {
      const dependent = [r.binding, r.when, ...r.rules ?? [], ...Object.values(r.bindings ?? {})].some(rule => rule && unavailable.has(rule.source))
      if (dependent) {
        if (r.enabled) disabled.push(r.kind)
        for (const child of flatten([r])) unavailable.add(child.id)
      }
      return { ...r, enabled: r.enabled && !dependent, body: keep(r.body), ...(r.alternate && { alternate: keep(r.alternate) }) }
    })
  }
  return { rows: keep(rows), [homeMigration]: { removed: old.map(r => r.kind), disabled } }
}
// Persist unread changes separately from the plans shared with other clients.
export function serializeLibrary({ plans, selected }: Library) {
  const pending = plans.flatMap(p => p[homeMigration] ? [[p.id, p[homeMigration]]] : [])
  return JSON.stringify({ plans, selected, importedQueue: true,
    pendingHome: pending.length ? Object.fromEntries(pending) : undefined })
}
export function parseLibrary(raw: string) {
  const data: Library & { importedQueue?: boolean; pendingHome?: Record<string, Plan[typeof homeMigration]> } = JSON.parse(raw)
  if (!valid(data)) throw new Error('queue.damaged')
  const { plans, selected, importedQueue, pendingHome } = data
  for (const plan of plans) {
    Object.assign(plan, migrateHome(plan.rows))
    const saved = pendingHome && !Array.isArray(pendingHome) && pendingHome[plan.id]
    if (!plan[homeMigration] && saved && Array.isArray(saved.removed) && saved.removed.length &&
        saved.removed.every(k => retired.includes(k)) && Array.isArray(saved.disabled) &&
        saved.disabled.every(k => kinds.includes(k) && !retired.includes(k) && k !== 'shutdown' && k !== 'loop'))
      plan[homeMigration] = { removed: saved.removed, disabled: saved.disabled }
  }
  return { plans, selected, importedQueue }
}
export function needsGrantStorage(data: Library) {
  return data.plans.some(p => flatten(p.rows).some(r => r.community))
}
// A damaged current library must never fall back to an older executable plan.
export function restoreLibrary(current: string | null, legacy: string | null) {
  if (current !== null) return { data: parseLibrary(current) }
  if (legacy === null) return {}
  const data = parseLibrary(legacy)
  // Preserve the original queue migration flag and pending home notices verbatim.
  return { data, migrate: needsGrantStorage(data) ? legacy : undefined }
}

export function dismissMigration({ plans, selected }: Library): Library {
  return { selected, plans: plans.map(p => {
    if (p.id !== selected) return p
    const { [homeMigration]: _changes, ...plan } = p
    return plan
  }) }
}
export function row(kind: Kind): Row {
  const slots = () => Array.from({ length: 12 }, () => ({ recipe: -1, quantity: 0 }))
  return { id: crypto.randomUUID(), kind, ...(kind === 'farm' ? {smart:true, collect:false} : {}), enabled: kind !== 'shutdown', repeats: kind === 'loop' ? 2 : 1,
    gap: 0, skip: false, seconds: kind === 'shutdown' ? 30 : kind === 'farm' ? 90 : 10, route: '', rounds: kind === 'farm' || utilityKinds.some(k => k === kind) ? 1 : 0, confirm: false,
    ...(kind === 'home' && { home: { modules: [], harvest: false, repeat: false, repeatModules: [], seed: { ...defaultSeed }, craft: slots(), cook: slots(), smelt: slots(), textile: slots() } }),
    ...(kind === 'smelt' && { orders: Array.from({length: 12}, () => ({ recipe: -1, quantity: 0 })) }),
    ...(kind === 'worldLevel' && { map: worldMaps[0] }),
    ...(kind === 'kiboRelease' && { targets: [...defaultKiboWhitelist] }),
    ...(kind === 'duel' && { duelMode: 'matches', duel: { ...defaultDuel } }),
    resume: kind === 'dailyChests', body: [], recipes: [1, 2, 3, 4, 5, 6], high: false, quantity: kind === 'worldLevel' || kind === 'duel' ? 1 : 0, rescan: false }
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
/** A saved plan by its ID or its exact name. Names may repeat, so never pick one of several. */
export function findPlan(plans: Plan[], key: string) {
  const named = plans.filter(p => p.name.trim() === key)
  const plan = plans.find(p => p.id === key) ?? named[0]
  if (!plan) throw new Error('cli.notFound')
  if (plan.id !== key && named.length > 1) throw new Error('cli.duplicate')
  return plan
}
/** What would leave a run waiting for somebody at the screen. */
export function attendedIssue(plan: Plan) {
  const rows = flatten(plan.rows.filter(runnable), true)
  return rows.some(r => r.kind === 'shutdown') ? 'cli.shutdown' :
    rows.some(r => r.kind === 'patrol' && r.confirm) ? 'cli.confirm' : ''
}
export function copyRows(rows: Row[]) {
  const all = flatten(rows)
  if (all.some(r => r.community)) throw new Error('community.flowLocked')
  const ids = new Map(all.map(r => [r.id, crypto.randomUUID()]))
  const remap = (rule: Rule) => ({ ...rule, source: ids.get(rule.source) ?? rule.source })
  function clone(r: Row): Row {
    return { ...r, id: ids.get(r.id)!, body: r.body.map(clone), enabled: r.enabled && r.kind !== 'shutdown',
      ...(r.lines && { lines: [...r.lines] }),
      ...(r.duel && { duel: { ...r.duel } }),
      ...(r.routeIds && { routeIds: [...r.routeIds] }),
      ...(r.farmRoutes && { farmRoutes: [...r.farmRoutes] }),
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

export function validDuel(mode: string | undefined, quantity: number | undefined, options: Job['duel']) {
  if (!duelModes.some(m => m === mode) || !range(quantity ?? 0, 1, 99)) return false
  if (options === undefined) return true
  return !!options && Object.keys(options).every(key => Object.hasOwn(defaultDuel, key)) &&
    [options.fill, options.replace, options.claim].every(flag => typeof flag === 'boolean') &&
    range(options.lossLimit, 1, 9) && (mode === 'map' || !options.claim && options.lossLimit === defaultDuel.lossLimit)
}

function validDuelRow(r: Row) {
  return r.rounds === 1 && !r.route && !r.resume && r.intervalSec === undefined && !r.binding &&
    !Object.keys(r.bindings ?? {}).length && validDuel(r.duelMode, r.quantity, r.duel)
}

export function validFarmOptions(r: Pick<Job, 'smart' | 'collect' | 'soft' | 'deathRetryCount' | 'axis' | 'delay' | 'cooldown' | 'dwell'>) {
  return (r.smart === undefined || typeof r.smart === 'boolean') && (r.collect === undefined || typeof r.collect === 'boolean') &&
    range(r.soft ?? 0, 0, 500) && range(r.deathRetryCount ?? 0, 0, 2) &&
    (r.axis === undefined || validAxis(r.axis)) && range(r.delay ?? 300, 180, 5000) &&
    range(r.cooldown ?? 5, 0, 180) && range(r.dwell ?? 0, 0, 600)
}

function validCommunity(r: Row) {
  const c = r.community
  if (c === undefined) return true
  return !!c && (c.source === 'local' || c.source === 'hub') &&
    [c.id, c.version, c.plan, c.digest, c.grant].every(v => typeof v === 'string' && v.length > 0) &&
    /^[a-f0-9]{32}$/.test(c.grant) && /^[a-f0-9]{64}$/.test(c.digest) &&
    !r.sourcePack && !r.routeIds && !r.lines && !r.map && !r.resume &&
    r.rounds === 1 && r.repeats === 1 && !r.gap && !r.binding && !r.bindings && !r.target &&
    (r.kind === 'patrol' ? /^builtin-[a-f0-9]{12}$/.test(r.route) :
      !r.route && (r.kind === 'daily' || r.kind === 'mail' || r.kind === 'home' &&
        r.home?.modules?.length === 1 && ['mill', 'hatch'].includes(r.home.modules[0])))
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
    return Array.isArray(list) && list.every((r, i) => r && unique(r.id) && validCommunity(r) && ruleShape(r) && kinds.includes(r.kind) &&
      (r.kind === 'home' ? validHome(r.home) && r.rounds > 0 : r.home === undefined) &&
      (r.kind === 'smelt' ? Array.isArray(r.orders) && r.orders.length === 12 && r.orders.every((o, index) =>
        o && range(o.recipe, -1, index < 8 ? 3 : 6) && range(o.quantity, 0, 500)) : r.orders === undefined) &&
      (r.kind !== 'farm' || (validFarmOptions(r) && (r.farmRoutes === undefined || routeList(r.farmRoutes)))) &&
      (r.routeIds === undefined || (r.kind === 'farm_shiny' || r.kind === 'patrol') && !r.sourcePack &&
        !r.route && !r.map && !r.lines && routeList(r.routeIds) && r.routeIds.length > 0) &&
      (r.lines === undefined || r.kind === 'farm_shiny' && routeList(r.lines) && r.lines.length > 0) &&
      (r.intervalSec === undefined || (r.lines || r.loopSource === 'custom') && range(r.intervalSec, 0, 86400)) &&
      (r.autoVisit === undefined || (r.kind === 'hatch' && typeof r.autoVisit === 'boolean')) &&
      (r.millUntilEmpty === undefined || (r.kind === 'mill' && typeof r.millUntilEmpty === 'boolean' &&
        (!r.millUntilEmpty || (r.rounds === 1 && !r.bindings?.rounds && !(r.binding && r.target === 'rounds'))))) &&
      [r.enabled, r.skip, r.confirm, r.resume, r.high, r.rescan].every(v => typeof v === 'boolean') &&
      (r.sharedFarm === undefined || r.kind === 'farm' && typeof r.sharedFarm === 'boolean') &&
      (r.loopSource === undefined || r.loopSource === 'task' || r.loopSource === 'workflow' ||
        r.loopSource === 'custom' && r.kind === 'farm_shiny' && !r.lines && !r.sourcePack && r.rounds > 0) &&
      (r.kind !== 'egg' || r.rounds === 1 && !r.route && (!r.map || ['sprout-valley', 'felis'].includes(r.map))) &&
      (r.kind !== 'worldLevel' || r.rounds === 1 && !r.route && !r.resume &&
        worldLevels(r.map).includes(r.quantity) && !r.binding && !Object.keys(r.bindings ?? {}).length) &&
      (r.kind === 'duel' ? validDuelRow(r) : r.duelMode === undefined && r.duel === undefined) &&
      (r.targets === undefined || (r.kind === 'egg' || r.kind === 'kiboRelease') && Array.isArray(r.targets) && r.targets.length > 0 &&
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
export function fixedRoutes(r: Row) {
  return r.routeIds ?? r.lines ?? (r.route ? [r.route] : undefined)
}
export function workflowSelection(r: Row, routes: Summary[], checked: Summary[]) {
  const ids = fixedRoutes(r)
  if (!ids && r.sourcePack) return []
  if (!ids) return checked.filter(s => !r.map || s.mapId === r.map)
  const catalog = new Map(routes.map(s => [s.id, s]))
  return ids.map(id => catalog.get(id)).filter((s): s is Summary => !!s && !s.previewOnly)
}
export function routeIssue(r: Row, available: Summary[]) {
  const fixed = fixedRoutes(r)
  if (!fixed) return ''
  if (!fixed.length) return 'wf.chooseRoutes'
  if (fixed.length > 256) return 'wf.routeLimit'
  if (new Set(fixed).size !== fixed.length) return 'wf.missingRoutes'
  return workflowSelection(r, available, []).length === fixed.length ? '' : 'wf.missingRoutes'
}
// Older copies lost the batch. Never substitute the current page selection, even on export.
function checkBatch(r: Row) {
  if (r.kind === 'farm_shiny' && r.sourcePack && !r.lines?.length) throw new Error('pack.routeUnavailable')
}
export function invalidInfiniteFarm(rows: Row[], page: FarmLoop) {
  const last = rows.filter(runnable).at(-1)
  return flatten(rows, true).some(r => r.kind === 'farm_shiny' && !r.lines &&
    (r.loopSource ?? 'task') === 'task' && page.rounds === 0 &&
    (r !== last || r.repeats !== 1 || r.bindings?.rounds || r.binding && r.target === 'rounds'))
}
export function compile(plan: Plan, patrol: Job[], clock: string, routes: Summary[] = [],
  farmShiny?: { lines: Summary[]; loop: FarmLoop }) {
  if (!flatten(plan.rows).every(validCommunity)) throw new Error('community.flowLocked')
  const page = farmShiny?.loop ?? defaultFarmLoop
  if (invalidInfiniteFarm(plan.rows, page)) throw new Error('wf.farmShinyUnbounded')
  const byId = new Map(routes.map(s => [s.id, s]))
  const available = new Set<string>()
  const jobs: Job[] = []
  const workflow: Schedule = { plan: plan.id, name: plan.name, clock, shutdown: 0, groups: [] }
  function step(r: Row, path: Branch[]): Step {
    if ([r.binding,r.when,...r.rules ?? [],...Object.values(r.bindings ?? {})].some(rule => rule && !available.has(rule.source))) throw new Error('wf.invalidVariable')
    if (r.kind !== 'wait') available.add(r.id)
    const first = jobs.length
    const base: Job = { plugin: 'rewards', routeId: '', category: r.community ? '' : 'daily',
      ...(r.community && { community: r.community }), rounds: r.rounds || 1, resume: false }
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
        const source = r.loopSource ?? 'task'
        const lines = farmShiny?.lines ?? []
        const catalog = r.routeIds ? routesFor(routes.length ? routes : lines, 'farm_shiny') : []
        if (r.routeIds) {
          const issue = routeIssue(r, catalog)
          if (issue) throw new Error(issue)
        }
        const selected = r.routeIds ? workflowSelection(r, catalog, []) : lines
        const batch = farmJobs(selected, page, r.map, source === 'custom' ? r : source)
        if (!batch.length) throw new Error('wf.noFarmShinyLines')
        if (source === 'custom' && !r.rounds) throw new Error('wf.specifyRounds')
        jobs.push(...batch)
        break
      }
      case 'patrol': {
        if (r.routeIds) {
          const issue = routeIssue(r, routesFor(routes, 'patrol'))
          if (issue) throw new Error(issue)
        }
        const list: Job[] = fixedRoutes(r)?.map(routeId => ({ ...base, plugin: 'patrol', routeId, resume: r.resume }))
          ?? patrol.filter(j => !r.map || byId.get(j.routeId)?.mapId === r.map)
        if (!list.length) throw new Error('wf.noRoute')
        jobs.push(...list.map(j => ({ ...j, rounds: r.rounds || j.rounds })))
        break
      }
      case 'mail': case 'daily': jobs.push({ ...base, category: r.kind }); break
      case 'worldLevel': jobs.push({ ...base, plugin: r.kind, category: r.map!, quantity: r.quantity }); break
      case 'kiboRelease': jobs.push({ ...base, plugin: 'kiboRelease', quantity: r.quantity || 10, rounds: r.rounds, ...(r.targets?.length && { targets: r.targets }) }); break
      case 'duel':
        if (!validDuelRow(r)) throw new Error('error.job')
        jobs.push({ ...base, plugin: r.kind, category: r.duelMode!, quantity: r.quantity, ...(r.duel && { duel: { ...r.duel } }) })
        break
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
  if (flatten(plan.rows).some(r => r.community)) throw new Error('community.flowLocked')
  const { jobs } = compile(plan, patrol, '', routes, { lines, loop: { rounds, multi, cooldownMin } })
  if (jobs.some(j => j.community)) throw new Error('community.flowLocked')
  if (jobs.some(j => j.rounds === 0)) throw new Error('wf.infiniteExport')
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
      : { ...(job.lines?.length ? { routeIds: [...job.lines] } : { map: job.farmMap }), loopSource: 'task' as const })),
    ...(job.community && { community: { ...job.community } }),
    ...(job.sourcePack && { sourcePack: job.sourcePack }),
    ...(kind === 'farm' && job.farmSettings && { sharedFarm: true }),
    ...(kind === 'egg' && { map: job.category, targets: job.targets }),
    ...(kind === 'kiboRelease' && job.targets?.length && { targets: job.targets }),
    ...(kind === 'duel' && { duelMode: job.category, duel: job.duel ? { ...job.duel } : undefined,
      ...(job.intervalSec && { intervalSec: job.intervalSec }) }),
    ...((kind === 'worldLevel' || kind === 'dailyChests' && job.category) && { map: job.category }),
    ...(job.home && { home: structuredClone({ ...job.home, seed: job.home.seed ?? undefined }) }),
    ...(job.orders && { orders: job.orders }),
    deathRetryCount:job.deathRetryCount,
    smart:job.smart, soft:job.soft, collect:job.collect, axis: job.axis, delay: job.delay, cooldown: job.cooldown, dwell: job.dwell, route: kind === 'farm_shiny' ? '' : job.routeId || '', rounds: job.rounds, resume: job.resume,
    recipes: job.recipes ?? (job.recipe == null ? item.recipes : [job.recipe]),
    ...(job.millUntilEmpty && { millUntilEmpty: true }),
    high: !!job.preferHighQuality, quantity: job.quantity ?? 0, rescan: !!job.rescan, ...(job.autoVisit && { autoVisit: true }) }
}

export function appendJobs(data: Library, jobs: Job[]): Library {
  // Only combine pieces of one page selection. Separate batches keep their own settings.
  const combined = jobs.length > 1 && new Set(jobs.map(j => j.farmMap)).size === jobs.length &&
    jobs.every(j => j.plugin === 'farm_shiny' && !j.sourcePack && j.farmMap && j.lines?.length &&
      j.rounds === jobs[0].rounds && j.intervalSec === jobs[0].intervalSec) ? jobs.flatMap(j => j.lines!) : []
  const items = combined.length && combined.length <= 256 ? [{ ...jobs[0], lines: combined, farmMap: undefined }] : jobs
  return { ...data, plans: data.plans.map(plan => plan.id !== data.selected ? plan : {
    ...plan, rows: items.reduce((rows, job) => {
      const item = fromJob(job)
      if (item.routeIds && job.rounds > 0) {
        item.loopSource = 'custom'
        item.intervalSec = job.intervalSec
      }
      return insert(rows, item)
    }, plan.rows)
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
  if (rows.some(r => r.community)) throw new Error('community.flowLocked')
  const version = rows.some(r => r.kind === 'condition' || r.rules || r.bindings) ? 3 : rows.some(r => r.binding || r.when) ? 2 : 1
  if (rows.some(r => r.sourcePack || "hard" in r)) plan = { ...plan, rows: plan.rows.map(shared) }
  if (plan[homeMigration]) plan = { id: plan.id, name: plan.name, rows: plan.rows }
  return { format: 'apap-next.workflow', version, plan, clock }
}

export function readWorkflow(text: string, plans: Plan[]) {
  let file: WorkflowFile
  // Exchange files must not carry grants, even in nested options or rule metadata.
  try {
    file = JSON.parse(text, (key, value) => {
      if (key === 'community') throw new Error('wf.badFile')
      return value
    })
  }
  catch { throw new Error('wf.badFile') }
  if (file?.format !== 'apap-next.workflow' || ![1,2,3].includes(file.version) ||
      typeof file.clock !== 'string' || (file.clock && !/^([01]\d|2[0-3]):[0-5]\d$/.test(file.clock)) ||
      !file.plan || !valid({ plans: [file.plan], selected: file.plan.id })) throw new Error('wf.badFile')
  const source = file.plan
  const fields = new Set([...Object.keys(row('wait')), 'home', 'duelMode', 'duel', 'routeIds', 'lines', 'intervalSec', 'loopSource', 'autoVisit', 'millUntilEmpty', 'sharedFarm', 'orders', 'map', 'targets', 'smart', 'soft', 'hard', 'collect', 'farmRoutes', 'axis', 'delay', 'cooldown', 'dwell', 'deathRetryCount', 'when', 'binding', 'target', 'alternate', 'bindings', 'rules'])
  const all = flatten(source.rows)
  if (all.some(r => Object.keys(r).some(key => !fields.has(key)))) throw new Error('wf.badFile')
  for (const r of all) Reflect.deleteProperty(r, 'hard')
  if (workflowFile(source, file.clock).version !== file.version) throw new Error('wf.badFile')
  const base = source.name.trim()
  let name = base
  for (let i = 2; plans.some(p => p.name === name); i++) name = base + ' (' + i + ')'
  const migrated = migrateHome(source.rows)
  return {
    plan: { id: crypto.randomUUID(), name, ...migrated, rows: copyRows(migrated.rows) },
    clock: file.clock,
    disarmed: source.rows.some(r => r.kind === 'shutdown' && r.enabled),
  }
}
