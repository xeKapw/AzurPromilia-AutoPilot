import type { Job, Summary } from './model'
import { readFarmSettings, readParty, validDuel, validFarmOptions, worldLevels } from './workflowPlan.ts'

// The desktop host gives each local data directory its own persistent WebView2 profile.
const key = 'task.queue.v1'
export const maxJobs = 256
type QueueMemory = { jobs: Job[]; issue: string }

function parseJob(value: unknown): Job | undefined {
  if (!value || typeof value !== 'object' || 'community' in value) return
  const { plugin, routeId, rounds, resume, category, recipe, quantity, recipes, preferHighQuality, loop, intervalSec, lines, farmMap } =
    value as Record<string, unknown>
  if (plugin === 'farm_shiny' && Array.isArray(lines) && lines.length > 0 && lines.length <= maxJobs &&
      typeof rounds === 'number' && Number.isInteger(rounds) && rounds >= 0 && rounds <= 999 &&
      new Set(lines).size === lines.length && typeof resume === 'boolean' &&
      lines.every(id => typeof id === 'string' && id.trim()) && !loop && (typeof routeId !== 'string' || !routeId.trim()) &&
      (intervalSec == null || typeof intervalSec === 'number' && Number.isInteger(intervalSec) && intervalSec >= 0 && intervalSec <= 86400)) {
    // The farm batch names its lines and may loop on its own.
    const batch: Job = { plugin: 'farm_shiny', routeId: '', lines: [...lines as string[]], ...(typeof farmMap === 'string' ? { farmMap } : {}), rounds, resume, category: category === 'mail' ? 'mail' : 'daily' }
    const party = readParty((value as Job).party)
    const settings = readFarmSettings((value as Job).farmSettings)
    if (settings) batch.farmSettings = settings
    if (party) batch.party = party
    return intervalSec ? { ...batch, intervalSec: intervalSec as number } : batch
  }
  if (typeof rounds !== 'number' || !Number.isInteger(rounds) || rounds < 1 || rounds > 999 ||
      typeof resume !== 'boolean') return
  if ((plugin === 'patrol' || plugin === 'farm') && typeof routeId === 'string' && routeId.trim()) {
    // A workshop patrol or farm line can carry an empty reward category.
    const job: Job = { plugin, routeId, rounds, resume, category: category === 'mail' ? 'mail' : 'daily' }
    if (plugin === 'farm') {
      const saved = value as Job
      const limit = saved.fightSeconds ?? 90
      if (resume || loop || !validFarmOptions(saved) || !Number.isInteger(limit) || limit < 1 || limit > 600) return
      for (const key of ['fightSeconds', 'smart', 'axis', 'delay', 'cooldown', 'dwell', 'soft', 'collect', 'deathRetryCount'] as const)
        if (saved[key] != null) Object.assign(job, { [key]: saved[key] })
      const settings = readFarmSettings(saved.farmSettings)
      if (settings) job.farmSettings = settings
    }
    return job
  }
  if (plugin === 'rewards' && !routeId && (category === 'daily' || category === 'mail')) {
    return { plugin, routeId: '', rounds, resume, category }
  }
  if (plugin === 'egg' && !loop && !routeId && !resume && rounds === 1 && (category === 'sprout-valley' || category === 'felis')) {
    const { targets, rescan } = value as Job
    if (targets != null && (!Array.isArray(targets) || !targets.length || targets.length > 128 ||
        targets.some(id => typeof id !== 'string' || !id || id.length > 100))) return
    return { plugin, routeId: '', rounds, resume, category, targets, rescan: rescan === true }
  }
  if (plugin === 'daily-chests' && !loop && typeof routeId === 'string' && typeof category === 'string') {
    return { plugin, routeId: routeId.trim(), rounds, resume, category: category.trim() }
  }
  if (routeId || resume) return
  if (plugin === 'duel' && rounds === 1 && routeId === '' && typeof category === 'string' && typeof quantity === 'number') {
    if (loop !== undefined && loop !== false || intervalSec !== undefined && intervalSec !== 0) return
    const { duel } = value as Job
    if (!validDuel(category, quantity, duel)) return
    return { plugin, routeId, rounds, resume, category, quantity, ...(duel && { duel }) }
  }
  if (plugin === 'worldLevel' && !loop && rounds === 1 && routeId === '' && typeof category === 'string' &&
      typeof quantity === 'number' && worldLevels(category).includes(quantity))
    return { plugin, routeId, rounds, resume, category, quantity }
  if (plugin === 'smelt' && !loop) {
    const { orders } = value as Job
    if (Array.isArray(orders) && orders.length === 12 && orders.every((o, i) => o && Number.isInteger(o.recipe) &&
        o.recipe >= -1 && o.recipe < (i < 8 ? 4 : 7) && Number.isInteger(o.quantity) && o.quantity >= 0 && o.quantity <= 500))
      return { plugin, routeId: '', rounds, resume, category: 'daily', orders }
  }
  if (plugin === 'harvest' && !loop) return { plugin, routeId: '', rounds, resume, category: 'daily' }
  if (plugin === 'hatch') {
    const { rescan, autoVisit } = value as Record<string, unknown>
    if (autoVisit !== undefined && (typeof autoVisit !== 'boolean' || (autoVisit && loop))) return
    if ((loop != null && typeof loop !== 'boolean') || (loop && rounds !== 1) ||
        (rescan != null && typeof rescan !== 'boolean')) return
    return { plugin, routeId: '', rounds, resume, category: 'daily', ...(loop ? { loop } : {}), ...(rescan ? { rescan } : {}), ...(autoVisit ? { autoVisit: true } : {}) }
  }
  if (plugin === 'mill' && typeof recipe === 'number' && Number.isInteger(recipe) && recipe >= 0 && recipe < 7 &&
    typeof quantity === 'number' && Number.isInteger(quantity) && quantity >= 0 && quantity <= 99) {
    const { millUntilEmpty } = value as Record<string, unknown>
    if (millUntilEmpty !== undefined && typeof millUntilEmpty !== 'boolean') return
    if (millUntilEmpty && (rounds !== 1 || loop || intervalSec || recipes == null)) return
    const base: Job = { plugin, routeId: '', rounds, resume, category: 'daily', recipe, quantity,
      ...(millUntilEmpty && { millUntilEmpty: true }) }
    if (recipes == null && !loop && !preferHighQuality && !intervalSec) return base
    if (!Array.isArray(recipes) || !recipes.length || recipes.length > 7 || new Set(recipes).size !== recipes.length ||
        recipes.some(i => !Number.isInteger(i) || i < 0 || i > 6) || typeof preferHighQuality !== 'boolean') return
    if (loop === undefined && intervalSec === undefined) return { ...base, recipes, preferHighQuality }
    if (typeof loop !== 'boolean' || (loop && rounds !== 1) || typeof intervalSec !== 'number' ||
        !Number.isInteger(intervalSec) || intervalSec < 0 || intervalSec > 86400) return
    return { ...base, recipes, preferHighQuality, loop, intervalSec }
  }
}

export function readQueue(): QueueMemory {
  try { return parseQueue(localStorage.getItem(key)) }
  catch { return { jobs: [], issue: 'queue.readError' } }
}

export function parseQueue(raw: string | null): QueueMemory {
  if (raw == null) return { jobs: [], issue: '' }
  try {
    const rows: unknown = JSON.parse(raw)
    if (Array.isArray(rows)) {
      const jobs = rows.map(parseJob).filter((job): job is Job => !!job)
      return { jobs, issue: rows.length === jobs.length ? '' : 'queue.damaged' }
    }
  } catch { /* A failed read must not replace the saved plan with an empty list. */ }
  return { jobs: [], issue: 'queue.damaged' }
}

// Do not mutate the plan when a map pack is offline, a route goes missing or a run starts.
export function availableJobs(jobs: Job[], routes: Summary[]) {
  const available = new Set(routes.filter(route => !route.previewOnly).map(route => route.id))
  // A farm batch is available when at least one of its lines is.
  return jobs.filter(job => !['patrol', 'farm', 'farm_shiny'].includes(job.plugin) || (job.lines ? job.lines.some(id => available.has(id)) : available.has(job.routeId)))
}
