import type { Snapshot } from './model'
import { readQueue } from './queueMemory'
import { t } from './text'
import { fromJob, migrateHome, valid, type Library, type RecordLine } from './workflowPlan'

const key = 'workflow.v1'
const historyKey = key + '.history'
function loadPlans(): Library | undefined {
  const raw = localStorage.getItem(key)
  if (!raw) return
  const data = JSON.parse(raw)
  if (!valid(data)) throw new Error('queue.damaged')
  for (const plan of data.plans) plan.rows = migrateHome(plan.rows)
  return data
}
export function savePlans(data: Library) {
  localStorage.setItem(key, JSON.stringify({ ...data, importedQueue: true }))
}
export function initialPlans() {
  const plan = { id: crypto.randomUUID(), name: t('wf.mine'), rows: [] }
  const fallback: Library = { plans: [plan], selected: plan.id }
  let stored: (Library & { importedQueue?: boolean }) | undefined
  try { stored = loadPlans() }
  catch { return { data: fallback, issue: 'queue.readError' } }
  if (stored?.importedQueue) return { data: stored, issue: '' }
  const { jobs, issue } = readQueue()
  if (!jobs.length) return { data: stored ?? fallback, issue }
  const imported = { id: crypto.randomUUID(), name: t('wf.imported'), rows: migrateHome(jobs.map(fromJob)) }
  const data = { plans: [...(stored?.plans ?? []), imported], selected: stored?.selected ?? imported.id }
  return { data, issue: issue || (jobs.some(j => j.loop) ? 'wf.singleOnly' : '') }
}
export function history(): RecordLine[] {
  try {
    const items = JSON.parse(localStorage.getItem(historyKey) || '[]')
    if (Array.isArray(items)) return items.filter(i => i && typeof i.name === 'string' && typeof i.started === 'string')
  } catch { /* Keep the current session usable if the previous history was unreadable. */ }
  return []
}
let recorded = ''
let retired = ''
export let historyError = false
export function recordEnd(snapshot: Snapshot) {
  const { workflow, state, status, stoppedFlow } = snapshot
  if (stoppedFlow && retired !== stoppedFlow.id) {
    retired = stoppedFlow.id
    saveEnd(stoppedFlow, 'stopped', 'task.stopped')
  }
  if (!workflow || state === 'running' || state === 'paused') return
  const revision = workflow.id + ':' + (workflow.report?.recent?.[0]?.attemptId ?? 0)
  if (revision === recorded) return
  recorded = revision
  saveEnd(workflow, state, status)
}
function saveEnd(workflow: NonNullable<Snapshot['workflow']>, state: Snapshot['state'], status: string) {
  const items = history().filter(item => item.id !== workflow.id)
  try {
    localStorage.setItem(historyKey, JSON.stringify([{ ...workflow, report: workflow.report && { ...workflow.report, recent: undefined }, state, status }, ...items.slice(0, 99)]))
    historyError = false
  } catch { historyError = true }
}
