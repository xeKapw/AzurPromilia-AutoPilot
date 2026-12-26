import { extendTrack } from './map/track'
import { recordEnd } from './workflowMemory'
import { useSyncExternalStore } from 'react'
import type { Commands, Snapshot, TrackPoint } from './model'

type Transport = {
  postMessage: (data: unknown) => void
  addEventListener: (type: 'message', fn: (event: MessageEvent) => void) => void
  removeEventListener: (type: 'message', fn: (event: MessageEvent) => void) => void
}
const host = (window as Window & { chrome?: { webview?: Transport } }).chrome?.webview
const bridge = location.origin === 'https://next.local' ? host : undefined
export const desktop = Boolean(bridge)

export function syncDialogTheme(appIcon: string) {
  if (!bridge) return
  const style = getComputedStyle(document.documentElement)
  const colors = ['panel', 'ink', 'sub', 'stroke', 'muted', 'accent', 'green-text', 'active', 'leaf', 'outline', 'base']
  bridge.postMessage({ appIcon, dialogTheme: colors.map(key => style.getPropertyValue('--' + key).trim()) })
}

const pending = new Map<string, (message: Reply) => void>()
type Reply = { id: string; ok: boolean; error?: string; data: unknown }
const listeners = new Set<() => void>()
let last: Snapshot | undefined
let controlEpoch: number | undefined
export const currentControlEpoch = () => controlEpoch

function subscribe(listener: () => void) {
  listeners.add(listener)
  return () => { listeners.delete(listener) }
}

// 页面切换只改变订阅者。画面缩略图在后端省略时沿用本轮上一次推送。
export function receive(snapshot: Snapshot) {
  if (!snapshot || (last && snapshot.runId > 0 && snapshot.runId < last.runId)) return
  if (snapshot.runId > 0 && snapshot.measuredCount) {
    const prior = last?.runId === snapshot.runId ? last : undefined
    if (prior && snapshot.measuredCount < prior.measuredCount) return
    const through = snapshot.measuredCount - snapshot.measured.length
    if (through > (prior?.measuredCount ?? 0)) {
      // WebView receives no ticks while minimized. Recover the missed section from the journal once.
      void restoreTrack(snapshot.runId, snapshot.measured[0], through)
    } else if (prior?.measuredCount) {
      snapshot = { ...snapshot, measured: extendTrack(prior.measured, prior.measuredCount, snapshot.measured, snapshot.measuredCount) }
    }
  }
  if (snapshot.explore?.scan && snapshot.coverage == null && last?.runId === snapshot.runId)
    snapshot = { ...snapshot, coverage: last.coverage }
  if (!snapshot.logs || !snapshot.logIssues || !snapshot.logSession) snapshot = {
    ...snapshot, logs: snapshot.logs ?? last?.logs ?? [], logIssues: snapshot.logIssues ?? last?.logIssues ?? [],
    logSession: snapshot.logSession ?? last?.logSession ?? [], logFocus: snapshot.logs ? snapshot.logFocus : last?.logFocus,
  }
  recordEnd(snapshot)
  last = snapshot.preview === undefined && last?.runId === snapshot.runId
    ? { ...snapshot, preview: last.preview }
    : snapshot
  for (const notify of listeners) notify()
}
async function restoreTrack(id: number, first: TrackPoint, through: number) {
  try {
    const chunks: TrackPoint[][] = []
    let before: number | undefined
    do {
      const page = await request('track', { id, before, through })
      if (last?.runId !== id || last.measured[0] !== first) return
      chunks.push(page.points)
      before = page.before ?? undefined
    } while (before != null)
    // Journal rows are sparse. Use the live sample sequence so revisits stay distinct.
    last = { ...last, measured: chunks.reverse().flat().concat(last.measured) }
    for (const notify of listeners) notify()
  } catch { /* Keep the live tail when the archive is unavailable. */ }
}

export function useSnapshot() {
  return useSyncExternalStore(subscribe, () => last)
}
export function useDiscoveryRevision() {
  return useSyncExternalStore(subscribe, () => last?.discoveryRevision)
}
export function useTakenNests(mapId?: string) {
  return useSyncExternalStore(subscribe, () => mapId && last?.takenNests?.[mapId]?.join('\n'))
}
export function useRetentionRevision() {
  return useSyncExternalStore(subscribe, () => last?.retentionRevision)
}
const active = () => !!last?.codexActive || last?.state === 'paused' || last?.state === 'running'
export function useRunningPlugin() {
  return useSyncExternalStore(subscribe, () => active() ? last?.plugin ?? '' : '')
}
export function useRunningRoute() {
  return useSyncExternalStore(subscribe, () => active() ? last?.routeId ?? '' : '')
}
export function useActiveLine() {
  return useSyncExternalStore(subscribe, () => active() && last?.plugin === 'farm_shiny' ? last.activeLine ?? '' : '')
}
export function useRunningMap() {
  return useSyncExternalStore(subscribe, () => active() ? last?.mapId ?? '' : '')
}
export function useRunId() {
  return useSyncExternalStore(subscribe, () => last?.runId ?? 0)
}
export function useChestProgress(enabled: boolean) {
  return useSyncExternalStore(subscribe, () => enabled ? last?.chestRevision : undefined)
}
export function useRouteInUse(id?: string) {
  // 只订阅运行中的执行队列，待启动的草稿仍允许用户编辑。
  return useSyncExternalStore(subscribe, () =>
    !!id && active() && (last?.routeId === id || !!last?.queue.some(job => job.routeId === id)))
}
export function useActive() {
  return useSyncExternalStore(subscribe, active)
}
// A route or workflow can take over from free exploration. Map edits still require an idle device.
export function useTaskActive() {
  return useSyncExternalStore(subscribe, () => active() && last?.plugin !== 'explore')
}
function handleMessage({ data }: MessageEvent) {
  if (!data || typeof data !== 'object') return
  if (data.event === 'hub') {
    window.dispatchEvent(new CustomEvent('apap-hub', { detail: data.value }))
  } else if (data.event === 'controlEpoch') {
    if (Number.isInteger(data.epoch) && (controlEpoch === undefined || data.epoch > controlEpoch)) controlEpoch = data.epoch
  } else if (data.event === 'tick') receive(data.data)
  else pending.get(data.id)?.(data)
}
bridge?.addEventListener('message', handleMessage)
// Subscribe first on every document load, including reloads before the first tick.
bridge?.postMessage({ controlReady: true })
window.addEventListener('pagehide', event => {
  if (event.persisted) return
  bridge?.removeEventListener('message', handleMessage)
  for (const [id, finish] of pending) finish({ id, ok: false, error: 'error.cancelled', data: null })
  listeners.clear()
  last = undefined
})

// 原生文件选择、控制及写入命令等待宿主回执，避免界面超时后操作仍被执行。
const timedReads = new Set<keyof Commands>([
  'patrolEstimates', 'sessionCheck', 'planFlight', 'flightLayers', 'planSpawns', 'wikiRestorePreview', 'visitedSites',
  'cloudStatus',
  'init', 'shareRoute', 'convertRoutes', 'relief', 'kiboCatalog', 'kiboDetail', 'cursorCatalog', 'readiness', 'windows', 'route', 'suggestCircuit', 'preview', 'ping', 'patrolResults', 'lastPatrol', 'batches', 'batchPlan', 'lineEvents', 'history', 'discoveries', 'track', 'playlist', 'cycles',
])
export function request<K extends keyof Commands>(
  command: K,
  ...args: Commands[K][0] extends void ? [] : [Commands[K][0]]
): Promise<Commands[K][1]> {
  if (!bridge) return Promise.reject(new Error('shell.desktopOnly'))
  // Never re-stamp an earlier click with an epoch obtained after a stop.
  const epoch = controlEpoch
  const id = crypto.randomUUID()
  const body = args[0] ?? {}
  const readOnly = timedReads.has(command) || (command === 'workshop' && 'refresh' in body && body.refresh === false)
  return new Promise((resolve, reject) => {
    const timeout = readOnly ? setTimeout(() => {
      pending.delete(id)
      reject(new Error('shell.timeout'))
    }, 180_000) : undefined
    pending.set(id, reply => {
      clearTimeout(timeout)
      pending.delete(id)
      if (reply.ok) resolve(reply.data as Commands[K][1])
      else reject(new Error(reply.error || 'shell.commandFailed'))
    })
    try {
      bridge.postMessage({ id, command, body, epoch })
    } catch {
      pending.get(id)?.({ id, ok: false, error: 'shell.commandFailed', data: null })
    }
  })
}
