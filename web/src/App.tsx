import { utilityKinds } from './workflowPlan'
import { lazy, Suspense, useEffect, useLayoutEffect, useRef, useState } from 'react'
import {
  Archive, BookMarked, Boxes, ChevronRight, CircleAlert, CirclePause, ClipboardCheck, Cloud as CloudIcon, Compass, Download, Ellipsis, House, ListOrdered, Activity, MapPin,
  Egg, LayoutGrid, Monitor, Package, PanelLeftClose, PanelLeftOpen, Play, Puzzle, Settings, Square, Swords, Waypoints,
} from 'lucide-react'
import { desktop, receive, request, syncDialogTheme, useActive, useRunningPlugin, useRunningMap, useSnapshot } from './bridge'
import { mapName, t } from './text'
import { emergencyStop, useWorkspace, useWorkspaceState, Workspace, type Page } from './workspace'
import { IconButton, Loading, Notices, notify, report, useAction, ViewBoundary, type Icon } from './ui'
import Dashboard from './Dashboard'
const CommunityBoard = lazy(() => import('./CommunityBoard'))
import { ChartNoAxesCombined } from 'lucide-react'
import { appearanceKey, currentIcon, iconUrl, readAppearance, readColorMode, resolveTheme, skinFor } from './appearance'
import { QuickAppearance, type AppearanceProps } from './AppearancePanel'
import { OcrDialog } from './Readiness'
import { gameDisplay } from './gameDisplay'
import { SessionSwitch, SessionWindow } from './Session'
import { CloudSwitch, CloudWindow } from './Cloud'

const MapWorkspace = lazy(() => import('./map/MapWorkspace'))
const EggWorkspace = lazy(() => import('./map/EggWorkspace'))
const DailyChestsWorkspace = lazy(() => import('./map/DailyChestsWorkspace'))
const Plugins = lazy(() => import('./Plugins'))
const Tools = lazy(() => import('./Tools'))
const Workflow = lazy(() => import('./Workflow'))
const DiscoveryMap = lazy(() => import('./map/DiscoveryMap'))
const Preferences = lazy(() => import('./Preferences'))
const ResourceHub = lazy(() => import('./ResourceHub'))
const Diagnostics = lazy(() => import('./Diagnostics'))
const AtlasDialog = lazy(() => import('./map/AtlasDialog'))
const KiboCodex = lazy(() => import('./KiboCodex'))
const ExplorationArchive = lazy(() => import('./ExplorationArchive'))

function Rail({ folded, toggle, logo }: { folded: boolean; toggle: () => void; logo: string }) {
  const { page, go, draftChanged, settingsEdits, home, historyTab, setHistory, configure } = useWorkspace()
  const { boards, board, openBoard, disabledPlugins: hidden, starting, updateStatus } = useWorkspace()
  const active = useActive() || starting
  const running = useRunningPlugin()
  const nav = useRef<HTMLElement>(null)
  useLayoutEffect(() => {
    const node = nav.current
    if (!node) return
    const update = () => {
      node.classList.toggle('more-below', node.scrollTop + node.clientHeight < node.scrollHeight - 2)
    }
    const resize = new ResizeObserver(update)
    resize.observe(node)
    for (const group of node.children) resize.observe(group)
    node.addEventListener('scroll', update, { passive: true })
    const selected = node.querySelector('[aria-current]')?.getBoundingClientRect()
    const box = node.getBoundingClientRect()
    if (selected && selected.bottom > box.bottom - 18) node.scrollTop += selected.bottom - box.bottom + 18
    else if (selected && selected.top < box.top) node.scrollTop += selected.top - box.top
    update()
    return () => { resize.disconnect(); node.removeEventListener('scroll', update) }
  }, [page, historyTab, folded, hidden, running])
  function item(key: Page, label: string, Glyph: Icon, tab?: 'history' | 'discoveries') {
    const name = t('nav.' + label)
    return <button key={label} aria-label={name} title={folded ? name : undefined}
      aria-current={(page === key || (key === 'resources' && (page === 'workshop' || page === 'susu'))) && (!tab || tab === historyTab) ? 'page' : undefined}
      onClick={() => tab ? setHistory(tab) : go(key)}>
      <Glyph size={18} /><span>{name}</span>
      {key === 'editor' && draftChanged && <i aria-label={t('editor.unsaved')} />}
    </button>
  }
  return <aside className="rail">
    <div className="brand">
      <button className="brand-label" onClick={folded ? toggle : () => go('home')}
        title={folded ? t('nav.expand') : 'APAP NEXT'}
        aria-label={folded ? t('nav.expand') : 'APAP NEXT'}>
        <span className="brand-icon" aria-hidden="true">
          <img className="brand-logo" src={logo} width="46" height="46" alt="" />
          <span className="brand-expand"><PanelLeftOpen size={18} /></span>
        </span>
        <span className="brand-text">AzurPromilia<b>AutoPilot <em>NEXT</em></b></span>
      </button>
      {!folded && <IconButton className="brand-collapse" icon={PanelLeftClose} onClick={toggle}
        label={t('nav.collapse')} />}
    </div>
    <nav ref={nav} aria-label={t('nav.title')}>
      <div className="rail-group"><span className="group-label">{t('nav.overview')}</span>
        {item('home', 'home', House)}
        {home?.sessionChild && item('session', 'session', Monitor)}
        {!home?.sessionChild && home?.settings.cloud?.enabled === true && item('cloud', 'cloud', CloudIcon)}
      </div>
      <div className="rail-group"><span className="group-label">{t('nav.jobs')}</span>
        {!hidden.includes('patrol') && item('map', 'patrol', Compass)}
        {(!hidden.includes('farm_shiny') || !hidden.includes('farm')) &&
          item(running === 'farm' || hidden.includes('farm_shiny') ? 'farm' : 'farm_shiny', 'farm', Swords)}
        {!hidden.includes('egg') && item('egg', 'egg', Egg)}
        {!hidden.includes('dailyChests') && item('dailyChests', 'dailyChests', Package)}
        {boards.map(row => <button key={row.item.digest} aria-label={row.item.title} title={row.item.title}
          aria-current={page === 'community' && board?.row.item.digest === row.item.digest ? 'page' : undefined}
          onClick={() => void openBoard(row)}><Boxes size={18} /><span>{row.item.title}</span></button>)}
        {!hidden.includes('codex') && item('codex', 'codex', BookMarked)}
        {(!hidden.includes('overlay') || !hidden.includes('convert') || utilityKinds.some(key => key !== 'dailyChests' && key !== 'egg' && !hidden.includes(key))) && item('tools', 'tools', LayoutGrid)}
        {item('workflow', 'workflow', ListOrdered)}
      </div>
      <div className="rail-group"><span className="group-label">{t('nav.results')}</span>
        {item('history', 'discover', MapPin, 'discoveries')}
        {item('history', 'runs', ClipboardCheck, 'history')}
        {item('archive', 'archive', ChartNoAxesCombined)}
      </div>
      <div className="rail-group"><span className="group-label">{t('nav.creative')}</span>
        {item('editor', 'lines', Waypoints)}
        {item('resources', 'catalog', Boxes)}
        {item('plugins', 'plugins', Puzzle)}
      </div>
    </nav>
    <div className="rail-footer">
      {updateStatus?.release && updateStatus.state !== 'installing' && <div className="rail-tools rail-update">
        <button className="button primary compact" title={t('update.available')} aria-label={t('update.available')} onClick={() => {
          configure('general')
          document.getElementById('software-update')?.scrollIntoView({ block: 'start' })
        }}><Download size={15} /><span>{t('update.available')}</span></button>
      </div>}
      <div className="rail-tools">
        {active && <button className="rail-stop" title={t('task.stopAll')} aria-label={t('task.stop')} onClick={emergencyStop}>
          <Square size={14} fill="currentColor" />
        </button>}
        <button title={t('nav.diagnostics')} aria-label={t('nav.logs')} aria-current={page === 'diagnostics' ? 'page' : undefined} onClick={() => go('diagnostics')}>
          <Activity size={16} /><span>{t('nav.logs')}</span>
        </button>
        <button title={t('nav.settings')} aria-label={settingsEdits ? t('nav.settings') + ' · ' + t('settings.unsaved') : t('nav.settings')}
          aria-current={page === 'settings' ? 'page' : undefined} onClick={() => go('settings')}>
          <Settings size={16} /><span>{t('nav.settings')}</span>{settingsEdits && <i aria-hidden="true" />}
        </button>
      </div>
    </div>
  </aside>
}

function MapPicker() {
  const { home, selectMap, switchingMap, starting } = useWorkspace()
  const running = useRunningMap()
  const active = useActive()
  const current = running || home?.atlas.id
  if (!home) return null
  return <label className="head-map">
    <MapPin size={16} />
    <select aria-label={t('atlas.title')} value={current} disabled={active || switchingMap || starting}
      onChange={e => { void selectMap(e.target.value).catch(report) }}>
      {(home.atlases || [home.atlas]).map(a => <option key={a.id} value={a.id}>{mapName(a.id)}</option>)}
    </select>
  </label>
}

function Header({ appearance }: { appearance: AppearanceProps }) {
  const { page, go, configure, home, starting, historyTab, cloud, board } = useWorkspace()
  const data = useSnapshot()
  const shot = data?.screenshot
  const feedbackMark = data?.feedbackMark
  const seen = useRef(0)
  const seenMark = useRef(0)
  useEffect(() => {
    if (!shot || shot.sequence <= seen.current) return
    seen.current = shot.sequence
    if (shot.error) report(new Error(shot.error))
    else if (shot.file) notify(t('shot.saved', { file: shot.file }))
  }, [shot])
  useEffect(() => {
    if (!feedbackMark || feedbackMark.sequence <= seenMark.current) return
    seenMark.current = feedbackMark.sequence
    if (!feedbackMark.file) notify(t('task.captureFeedbackFailed'))
    else if (!feedbackMark.complete) notify(t('diagnostics.partial', { path: feedbackMark.file }))
    else if (feedbackMark.reason) notify(t('task.captureFeedbackReason', { reason: t(feedbackMark.reason), path: feedbackMark.file }))
    else notify(t('task.captureFeedbackDone', { path: feedbackMark.file }))
  }, [feedbackMark])
  const active = data?.state === 'running' || data?.state === 'paused'
  const canStop = active || starting || !!data?.hatchVisit || !!data?.device.heldCount
  const diagnostics = useAction()
  const paused = data?.state === 'paused'
  let status = !desktop ? 'shell.preview' : data?.device.state || 'shell.connecting'
  if (home?.sessionChild) {
    switch (status) {
      case 'device.idle': status = active || starting ? 'session.waitingGame' : 'session.connected'; break
      case 'device.missing': status = 'session.waitingGame'; break
      case 'device.noFrame': case 'device.black': status = 'session.captureError'; break
    }
  }
  if (status === 'device.live' && data?.pageCurrent) {
    status = data.overlay ? 'vision.overlay' : !data.page || data.page === 'ap.unknown' ? 'vision.unread' : 'vision.recognized'
  }
  const cloudMode = cloud.savedEnabled
  const display = gameDisplay(!!home?.sessionChild, data ? data.device.capture === 'cloud' : cloudMode, data?.displaySize)
  const uidFailure = data?.uidOverlayFailed
  useEffect(() => {
    if (uidFailure) notify(t('settings.uidOverlayFailed'))
  }, [uidFailure])
  const warningKey = uidFailure ? 'settings.uidOverlayFailed' : data?.childLetterbox ? 'display.letterbox' : display.warning
  const warning = warningKey && t(warningKey)
  if (cloudMode && !cloud.ready) status = cloud.labelKey
  else if (cloudMode && starting) status = 'cloud.wait.scene'
  const indicator = ['vision.recognized', 'session.connected'].includes(status) ? 'good'
    : ['device.noFrame', 'device.black', 'session.captureError'].includes(status) ? 'failed'
      : status === 'session.waitingGame' || data?.device.windowId ? 'paused' : ''
  return <header className="topbar">
    {page === 'home' ? <div className="home-title">
      <h1>AzurPromilia-AutoPilot <small>NEXT</small></h1>
      <p>{t('home.sub')}</p>
    </div> : page === 'resources' || page === 'workshop' || page === 'susu' ? <>
      <h1>{t('nav.resources')}</h1>
      <div className="segments hub-tabs" role="group" aria-label={t('nav.resources')}>
        <button aria-pressed={page !== 'workshop'} onClick={() => go('resources')}>{t('hub.browse')}</button>
        <button aria-pressed={page === 'workshop'} onClick={() => go('workshop')}>{t('nav.workshop')}</button>
      </div>
    </> : page === 'community' ? <h1>{board?.row.item.title}</h1> : <h1>{t('nav.' + (page === 'map' ? 'patrol' : page === 'history' ? historyTab === 'discoveries' ? 'discover' : 'runs' : page))}</h1>}
    <div className="topbar-spacer game-display" role="status" aria-atomic="true">
      {warning && <span className="display-warning" data-brief={t(uidFailure ? 'settings.uidOverlayAlert' : 'display.alert')} title={warning}>{warning}</span>}
      <span className="display-badge" data-warning={!!warning}
        title={warning || t(display.resolution ? 'display.requirement' : 'display.pendingHint')}>
        <span>{t(display.mode)}</span>
        <span>{display.resolution || t('display.pending')}</span>
      </span>
    </div>
    {data?.hatchVisit && <small className="line" title={t('home.autoVisitHint')}>{t('home.visitAt', {
      time: new Date(data.hatchVisit).toLocaleString(undefined, { month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit' })
    })}</small>}
    {page === 'home' && (home?.sessionChild || !home?.settings.cloud?.enabled) && <SessionSwitch />}
    {page === 'home' && <CloudSwitch />}
    {page === 'home' ? <MapPicker /> : <button className="device-link"
      onClick={() => cloudMode && page !== 'cloud' ? go('cloud') : configure(cloudMode ? 'cloud' : 'device')}
      title={t(status) + ' · ' + t(cloudMode ? 'settings.cloud' : 'settings.device')}>
      {cloudMode ? <CloudIcon size={16} /> : <Monitor size={16} />}<i className={'dot ' + indicator} />
      <span>{t(status)}</span><ChevronRight size={14} />
    </button>}
    {page === 'home' && <QuickAppearance {...appearance} settings={() => configure('appearance')} />}
    {canStop ? <>
    <div className="divider" />
    {active && page !== 'session' && <button className="button compact" onClick={() => {
      void request(paused ? 'resume' : 'pause').then(receive, report)
    }}>
      {paused ? <Play size={16} /> : <CirclePause size={16} />}{t(paused ? 'task.goOn' : 'task.pause')}
    </button>}
    <button className="button compact stop" disabled={!desktop}
      onClick={emergencyStop} title={t('task.stopAll')}>
      <Square size={13} fill="currentColor" />{t('task.stop')}
      {home?.sessionChild ? <kbd>F10</kbd> : data?.device.hotkeyReady && home && <kbd>{home.settings.device.stopKey}</kbd>}
    </button>
    <button className="button compact" disabled={!desktop}
      onClick={() => { void request('feedbackMark').catch(report) }} title={t('task.captureFeedbackHint')}>
      <Archive size={14} />{t('task.captureFeedback')}
      {!home?.sessionChild && <kbd>F11</kbd>}
    </button>
    </> : <IconButton icon={Archive} label={t('diagnostics.exportLogs')} disabled={!desktop || diagnostics.busy}
      onClick={() => diagnostics.run(async () => {
        const result = await request('diagnostics', { images: 0 })
        if (result) notify(t(result.complete ? 'diagnostics.saved' : 'diagnostics.partial', { path: result.path }))
      })}/>}
  </header>
}

function appearancePreference(key: string) {
  try { return localStorage.getItem(key) } catch { return null }
}
function rememberAppearance(key: string, value: string) {
  try { localStorage.setItem(key, value) } catch { /* Keep the in-memory preference. */ }
}

function Shell() {
  const { page, mapDialog, home, failure, retry, historyTab, disabledPlugins: hidden } = useWorkspace()
  const [appearance, setAppearance] = useState(() => readAppearance(appearancePreference(appearanceKey)))
  const icon = currentIcon(appearance)
  const [mode, setMode] = useState(() => readColorMode(appearancePreference('appearance')))
  const controls = { value: appearance, change: setAppearance, mode, setMode }
  const [folded, setFolded] = useState(() => {
    const setting = appearancePreference('rail')
    return setting ? setting === 'small' : window.innerWidth < 1160
  })
  useLayoutEffect(() => {
    const { dataset } = document.documentElement
    const media = window.matchMedia('(prefers-color-scheme: dark)')
    function applyTheme() {
      dataset.theme = resolveTheme(mode, media.matches)
      syncDialogTheme(icon)
    }
    dataset.palette = skinFor(appearance.palette)
    const favicon = document.querySelector<HTMLLinkElement>('link[rel="icon"]')
    if (favicon) favicon.href = './brand/' + icon + '.ico'
    applyTheme()
    rememberAppearance('appearance', mode)
    rememberAppearance(appearanceKey, JSON.stringify(appearance))
    if (mode !== 'system') return
    media.addEventListener('change', applyTheme)
    return () => media.removeEventListener('change', applyTheme)
  }, [mode, appearance, icon])
  function fold() {
    rememberAppearance('rail', !folded ? 'small' : 'wide')
    setFolded(!folded)
  }
  const isMap = (page === 'history' && historyTab === 'history') || page === 'farm' || page === 'farm_shiny' ||
    page === 'map' || page === 'editor'
  return <div className={'shell' + (folded ? ' folded' : '')}>
    <Rail folded={folded} toggle={fold} logo={iconUrl(icon)} />
    <main className={'screen-' + page}>
      <Header appearance={controls} />
      <div className="page-body">
      {failure ? <div role="alert" className="problem"><CircleAlert size={20} />{failure}
        <button className="button" onClick={retry}>{t('common.retry')}</button></div>
        : desktop && !home ? <Loading /> : <>
          <div className="map-screen" hidden={!isMap}>
            <ViewBoundary><Suspense fallback={<Loading />}><MapWorkspace key={home?.atlas.id} visible={isMap} /></Suspense></ViewBoundary>
          </div>
          {!isMap && <ViewBoundary key={page === 'workshop' || page === 'susu' ? 'resources' : page}><Suspense fallback={<Loading />}>
            {home?.awaitingStartup && <ConfirmStartup />}
            {page === 'home' && <Dashboard />}
            {page === 'archive' && <ExplorationArchive />}
            {page === 'session' && home?.sessionChild && <SessionWindow />}
            {page === 'cloud' && !home?.sessionChild && home?.settings.cloud?.enabled && <CloudWindow />}
            {page === 'egg' && <EggWorkspace />}
            {page === 'dailyChests' && <DailyChestsWorkspace />}
            {page === 'community' && <CommunityBoard />}
            {page === 'codex' && !hidden.includes('codex') && <KiboCodex />}
            {page === 'history' && <DiscoveryMap />}
            {page === 'workflow' && <Workflow />}
            {page === 'tools' && <Tools />}
            {page === 'plugins' && <Plugins />}
            {(page === 'resources' || page === 'workshop' || page === 'susu') &&
              <ResourceHub installed={page === 'workshop'} susu={page === 'susu'} />}
            {page === 'settings' && <Preferences appearance={controls} />}
            {page === 'diagnostics' && <Diagnostics />}
          </Suspense></ViewBoundary>}
          {mapDialog && <ViewBoundary><Suspense fallback={<Ellipsis className="spin" />}>
            <AtlasDialog />
          </Suspense></ViewBoundary>}
        </>}
      </div>
      <OcrDialog />
      <Notices />
    </main>
  </div>
}

// Mount inside the same error and suspense boundaries as the first usable page.
function ConfirmStartup() {
  useEffect(() => { void request('confirmUpdate').catch(report) }, [])
  return null
}

export function App() {
  const workspace = useWorkspaceState()
  return <Workspace.Provider value={workspace}><Shell /></Workspace.Provider>
}
