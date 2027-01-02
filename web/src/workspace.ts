import type { CommunityStart, CommunityRow, CommunityPanel } from './communityModel'
import { isFarm } from './map/discoveryFilters'
import { createContext, useContext, useEffect, useRef, useState } from 'react'
import { desktop, handleExternal, receive, request, useActive, type ExternalCommand } from './bridge'
import type { Atlas, CloudStatus, Discovery, HistoryGroup, HistoryRow, Home, Job, ReviewState, Settings, Summary, TrackPage, SavedPlan, UpdateStatus, WorkflowResult } from './model'
import { message, t } from './text'
import { notify, report } from './ui'
import { usePatrol, useToday } from './map/usePatrol'
import { scanStart } from './map/patrolTime'
import { initialPlans, savePlans } from './workflowMemory'
import { appendJobs, attendedIssue, compile, findPlan, flatten, invalidInfiniteFarm, runnable, type Library } from './workflowPlan'
import { routesFor } from './routes'
import { useFarmShiny } from './useFarmShiny'
import { cloudView, type CloudPending } from './cloudView'
import { useReadiness } from './useReadiness'

export type Page = 'community' | 'archive' | 'egg' | 'farm_shiny' | 'farm' | 'dailyChests' | 'codex' | 'tools' | 'plugins' | 'home' | 'session' | 'cloud' | 'map' | 'editor' | 'workflow' | 'history' | 'workshop' | 'resources' | 'settings' | 'diagnostics'
export type Preferences = 'about' | 'appearance' | 'device' | 'cloud' | 'keys' | 'map' | 'general' | 'storage' | 'notify'
export type HistoryTab = 'history' | 'discoveries'
export type Highlight = { row: Pick<HistoryRow, "mapId" | "routeId"> & { emptyMap?: boolean }; track: TrackPage[]; plans: SavedPlan[]; loaded: boolean }
type DiscoveryTarget = { group?: 'patrol' | 'farm'; mapId?: string; mark?: Discovery; records?: boolean }

export function workflowResult(started: number, result: WorkflowResult, count: number, source?: Job['sourcePack'] | 'exportWorkflow' | 'exportPlaylist') {
  if (desktop) void request('workflowResult', { result, count, durationMs: Math.round(performance.now() - started),
    ...(typeof source === 'string' ? { action: source } : { sourcePack: source }) }).catch(report)
}

function preferred(routes: Home['routes'], mapId: string, ...ids: (string | undefined)[]) {
  const local = routesFor(routes, 'patrol', mapId)
  return ids.find(id => local.some(row => row.id === id)) ?? local[0]?.id ?? ''
}

export function useWorkspaceState() {
  const [shareId, setShareId] = useState('')
  const [catalogRequest, setCatalogRequest] = useState<string>()
  function browsePlugins(digest = '') {
    setCatalogRequest(digest)
    go('resources')
  }
  const [page, setPage] = useState<Page>('home')
  const [sessionLogin, setSessionLogin] = useState(false)
  const [home, setHome] = useState<Home>()
  const [failure, setFailure] = useState('')
  const [attempt, retry] = useState(0)
  const [tab, setTab] = useState<Preferences>('device')
  const [updateStatus, setUpdateStatus] = useState<UpdateStatus>()
  const [cloudStatus, setCloudStatus] = useState<CloudStatus>()
  const [cloudPending, setCloudPending] = useState<CloudPending>('')
  const [cloudError, setCloudError] = useState(false)
  const cloudPendingRef = useRef<CloudPending>('')
  const cloudSequence = useRef(0)
  const ready = !!home
  const resources = useReadiness(ready, page === 'home', !!home?.sessionChild, !!home?.settings.cloud?.enabled && !home.sessionChild)
  useEffect(() => {
    if (!ready) return
    let live = true
    async function startup() {
      try {
        const initial = await request('updateStatus')
        if (!live) return
        if (initial.state !== 'idle') { setUpdateStatus(initial); return }
        if (initial.autoCheck) setUpdateStatus({ ...initial, state: 'checking' })
        const checked = await request('checkUpdate', { startup: true }).catch(() => initial)
        if (live) setUpdateStatus(checked)
      } catch { /* The settings panel offers a manual retry if the host is unavailable. */ }
    }
    void startup()
    return () => { live = false }
  }, [ready])
  // Recover the host's final state even when the WebView that started the request was reloaded.
  useEffect(() => {
    if (updateStatus?.state !== 'checking' && updateStatus?.state !== 'downloading') return
    let live = true
    const timer = window.setTimeout(async () => {
      try {
        const next = await request('updateStatus')
        if (live) setUpdateStatus(current => current === updateStatus ? next : current)
      } catch {
        if (live) setUpdateStatus(current => current === updateStatus ? undefined : current)
      }
    }, 600)
    return () => { live = false; window.clearTimeout(timer) }
  }, [updateStatus])
  const [settingsEdits, setSettingsEdits] = useState<Partial<Settings>>()
  const [savingSettings, setSavingSettings] = useState(false)
  const [settingsDestination, setSettingsDestination] = useState<Page>()
  const [historyTab, setHistoryTab] = useState<HistoryTab>('history')
  const [discoveryTarget, setDiscoveryTarget] = useState<DiscoveryTarget>({})
  const [eggTarget, setEggTarget] = useState<{ mapId: string; nestId: string; takenAt: string }>()
  const [allDates, setAllDates] = useState(false)
  const [selected, setSelected] = useState('')
  const [starting, setStarting] = useState(false)
  const [historyTarget, setHistoryTarget] = useState<{ group: HistoryGroup; id?: number }>({ group: 'patrol' })
  const [highlight, setHighlight] = useState<Highlight>()
  const [editRequest, setEditRequest] = useState<{ id: string; shiny?: boolean; pick?: boolean }>()
  const [downloadingMap, setDownloadingMap] = useState('')
  const [mapDialog, showMapDialog] = useState<'import' | 'calibrate' | 'download'>()
  const [draftChanged, setDraftChanged] = useState(false)
  const switchBusy = useRef(false)
  const [switchingMap, setSwitchingMap] = useState(false)
  const [markRevision, refreshMarks] = useState(0)
  const previous = useRef(new Map<string, string>())
  const patrol = usePatrol(home)
  const farmShiny = useFarmShiny(home)
  const today = useToday(!!home && (page === 'home' || page === 'editor' || page === 'map' || page === 'farm' || page === 'farm_shiny' || (page === 'history' && historyTab === 'discoveries')), markRevision,
    page === 'history' && historyTab === 'discoveries' && allDates, home?.settings.gameLocale === 'ja-JP')

  useEffect(() => {
    if (!desktop) return
    let live = true
    setFailure('')
    request('init').then(data => {
      if (!live) return
      receive(data.snapshot)
      setHome(data)
      if (data.sessionChild) {
        setSessionLogin(!!data.sessionLogin && data.snapshot.state === 'idle')
        setPage('session')
      }
      setSelected(preferred(data.routes, data.atlas.id, data.snapshot.routeId, data.preferredRoute))
    }, err => { if (live) setFailure(message(err)) })
    return () => { live = false }
  }, [attempt])

  const cloudWatching = ready && !home.sessionChild && home.settings.cloud?.enabled === true
  function observeCloudStatus(next: CloudStatus) {
    setCloudStatus(next)
    setCloudError(false)
  }
  useEffect(() => {
    if (!cloudWatching) return
    let live = true, busy = false
    let timer: ReturnType<typeof setTimeout> | undefined
    async function probe() {
      if (!live || document.hidden || busy) return
      clearTimeout(timer)
      if (cloudPendingRef.current) {
        timer = setTimeout(probe, 1000)
        return
      }
      busy = true
      const sequence = ++cloudSequence.current
      try {
        const next = await request('cloudStatus')
        if (live && sequence === cloudSequence.current) observeCloudStatus(next)
      } catch {
        if (live && sequence === cloudSequence.current) setCloudError(true)
      } finally {
        busy = false
        if (live) timer = setTimeout(probe, starting || (page === 'cloud' && !cloudStatus?.ready) ? 1500 : 5000)
      }
    }
    void probe()
    const visible = () => { if (!document.hidden) void probe() }
    document.addEventListener('visibilitychange', visible)
    return () => {
      live = false
      if (timer) clearTimeout(timer)
      document.removeEventListener('visibilitychange', visible)
    }
  }, [cloudWatching, home?.settings.cloud?.profileDirectory, page, cloudStatus?.ready, starting])

  async function cloudAction(kind: 'connect' | 'disconnect', call: () => Promise<CloudStatus>) {
    if (cloudPendingRef.current) return
    cloudPendingRef.current = kind
    setCloudPending(kind)
    const sequence = ++cloudSequence.current
    try {
      const next = await call()
      if (sequence === cloudSequence.current) observeCloudStatus(next)
    } catch (error) {
      if (sequence === cloudSequence.current) setCloudError(true)
      throw error
    } finally {
      if (cloudPendingRef.current === kind) {
        cloudPendingRef.current = ''
        setCloudPending('')
      }
    }
  }
  const cloudConnect = () => cloudAction('connect', () => request('cloudConnect'))
  const cloudDisconnect = () => cloudAction('disconnect', () => request('cloudDisconnect'))
  const cloud = cloudView(home?.sessionChild ? null : home?.settings.cloud, cloudWatching ? cloudStatus : undefined, cloudPending)

  const scrollToAtlas = useRef(false)
  const configure = (view: Preferences | 'atlas') => {
    scrollToAtlas.current = view === 'atlas'
    setTab(view === 'atlas' ? 'map' : view)
    go('settings')
  }
  function showDiscoveries(mapId?: string, mark?: Discovery, records = false) {
    setDiscoveryTarget({ mapId, mark, records, group: (mark ? isFarm(mark) : page === 'farm' || page === 'farm_shiny') ? 'farm' : 'patrol' })
    setAllDates(records || !!mark && Date.parse(mark.time) < scanStart())
    setHistoryTab('discoveries')
    setHighlight(undefined)
    go('history')
  }
  function inspect({ discovery }: { discovery: Discovery }) {
    refreshMarks(n => n + 1)
    showDiscoveries(discovery.mapId, discovery)
  }
  const edit = (id: string, pick = false) => { setEditRequest({ id, shiny: page === 'farm_shiny', pick }); go('editor') }
  async function refreshRoutes(routeId?: string) {
    const routes = await request('routes')
    setHome(prev => prev && { ...prev, routes })
    if (home) setSelected(id => preferred(routes, home.atlas.id, routeId, id, home.preferredRoute))
  }
  async function refreshLibrary() {
    // 工坊更新可能同时更换底图与路线。保留设置草稿，不重放旧的运行快照。
    const { atlas, atlases, routes, preferredRoute } = await request('init')
    setHome(prev => prev && { ...prev, atlas, atlases, routes, preferredRoute })
    setSelected(id => preferred(routes, atlas.id, id, preferredRoute))
  }
  async function downloadMissingMap(id: string) {
    if (downloadingMap) return
    setDownloadingMap(id)
    try {
      if (await request('downloadMap', { id, source: 'auto' })) {
        await refreshLibrary()
        notify(t('atlas.done'))
      }
    } catch (error) { report(error) }
    finally { setDownloadingMap('') }
  }
  async function selectMap(id: string, confirmedEditId?: string) {
    if (!home || switchBusy.current) return
    if (home.atlas.id === id) return
    if (draftChanged && !confirmedEditId) throw new Error('atlas.unsaved')
    switchBusy.current = true
    setSwitchingMap(true)
    try {
      const next = await request('selectMap', { id })
      if (next.atlas.id !== id) throw new Error('atlas.invalid')
      previous.current.set(home.atlas.id, selected)
      setHome(prev => prev && { ...prev, ...next })
      setSelected(preferred(next.routes, next.atlas.id, confirmedEditId, previous.current.get(id), next.preferredRoute))
      // MapWorkspace is keyed by atlas. Hand the confirmed request to the new editor.
      setEditRequest(confirmedEditId ? { id: confirmedEditId } : undefined)
    } finally {
      setSwitchingMap(false)
      switchBusy.current = false
    }
  }
  const [routeFocus, requestRouteFocus] = useState<{ id: string }>()
  async function focusRoute(row: Summary, reveal = true) {
    if (switchBusy.current || !home) return
    if (home.atlas.id !== row.mapId) await selectMap(row.mapId)
    setSelected(row.id)
    patrol.preview(row.id)
    if (reveal) requestRouteFocus({ id: row.id })
    if (reveal && patrol.hidden.includes(row.id)) patrol.visibility(row.id)
    go('map')
  }
  function setAtlas(atlas: Atlas) {
    setHome(prev => prev && { ...prev, atlas, atlases: [...(prev.atlases ?? []).filter(item => item.id !== atlas.id), atlas] })
  }
  async function saveSettings(settings: Settings, commitDraft = false) {
    setSavingSettings(true)
    try {
      const updated = await request('settings', { settings })
      if (updated.cloud?.enabled !== home?.settings.cloud?.enabled ||
          updated.cloud?.profileDirectory !== home?.settings.cloud?.profileDirectory) {
        cloudSequence.current++
        setCloudStatus(undefined)
        setCloudError(false)
      }
      resources.recheck()
      setHome(prev => prev && { ...prev, settings: updated })
      if (commitDraft) setSettingsEdits(current => current === settingsEdits ? undefined : current)
    } finally { setSavingSettings(false) }
  }
  // Save synchronously on edits only. Async workshop imports append to the latest plan.
  const [pluginFocus, setPluginFocus] = useState('')
  const [userDisabled, setDisabled] = useState<string[]>(() => {
    try { return (localStorage.getItem('apap.disabledPlugins') || '').split(',').filter(Boolean) }
    catch { return [] }
  })
  const japanese = home?.settings.gameLocale === 'ja-JP'
  const disabledPlugins = userDisabled
  const [boards, setBoards] = useState<CommunityRow[]>([])
  const [board, setBoard] = useState<{ row: CommunityRow; panel: CommunityPanel }>()
  const active = useActive()
  const boardToken = useRef(0)
  function refreshBoards(rows: CommunityRow[]) {
    const available = rows.filter(r => r.enabled && !r.blocked && r.item.workspace === 'chestRoute')
    boardToken.current++
    setBoards(available)
    setBoard(old => old && available.some(r => r.source === old.row.source &&
      r.item.digest === old.row.item.digest) ? old : undefined)
  }
  useEffect(() => {
    let alive = true
    boardToken.current++
    setBoard(undefined)
    setBoards([])
    if (ready && desktop) void request('community', { action: 'list' }).then(data => {
      if (alive && 'installed' in data) refreshBoards(data.installed)
    }).catch(report)
    return () => { alive = false }
  }, [ready, japanese])
  async function openBoard(row: CommunityRow, panel?: CommunityPanel) {
    const token = ++boardToken.current
    try {
      const data = panel ?? (active && board?.row.item.digest === row.item.digest ? board.panel :
        await request('community', { action: 'open', digest: row.item.digest, source: row.source }))
      if (token !== boardToken.current || !('program' in data)) return
      setBoard({ row, panel: data })
      go('community')
    } catch (error) { report(error) }
  }
  async function switchJapanese(enabled: boolean) {
    if (settingsEdits || savingSettings || starting) throw new Error('jp.saveFirst')
    setSavingSettings(true)
    try {
      const data = await request('japaneseClient', { enabled })
      receive(data.snapshot)
      setHome(data)
      resources.recheck()
      setSelected(id => preferred(data.routes, data.atlas.id, id, data.preferredRoute))
    } finally { setSavingSettings(false) }
  }
  function go(next: Page) {
    if (page === 'settings' && next !== page && settingsEdits) {
      if (!savingSettings) setSettingsDestination(next)
      return
    }
    navigate(next)
  }
  function finishSettingsLeave(action: 'cancel' | 'discard' | 'saved') {
    if (!settingsDestination) return
    setSettingsDestination(undefined)
    if (action === 'cancel') return
    if (action === 'discard') setSettingsEdits(undefined)
    navigate(settingsDestination)
  }
  function navigate(next: Page) {
    if (next !== 'egg' || disabledPlugins.includes('egg')) setEggTarget(undefined)
    if (next !== 'resources') { setShareId(''); setCatalogRequest(undefined) }
    if (next !== 'session') setSessionLogin(false)
    if (next !== 'history') setHighlight(undefined)
    setPage(next !== 'home' && disabledPlugins.includes(next === 'map' ? 'patrol' : next) ? 'plugins' : next)
  }
  function togglePlugin(kind: string) {
    const next = userDisabled.includes(kind) ? userDisabled.filter(k => k !== kind) : [...userDisabled, kind]
    setDisabled(next)
    try { localStorage.setItem('apap.disabledPlugins', next.join(',')) } catch { /* Session only */ }
  }
  const [workflowLibrary, saveLibrary] = useState(initialPlans)
  const latestLibrary = useRef(workflowLibrary)
  function storePlans(data: Library) {
    let issue = latestLibrary.current.issue
    if (issue !== 'queue.readError') {
      try { savePlans(data); issue = '' }
      catch { issue = 'queue.writeError' }
    }
    latestLibrary.current = { data, issue }
    saveLibrary(latestLibrary.current)
    return issue
  }
  function enqueue(jobs: Job[]) {
    if (!jobs.length) return false
    const current = latestLibrary.current.data
    const next = appendJobs(current, jobs)
    const selectedPlan = next.plans.find(plan => plan.id === next.selected)
    if (selectedPlan && invalidInfiniteFarm(selectedPlan.rows, farmShiny.loop)) {
      report(new Error('wf.farmShinyUnbounded'))
      return false
    }
    const size = (data: Library) => data.plans.find(plan => plan.id === data.selected)?.rows.length ?? 0
    const issue = storePlans(next)
    if (issue) {
      report(new Error(selectedPlan && flatten(selectedPlan.rows).some(row => row.community) ? 'community.memoryOnly' : 'wf.memoryOnly'))
      return false
    }
    notify(t(jobs.some(j => j.loop) ? 'wf.singleOnly' : 'wf.appended', { n: size(next) - size(current) }))
    return true
  }
  async function runExternal(command: ExternalCommand) {
    const { data } = latestLibrary.current
    if (command.action === 'list') return { plans: data.plans.map(({ id, name }) => ({ id, name })) }
    const plan = findPlan(data.plans, command.name)
    const issue = attendedIssue(plan)
    if (issue) throw new Error(issue)
    if (flatten(plan.rows.filter(runnable), true).some(r => disabledPlugins.includes(r.kind))) throw new Error('cli.plugin')
    if (savingSettings || starting) throw new Error('settings.running')
    const { jobs, workflow } = compile(plan, patrol.jobs(), '', home?.routes, { lines: farmShiny.checked, loop: farmShiny.loop })
    setStarting(true)
    try {
      const snapshot = await request('start', { jobs, workflow })
      receive(snapshot)
      if (!snapshot.workflow) throw new Error('error.cancelled')
      storePlans({ ...latestLibrary.current.data, selected: plan.id })
      if (!settingsEdits) navigate('workflow')
      return { flow: snapshot.workflow.id, plan: plan.id, name: plan.name }
    } finally { setStarting(false) }
  }
  const latestExternal = useRef(runExternal)
  latestExternal.current = runExternal
  useEffect(() => ready ? handleExternal(command => latestExternal.current(command)) : undefined, [ready])
  async function start(jobs: Job[] | CommunityStart, workflow?: import('./workflowPlan').Schedule) {
    if (savingSettings) return
    if (!Array.isArray(jobs) ? disabledPlugins.includes(jobs.kind) :
      jobs.some(job => disabledPlugins.includes(job.plugin === 'rewards' ? job.category : job.plugin === 'daily-chests' ? 'dailyChests' : job.plugin))) {
      go('plugins')
      return
    }
    if (starting) return
    setStarting(true)
    try {
      receive(await request('start', Array.isArray(jobs) ? { jobs, workflow } : { communityTask: jobs.communityTask }))
      // A run is followed on the page of its task: the map for a patrol, the farm page, the page of the farm batch.
      if (!Array.isArray(jobs)) { if (jobs.kind !== 'chestRoute') go(jobs.kind === 'patrol' ? 'map' : 'tools') }
      else if (!workflow) go(jobs[0]?.plugin === 'duel' ? 'tools' : jobs[0]?.plugin === 'egg' ? 'egg' : jobs[0]?.plugin === 'farm' ? 'farm' : jobs[0]?.plugin === 'farm_shiny' ? 'farm_shiny' : jobs[0]?.plugin === 'daily-chests' ? 'dailyChests' : 'map')
    } catch (error) {
      resources.handleStartError(error)
    } finally {
      setStarting(false)
    }
  }
  function setHistory(tab: HistoryTab, group?: HistoryGroup, id?: number) {
    if (page === 'history' && historyTab === tab && !group) return
    if (tab === 'discoveries') return showDiscoveries()
    setHistoryTarget({ group: group ?? (page === 'farm' ? 'farm' : 'patrol'), id })
    setHighlight(undefined)
    setHistoryTab(tab)
    go('history')
  }
  async function reviewDiscovery(item: Discovery, state: ReviewState) {
    if (!await request('reviewDiscovery', { id: item.id, mapId: item.mapId, state }))
      throw new Error('find.reviewFailed')
    refreshMarks(n => n + 1)
  }
  async function deleteMark(id: number): Promise<boolean> {
    const removed = await request('deleteMark', { id })
    if (removed) refreshMarks(n => n + 1)
    return removed
  }
  return {
    boards, board, openBoard, refreshBoards, updateStatus, setUpdateStatus, resources, japanese, switchJapanese, sessionLogin,
    cloud, cloudError, cloudPending, cloudConnect, cloudDisconnect,
    catalogRequest, setCatalogRequest, browsePlugins,
    page, go, shareId, setShareId, tab, setTab, configure, scrollToAtlas, historyTab, setHistory, home, patrol, farmShiny, today, failure, retry: () => retry(n => n + 1),
    settingsEdits, setSettingsEdits, savingSettings, saveSettings,
    leavingSettings: !!settingsDestination, finishSettingsLeave,
    discoveryTarget, showDiscoveries, allDates, setAllDates, eggTarget, setEggTarget,
    selected, setSelected, focusRoute, routeFocus, requestRouteFocus, refreshRoutes, refreshLibrary, setAtlas, selectMap, switchingMap, disabledPlugins, togglePlugin, pluginFocus, setPluginFocus, workflowLibrary, storePlans, enqueue, start, starting, markRevision, deleteMark, reviewDiscovery,
    historyTarget, highlight, setHighlight, inspect, editRequest, edit,
    clearEdit: () => setEditRequest(undefined), mapDialog, showMapDialog, downloadingMap, downloadMissingMap, draftChanged, setDraftChanged,
  }
}
export const Workspace = createContext<ReturnType<typeof useWorkspaceState> | null>(null)
export function useWorkspace() {
  const workspace = useContext(Workspace)
  if (!workspace) throw new Error('shell.viewFailed')
  return workspace
}
export function emergencyStop() {
  void request('stop').then(receive, report)
}
