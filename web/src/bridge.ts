import { extendTrack } from './map/track'
import { recordEnd } from './workflowMemory'
import { useSyncExternalStore } from 'react'
import { acceptsSnapshot, type Commands, type Snapshot, type TrackPoint } from './model'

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
  if (!snapshot || !acceptsSnapshot(last, snapshot)) return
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

let wikiUpdate: { pending: boolean; error?: unknown } = { pending: false }

export function useWikiUpdate() {
  return useSyncExternalStore(subscribe, () => wikiUpdate)
}

export async function updateWikiResources() {
  // The workshop and map resources dialog share the same background download.
  if (wikiUpdate.pending) return
  wikiUpdate = { pending: true }
  for (const notify of listeners) notify()
  try {
    const snapshot = await request('updateWiki')
    if (last) last = { ...last, wiki: snapshot.wiki }
    else receive(snapshot)
    wikiUpdate = { pending: false }
  } catch (error) {
    wikiUpdate = { pending: false, error }
  }
  for (const notify of listeners) notify()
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
// Commands from another program. The host waits until a handler is registered.
export type ExternalCommand = { action: 'list' } | { action: 'run'; name: string }
type ExternalHandler = (command: ExternalCommand) => object | Promise<object>
let external: ExternalHandler | undefined
export function handleExternal(handler: ExternalHandler) {
  external = handler
  bridge?.postMessage({ externalReady: true })
  return () => {
    if (external !== handler) return
    external = undefined
    bridge?.postMessage({ externalReady: false })
  }
}
async function answer(id: string, command: ExternalCommand) {
  let reply: object
  try {
    if (!external) throw new Error('cli.page')
    reply = await external(command)
  } catch (error) { reply = { error: error instanceof Error ? error.message : 'app.error' } }
  bridge?.postMessage({ ...reply, external: id })
}
function handleMessage({ data }: MessageEvent) {
  if (!data || typeof data !== 'object') return
  if (data.event === 'hub') {
    window.dispatchEvent(new CustomEvent('apap-hub', { detail: data.value }))
  } else if (data.event === 'sessionRelease') {
    window.dispatchEvent(new Event('apap-session-release'))
  } else if (data.event === 'controlEpoch') {
    if (Number.isInteger(data.epoch) && (controlEpoch === undefined || data.epoch > controlEpoch)) controlEpoch = data.epoch
  } else if (data.event === 'tick') {
    receive(data.data)
    if (data.coverageTick && data.data.coverage && last?.coverage === data.data.coverage)
      bridge?.postMessage({ coverageAck: data.coverageTick })
  } else if (data.event === 'external') {
    void answer(data.id, data.value)
  } else pending.get(data.id)?.(data)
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
  if (external) bridge?.postMessage({ externalReady: false })
})

// 原生文件选择、控制及写入命令等待宿主回执，避免界面超时后操作仍被执行。
const timedReads = new Set<keyof Commands>([
  'notifySettings', 'patrolEstimates', 'sessionCheck', 'planFlight', 'flightLayers', 'planSpawns', 'susuRoutes', 'wikiRestorePreview', 'visitedSites',
  'cloudStatus', 'explorationArchive', 'observedSites',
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
  const mouseQuery = command === 'sessionMouse'
  const readOnly = timedReads.has(command) || (command === 'workshop' && 'refresh' in body && body.refresh === false)
  return new Promise((resolve, reject) => {
    // 急停只发一次。回执超时后忽略迟到的回包，由只读查询返回实际状态。
    const timeout = command === 'stop' ? setTimeout(() => {
      if (!pending.delete(id)) return
      request('ping').then(snapshot => resolve(snapshot as Commands[K][1]), reject)
    }, 5_000) : readOnly || mouseQuery ? setTimeout(() => {
      pending.delete(id)
      reject(new Error('shell.timeout'))
    }, mouseQuery ? 1500 : 180_000) : undefined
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
