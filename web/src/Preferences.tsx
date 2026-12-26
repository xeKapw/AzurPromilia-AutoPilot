import { useEffect, useRef, useState } from 'react'
import { AppWindow, Check, Cloud as CloudIcon, FolderOpen, HardDrive, Keyboard, Languages, LoaderCircle, Map, Monitor, Palette, RefreshCw, RotateCcw, Settings2 } from 'lucide-react'
import { receive, request, useActive, useSnapshot } from './bridge'
import { ThirdParty } from './Diagnostics'
import { UpdatePanel } from './UpdatePanel'
import type { Channel, CloudSettings, CombatDisplay, Commands, DeviceOptions, Settings, WindowItem } from './model'
import { t, time } from './text'
import { Blank, Caption, Dialog, Fact, Field, IconButton, notify, Numeric, report, Segments, Switch, useAction, validNumber } from './ui'
import { useWorkspace } from './workspace'
import { OcrLine } from './Readiness'
import { SessionRestore } from './Session'
import AppearancePanel, { type AppearanceProps } from './AppearancePanel'
import './preferences.css'

const tabs = [
  { key: 'device', title: t('settings.device'), icon: Monitor },
  { key: 'cloud', title: t('settings.cloud'), icon: CloudIcon },
  { key: 'keys', title: t('settings.keys'), icon: Keyboard },
  { key: 'map', title: t('settings.map'), icon: Map },
  { key: 'storage', title: t('storage.title'), icon: HardDrive },
  { key: 'appearance', title: t('settings.appearance'), icon: Palette },
  { key: 'general', title: t('settings.general'), icon: Settings2 },
] as const
type SectionProps = { settings: Settings; update: (fields: Partial<Settings>) => void }

function CombatDiagnostics() {
  const saved = useSnapshot()?.overlayOptions
  const { busy, run } = useAction()
  const options = saved?.combat ?? { enabled: false, regions: true, names: false, unpaired: false }
  const set = (patch: Partial<CombatDisplay>) => void run(async () => {
    receive(await request('combatOverlay', { ...options, ...patch }))
  })
  return <section className="panel panel-section stack">
    <Switch label={t('boxes.title')} help={t('boxes.help')} disabled={busy || !saved}
      checked={options.enabled} onChange={enabled => set({ enabled })} />
    {options.enabled && <>
      <div className="two">
        <Switch label={t('boxes.regions')} help={t('boxes.regionHelp')} checked={options.regions}
          disabled={busy} onChange={regions => set({ regions })} />
        <Switch label={t('boxes.names')} help={t('boxes.nameHelp')} checked={options.names}
          disabled={busy} onChange={names => set({ names })} />
      </div>
      <Switch label={t('boxes.unpaired')} help={t('boxes.unpairedHelp')} checked={options.unpaired}
        disabled={busy} onChange={unpaired => set({ unpaired })} />
      <small>{t('boxes.legend')}</small>
    </>}
  </section>
}

function Device({ settings, update }: SectionProps) {
  const [windows, setWindows] = useState<WindowItem[]>([])
  const [refresh, reload] = useState(0)
  const { busy, run } = useAction()
  const { device } = settings
  const set = (fields: Partial<DeviceOptions>) => update({ device: { ...device, ...fields } })
  useEffect(() => {
    let live = true
    request('windows').then(rows => { if (live) setWindows(rows) }, report)
    return () => { live = false }
  }, [refresh])
  return <>
    <section className="panel panel-section stack">
      <Caption>{t('settings.window')}</Caption>
      <div className="h-stack bottom">
        <Field label={t('settings.bind')} className="fill">
          <select value={device.windowId} onChange={e => {
            const windowId = Number(e.target.value)
            const match = windows.find(win => win.windowId === windowId)
            set({ windowId, processName: match?.processName ?? device.processName })
          }}>
            <option value={0}>{t('settings.autoWindow')}</option>
            {device.windowId > 0 && !windows.some(win => win.windowId === device.windowId) &&
              <option value={device.windowId}>{t('settings.oldWindow', { id: device.windowId })}</option>}
            {windows.map(win => <option key={win.windowId} value={win.windowId}>{t('settings.windowTitle', {
              title: win.title, process: win.processName, w: win.width, h: win.height,
            })}</option>)}
          </select>
        </Field>
        <IconButton label={t('settings.chooseWindow')} icon={RefreshCw} onClick={() => reload(n => n + 1)} />
      </div>
      <div className="two">
        <Field label={t('settings.process')} help={t('settings.windowHelp')}>
          <input value={device.processName} onChange={e => set({ processName: e.target.value, windowId: 0 })} />
        </Field>
        <Field label={t('settings.capture')} help={t('settings.captureHelp')}>
          <select value={device.capture} onChange={e => set({ capture: e.target.value as DeviceOptions['capture'] })}>
            {['auto', 'wgc', 'dxgi', 'gdi', 'printWindow'].map(key =>
              <option key={key} value={key}>{t('capture.' + key)}</option>)}
          </select>
        </Field>
      </div>
      <Switch label={t('settings.showPreview')} help={t('settings.previewHelp')} checked={settings.showPreview}
        onChange={showPreview => update({ showPreview })} />
    </section>
    <CombatDiagnostics />
    <section className="panel panel-section stack">
      <Caption>{t('settings.cpuTitle')}</Caption>
      <Switch label={t('settings.cpuExclude')} help={t('settings.cpuExcludeHelp')} checked={settings.excludeFirstCore}
        onChange={excludeFirstCore => update({ excludeFirstCore })} />
      <Field label={t('settings.cpuPriority')} help={t('settings.cpuPriorityHelp')}>
        <select value={settings.gamePriority} onChange={e => update({ gamePriority: e.target.value as Settings['gamePriority'] })}>
          {(['original', 'idle', 'belowNormal', 'normal', 'aboveNormal', 'high'] as const).map(value =>
            <option key={value} value={value}>{t('settings.cpuLevel.' + value)}</option>)}
        </select>
      </Field>
    </section>
    <section className="panel panel-section stack">
      <Switch label={t('settings.autoElevate')} help={t('settings.elevateHelp')} checked={settings.autoElevate}
        onChange={autoElevate => update({ autoElevate })} />
      <Switch label={t('settings.restart')} help={t('settings.restartHelp')} checked={settings.autoRestart}
        onChange={autoRestart => update({ autoRestart })} />
      <div className="h-stack bottom">
        <Field label={t('settings.path')} className="fill">
          <input value={settings.gameExe} readOnly placeholder={t('settings.gamePath')} />
        </Field>
        <button className="button" disabled={busy} onClick={() => run(async () => {
          const gameExe = await request('chooseExe')
          if (gameExe) update({ gameExe })
        })}><FolderOpen size={16} />{t('settings.chooseExe')}</button>
      </div>
      <div className="h-stack bottom">
        <Field label={t('settings.launcherPath')} className="fill">
          <input value={settings.launcherExe} readOnly placeholder={t('settings.launcherPlaceholder')} />
        </Field>
        <button className="button" disabled={busy} onClick={() => run(async () => {
          const launcherExe = await request('chooseLauncher')
          if (launcherExe) update({ launcherExe })
        })}><FolderOpen size={16} />{t('settings.chooseLauncher')}</button>
      </div>
    </section>
  </>
}

function Cloud({ settings, update }: SectionProps) {
  const { home, cloud: cloudState, cloudError, cloudPending, cloudConnect, cloudDisconnect, cloudLogin, starting, savingSettings } = useWorkspace()
  const { busy, run } = useAction()
  const active = useActive()
  const cloud: CloudSettings = {
    enabled: !!settings.cloud?.enabled,
    browserPath: settings.cloud?.browserPath ?? '',
    profileDirectory: settings.cloud?.profileDirectory ?? '',
  }
  const set = (fields: Partial<CloudSettings>) => update({ cloud: { ...cloud, ...fields } })
  const saved = home?.settings.cloud
  const draftChanged = cloud.enabled !== !!saved?.enabled || cloud.browserPath !== (saved?.browserPath ?? '') ||
    cloud.profileDirectory !== (saved?.profileDirectory ?? '')
  const blocked = busy || active || starting || savingSettings || cloudPending !== ''
  const connect = cloudState.runtimeEnabled && !cloudState.connected && !cloudState.restartRequired && !draftChanged && !blocked
  const disconnect = cloudState.runtimeEnabled && cloudState.connected && !blocked
  const login = cloudState.runtimeEnabled && !cloudState.connected && !cloudState.restartRequired && !draftChanged && !blocked
  const tone = cloudState.ready ? 'tag good' : cloudState.restartRequired || cloudState.state === 'error' ? 'tag warning' : 'tag'
  return <section className="panel panel-section stack">
    <Caption>{t('settings.cloud')}</Caption>
    <Switch label={t('settings.cloudEnabled')} help={t('settings.cloudEnabledHelp')} checked={cloud.enabled}
      onChange={enabled => set({ enabled })} />
    <Field label={t('settings.cloudBrowser')} help={t('settings.cloudBrowserHelp')}>
      <input value={cloud.browserPath} placeholder={t('settings.cloudBrowserPlaceholder')}
        onChange={e => set({ browserPath: e.target.value })} />
    </Field>
    <Field label={t('settings.cloudProfile')} help={t('settings.cloudProfileHelp')}>
      <input value={cloud.profileDirectory} placeholder={t('settings.cloudProfilePlaceholder')}
        onChange={e => set({ profileDirectory: e.target.value })} />
    </Field>
    <div className="h-stack" style={{ flexWrap: 'wrap' }}>
      <button className="button primary" disabled={!connect} onClick={() => void run(cloudConnect)}>
        {cloudPending === 'connect' && <LoaderCircle className="spin" size={15} />}
        {t(cloudPending === 'connect' ? 'cloud.pending.connect' : 'settings.cloudConnect')}
      </button>
      <button className="button" disabled={!disconnect} onClick={() => void run(cloudDisconnect)}>
        {cloudPending === 'disconnect' && <LoaderCircle className="spin" size={15} />}
        {t(cloudPending === 'disconnect' ? 'cloud.pending.disconnect' : 'settings.cloudDisconnect')}
      </button>
      <button className="button" disabled={!login} onClick={() => void run(cloudLogin)}>
        {cloudPending === 'login' && <LoaderCircle className="spin" size={15} />}
        {t(cloudPending === 'login' ? 'cloud.pending.login' : 'settings.cloudLogin')}
      </button>
    </div>
    <div className="stack">
      {!cloudState.loaded && cloudPending === '' ? <p role="status">{t('common.loading')}</p> : <div className="h-stack" style={{ flexWrap: 'wrap' }}>
        <span className={tone} role="status">{t(cloudState.labelKey)}</span>
        {cloudState.loaded && cloudState.detailKey && <small>{t(cloudState.detailKey)}</small>}
      </div>}
      {cloudError && <p className="warning" role="alert">{t('cloud.statusError')}</p>}
      <small>{t(cloudState.savedEnabled ? 'cloud.saved.cloud' : 'cloud.saved.local')}</small>
      {cloudState.loaded && <small>{t(cloudState.runtimeEnabled ? 'cloud.runtime.cloud' : 'cloud.runtime.local')}</small>}
      {cloudState.restartRequired && <p className="warning">{t('cloud.restartPending')}</p>}
      {draftChanged && <p className="warning">{t('cloud.draftPending')}</p>}
    </div>
    <small>{t('settings.cloudHint')}</small>
  </section>
}

const codeMap: Record<string, string> = {
  Space: 'Space',
  Escape: 'Escape',
  Tab: 'Tab',
  Backspace: 'Backspace',
  Enter: 'Enter',
  CapsLock: 'CapsLock',
  PageUp: 'PageUp',
  PageDown: 'PageDown',
  End: 'End',
  Home: 'Home',
  ArrowLeft: 'Left',
  ArrowUp: 'Up',
  ArrowRight: 'Right',
  ArrowDown: 'Down',
  Insert: 'Insert',
  Delete: 'Delete',
  Pause: 'Pause',
  ShiftLeft: 'Shift',
  ShiftRight: 'RShift',
  ControlLeft: 'Ctrl',
  ControlRight: 'RCtrl',
  AltLeft: 'Alt',
  AltRight: 'RAlt',
  Semicolon: ';',
  Equal: '=',
  Comma: ',',
  Minus: '-',
  Period: '.',
  Slash: '/',
  Backquote: '`',
  BracketLeft: '[',
  Backslash: '\\',
  BracketRight: ']',
  Quote: "'",
}
const modifierKeyNames = new Set(['Shift', 'RShift', 'Ctrl', 'RCtrl', 'Alt', 'RAlt'])

function captureKeyName(event: KeyboardEvent): string | undefined {
  const { code, key } = event
  if (code in codeMap) return codeMap[code]
  if (/^Key[A-Z]$/.test(code)) return code.slice(3)
  if (/^Digit[0-9]$/.test(code)) return code.slice(5)
  if (/^F([1-9]|1[0-9]|2[0-4])$/.test(code)) return code
  if (/^[a-zA-Z0-9]$/.test(key)) return key.toUpperCase()
  if (/^F([1-9]|1[0-9]|2[0-4])$/i.test(key)) return key.toUpperCase()
  return undefined
}

export function KeyCapture({ value, onChange, hotkey = false, combination = false, mouse = false }: {
  value: string; onChange: (key: string) => void; hotkey?: boolean; combination?: boolean; mouse?: boolean
}) {
  const [listening, setListening] = useState(false)
  useEffect(() => {
    if (!listening) return
    function onKeyDown(event: KeyboardEvent) {
      event.preventDefault()
      event.stopPropagation()
      if (event.repeat) return
      if ((hotkey || combination) && event.code === 'Escape') {
        setListening(false)
        return
      }
      const next = captureKeyName(event)
      if (combination && (modifierKeyNames.has(next ?? '') || event.key === 'Meta')) return
      if (!next || (hotkey && modifierKeyNames.has(next))) {
        notify(t('settings.keyUnsupported'))
        return
      }
      if (hotkey && next === 'F12') {
        notify(t('settings.stopKeyReserved'))
        return
      }
      onChange(combination ? [event.ctrlKey && 'Ctrl', event.altKey && 'Alt', event.shiftKey && 'Shift',
        event.metaKey && 'Win', next].filter(Boolean).join('+') : next)
      setListening(false)
    }
    window.addEventListener('keydown', onKeyDown, true)
    return () => window.removeEventListener('keydown', onKeyDown, true)
  }, [listening, hotkey, combination, onChange])

  return <button type="button" className={'key-capture' + (listening ? ' listening' : '')}
    aria-pressed={listening}
    onClick={() => {
      if (mouse && listening) {
        onChange('LButton')
        setListening(false)
      } else setListening(active => !active)
    }}
    onContextMenu={event => {
      if (!mouse) return
      event.preventDefault()
      if (listening) {
        onChange('RButton')
        setListening(false)
      }
    }}
    onBlur={() => setListening(false)}>
    {listening ? <span className="key-prompt"><i className="key-pulse" />{t(combination ? 'hud.shortcutPress' : hotkey ? 'settings.stopKeyCancel' : mouse ? 'settings.mousePress' : 'settings.keyPress')}</span>
      : <>
        <kbd className="key-badge">{value === 'LButton' || value === 'RButton' ? t('key.' + value) : value || t('settings.neutral')}</kbd>
        <span className="key-hint">{t('settings.keyClick')}</span>
      </>}
  </button>
}
function Keys({ settings, update }: SectionProps) {
  const { home } = useWorkspace()
  const { device, bindings } = settings
  const legacyMovement = Object.entries({ forward: 'W', backward: 'S', left: 'A', right: 'D' })
    .filter(([key, standard]) => bindings[key] && bindings[key] !== standard).map(([key]) => key)
  const groups = [
    ['base', ['interact', 'jump', 'mount', 'descend', ...legacyMovement]],
    ['combat', ['attack', 'skillE', 'skillR', 'skillQ', 'counter', 'sprint', 'combo']],
    ['interface', ['menu', 'map', 'rewards']],
  ] as const
  return <>
    <section className="panel panel-section stack">
      <Caption>{t('settings.input')}</Caption>
      <p>{t('settings.inputHelp')}</p>
      <div className="three">
        {(Object.keys(device.input) as (keyof DeviceOptions['input'])[]).map(key =>
          <Field key={key} label={t('input.' + key)}>
            <select value={device.input[key]} onChange={e => update({
              device: { ...device, input: { ...device.input, [key]: e.target.value as Channel } },
            })}>
              <option value="sendInput">{t('input.sendInput')}</option>
              <option value="postMessage">{t('input.postMessage')}</option>
            </select>
          </Field>)}
        <Field label={t('settings.stop')}>
          {home?.sessionChild ? <span>{t('session.key')}</span> : <KeyCapture value={device.stopKey} hotkey onChange={stopKey => update({ device: { ...device, stopKey } })} />}
        </Field>
      </div>
    </section>
    <section className="panel panel-section stack">
      <Caption>{t('settings.binding')}</Caption>
      <p>{t('settings.keyHelp')}</p>
      {groups.map(([name, keys]) => <div className="binding-group" key={name}>
        <strong>{t('keys.' + name)}</strong>
        <div className="three">
          {keys.map(key => <Field key={key} label={t('key.' + key)}>
            <KeyCapture value={bindings[key]} mouse={key === 'attack' || key === 'counter'}
              onChange={next => update({ bindings: { ...bindings, [key]: next } })} />
          </Field>)}
        </div>
      </div>)}
    </section>
  </>
}

const limits = {
  turnPixelsPerDegree: { min: 0.1, max: 100 },
  moveMetersPerSecond: { min: 0.5, max: 100 },
  miniPixelsPerMeter: { min: 0.01, max: 100 },
  routeRetries: { min: 0, max: 5, step: 1 },
  reviewMeters: { min: 10, max: 1000, step: 1 },
  switchSeconds: { min: 1.8, max: 12, step: 0.1 },
}
const scales = Object.keys(limits) as (keyof typeof limits)[]

function partyIssue(settings: Settings) {
  if (!settings.switchParty) return ''
  const keys = new Set(settings.partyKeys.split(/[,，\s]+/).filter(Boolean))
  if (keys.size < 2 || [...keys].some(key => !/^[1-4]$/.test(key))) return 'settings.partyInvalid'
  if ([settings.device.stopKey, ...Object.values(settings.bindings)].some(key => keys.has(key)))
    return 'settings.partyConflict'
  return ''
}

function PatrolOptions({ settings, update }: SectionProps) {
  const issue = partyIssue(settings)
  return <section className="panel panel-section stack">
    <Caption>{t('settings.patrol')}</Caption>
    <div className="two">
      <Field label={t('settings.routeRetries')} help={t('settings.retriesHelp')}>
        <Numeric value={settings.routeRetries} {...limits.routeRetries} onChange={routeRetries => update({ routeRetries })} />
      </Field>
      <Field label={t('settings.reviewMeters')} help={t('settings.reviewHelp')}>
        <Numeric value={settings.reviewMeters} {...limits.reviewMeters} onChange={reviewMeters => update({ reviewMeters })} />
      </Field>
    </div>
    <small>{t('settings.timedHelp')}</small>
    <Switch label={t('settings.calibrateFlight')} help={t('settings.calibrateHelp')} checked={settings.calibrateFlight}
      onChange={calibrateFlight => update({ calibrateFlight })} />
    <Switch label={t('settings.healBetweenBosses')} help={t('settings.healBetweenBossesHelp')} checked={settings.healBetweenBosses}
      onChange={healBetweenBosses => update({ healBetweenBosses })} />
    <Switch label={t('settings.travelSprint')} help={t('settings.travelSprintHelp')} checked={settings.travelSprint}
      onChange={travelSprint => update({ travelSprint })} />
    <Switch label={t('settings.rejoinFlight')} help={t('settings.rejoinHelp')} checked={settings.rejoinFlight}
      onChange={rejoinFlight => update({ rejoinFlight })} />
    <Switch label={t('settings.switchParty')} help={t('settings.switchHelp')} checked={settings.switchParty}
      onChange={switchParty => update({ switchParty })} />
    <div className="two">
      <Field label={t('settings.switchSeconds')} help={t('settings.secondsHelp')}>
        <Numeric value={settings.switchSeconds} {...limits.switchSeconds} onChange={switchSeconds => update({ switchSeconds })} />
      </Field>
      <Field label={t('settings.partyKeys')} help={t('settings.partyHelp')}>
        <input value={settings.partyKeys} aria-invalid={!!issue} maxLength={32}
          onChange={e => update({ partyKeys: e.target.value })} />
        {issue && <small role="alert" className="field-error">{t(issue)}</small>}
      </Field>
    </div>
  </section>
}

function TurnStatus() {
  const value = useSnapshot()?.learnedTurn
  const active = useActive()
  const { run, busy } = useAction()
  return <div className="h-stack">
    <small className="fill">{value == null ? t('settings.turnLearning') : t('settings.turnLearned', { n: value.toFixed(2) })}</small>
    {value != null && <button className="link" disabled={active || busy}
      onClick={() => run(async () => { receive(await request('resetTurn')) })}>
      <RotateCcw size={14}/>{t('settings.turnReset')}
    </button>}
  </div>
}

function Calibration({ settings, update }: SectionProps) {
  const { home, showMapDialog, scrollToAtlas } = useWorkspace()
  const panel = useRef<HTMLElement>(null)
  useEffect(() => {
    if (!scrollToAtlas.current || !panel.current) return
    panel.current.scrollIntoView({ block: 'start' })
    scrollToAtlas.current = false
  }, [home, scrollToAtlas])
  if (!home) return null
  const { atlas } = home
  return <>
    <PatrolOptions settings={settings} update={update} />
    <section ref={panel} className="panel panel-section stack">
      <Caption side={<span className="tag">{t(atlas.hasImage ? 'atlas.loaded' : 'atlas.empty')}</span>}>
        {t('atlas.title')}
      </Caption>
      <div className="stat-grid">
        <Fact label={t('atlas.id')}>{atlas.id}</Fact>
        <Fact label={t('atlas.version')}>{atlas.version}</Fact>
        <Fact label={t('atlas.size')}>{t('unit.pixels', { width: atlas.width, height: atlas.height })}</Fact>
        <Fact label={t('atlas.ratio')}>{atlas.metersPerPixel}</Fact>
        <Fact label={t('atlas.bounds')}>{t('atlas.boundsInfo', {
          width: (atlas.width * atlas.metersPerPixel).toFixed(1), height: (atlas.height * atlas.metersPerPixel).toFixed(1),
        })}</Fact>
      </div>
      <div className="h-stack">
        <button className="button primary" onClick={() => showMapDialog('download')}>{t('atlas.download')}</button>
        <button className="button" onClick={() => showMapDialog('import')}>{t(atlas.hasImage ? 'atlas.replace' : 'atlas.import')}</button>
        <button className="button" onClick={() => showMapDialog('calibrate')}>{t('atlas.calibrate')}</button>
      </div>
    </section>
    <section className="panel panel-section stack">
      <Caption>{t('settings.mapScale')}</Caption>
      <div className="three">
        <Field label={t('settings.sensitivity')}>
          <Numeric value={settings.turnPixelsPerDegree} {...limits.turnPixelsPerDegree} onChange={turnPixelsPerDegree => update({ turnPixelsPerDegree })} />
        </Field>
        <Field label={t('settings.moveSpeed')}>
          <Numeric value={settings.moveMetersPerSecond} {...limits.moveMetersPerSecond} onChange={moveMetersPerSecond => update({ moveMetersPerSecond })} />
        </Field>
        <Field label={t('settings.miniRatio')} help={t('settings.miniRatioHelp')}>
          <Numeric value={settings.miniPixelsPerMeter} {...limits.miniPixelsPerMeter} onChange={miniPixelsPerMeter => update({ miniPixelsPerMeter })} />
        </Field>
      </div>
      <TurnStatus/>
    </section>
  </>
}
function General({ settings, update }: SectionProps) {
  const { home } = useWorkspace()
  const { run, busy } = useAction()
  return <>
    <UpdatePanel />
    <SessionRestore clean={settings.sessionClean !== false} change={sessionClean => update({ sessionClean })} />
    <section className="panel panel-section stack">
      <Caption><span className="h-stack"><Languages size={17} />{t('settings.language')}</span></Caption>
      <div className="two">
        <Field label={t('settings.ui')}><select disabled value={settings.uiLocale}>
          <option value="zh-CN">{t('settings.zhCN')}</option>
        </select></Field>
        <Field label={t('settings.game')} help={t(settings.gameLocale === 'ja-JP' ? 'jp.help' : settings.gameLocale === 'zh-TW' ? 'settings.twHelp' : 'settings.gameHelp')}>
          <select disabled={settings.gameLocale === 'ja-JP'} value={settings.gameLocale} onChange={e => update({ gameLocale: e.target.value })}>
            <option value="zh-CN">{t('settings.zhCN')}</option>
            <option value="zh-TW">{t('settings.zhTW')}</option>
            {settings.gameLocale === 'ja-JP' && <option value="ja-JP">{t('jp.language')}</option>}
          </select>
        </Field>
      </div>
      <Field label={t('settings.ocrEngine')} help={t('settings.ocrEngineHelp')}>
        <select disabled={settings.gameLocale === 'ja-JP'} value={settings.ocrEngine} onChange={e => update({ ocrEngine: e.target.value as Settings['ocrEngine'] })}>
          <option value="windows">{t('settings.ocrWindows')}</option>
          <option value="hybrid">{t('settings.ocrHybrid')}</option>
          <option value="onnx">{t('settings.ocrOnnx')}</option>
        </select>
      </Field>
      {settings.gameLocale === home?.settings.gameLocale && settings.ocrEngine === home.settings.ocrEngine && <OcrLine />}
    </section>
    <section className="panel panel-section stack">
      <Caption>{t('settings.catalog')}</Caption>
      <Field label={t('settings.catalogUrl')} help={t('settings.urlTip')}>
        <input type="url" placeholder={t('settings.urlPlaceholder')} value={settings.catalogUrl}
          onChange={e => update({ catalogUrl: e.target.value })} />
      </Field>
    </section>
    <section className="panel panel-section stack">
      <Caption side={<button className="link" disabled={busy} onClick={() => run(() => request('openData'))}>
        <FolderOpen size={15} />{t('diagnostics.openData')}
      </button>}>{t('settings.devicePath')}</Caption>
      <p className="copy">{home?.dataRoot}</p>
      <ThirdParty />
    </section>
  </>
}

const storageGroups = ['maps', 'review', 'legacy', 'shots', 'logs', 'exports', 'database', 'cache', 'webview', 'calibration', 'backups', 'other']
const toolGroups = ['eggState', 'eggImages', 'eggJaState', 'eggJaImages', 'tools', 'workshop']
const toolCategories = ['state', 'evidence', 'cache', 'unknown'] as const
const storageScopes = ['history', 'images', 'legacy', 'eggImages', 'eggJaImages', 'logs', 'exports', 'shots', 'cache'] as const

function isEggScope(key: string): key is keyof Commands['storageUsage'][1]['eggDetails'] {
  return key === 'eggImages' || key === 'eggJaImages'
}

function fileSize(bytes: number) {
  const units = ['B', 'KiB', 'MiB', 'GiB', 'TiB']
  let unit = 0
  while (bytes >= 1024 && unit < units.length - 1) {
    bytes /= 1024
    unit++
  }
  return bytes.toLocaleString('zh-CN', { maximumFractionDigits: 2 }) + ' ' + units[unit]
}

function useStorageUsage() {
  const { home } = useWorkspace()
  const [revision, setRevision] = useState(0)
  const [usage, setUsage] = useState<Commands['storageUsage'][1]>()
  const [loading, setLoading] = useState(true)
  useEffect(() => {
    let current = true
    setLoading(true)
    request('storageUsage').then(data => {
      if (current) setUsage(data)
    }).catch(() => {
      if (current) setUsage(undefined)
    }).finally(() => { if (current) setLoading(false) })
    return () => { current = false }
  }, [revision])
  const tools = (usage?.toolData ?? []).map(data => {
    const { japanese, pack, tool } = data
    const plugin = home?.plugins.find(p => p.id === tool)
    const name = t('storage.toolName', {
      profile: t(japanese ? 'storage.japaneseProfile' : 'storage.defaultProfile'),
      pack: pack ? t('storage.workshopPack', { pack }) : t('storage.builtin'),
      tool: plugin ? t('storage.pluginName', { name: t(plugin.nameKey), id: tool }) : tool,
    })
    return { key: JSON.stringify([japanese, pack, tool]), name, target: { japanese, pack, tool }, data }
  })
  return { usage, tools, loading, refresh: () => setRevision(n => n + 1) }
}

function StorageUsage({ usage, tools, loading, refresh, busy }: ReturnType<typeof useStorageUsage> & { busy: boolean }) {
  const { home } = useWorkspace()
  const groups = [...storageGroups, ...toolGroups]
  const total = groups.reduce((sum, key) => sum + (usage?.groups[key]?.bytes ?? 0), 0)
  function item(key: string) {
    const group = usage?.groups[key]
    const detail = isEggScope(key) ? usage?.eggDetails[key] : undefined
    const rule = !detail ? t('storage.rule.' + (key === 'eggJaState' ? 'eggState' : key))
      : detail.unavailable ? t('storage.eggUnavailable')
      : t('storage.eggDetails', { missing: detail.missing, orphan: detail.orphan })
    return <div key={key}>
      <i className={key} /><span>{t('storage.group.' + key)}</span>
      <small>{t('storage.fileCount', { count: (group?.count ?? 0).toLocaleString('zh-CN') })}</small>
      <strong>{fileSize(group?.bytes ?? 0)}</strong>
      <small className="storage-rule">{rule}</small>
    </div>
  }
  return <section className="panel panel-section stack storage-usage" aria-busy={loading}>
    <Caption side={<div className="h-stack">
      <button className="link" onClick={() => void request('openData').catch(report)} title={home?.dataRoot}>
        <FolderOpen size={15} />{t('diagnostics.openData')}
      </button>
      <IconButton icon={RefreshCw} label={t('storage.refresh')} disabled={loading || busy} onClick={refresh} />
    </div>}>{t(usage?.partial ? 'storage.partialUsage' : 'storage.usage')} {usage && <strong>{loading ? t('common.loading') : fileSize(total)}</strong>}</Caption>
    {usage ? <>
      <small>{t('storage.usageHelp')}</small>
      <div className="storage-bar" aria-hidden="true">
        {groups.map(key => <i key={key} className={key} style={{ flexGrow: usage.groups[key]?.bytes ?? 0 }} />)}
      </div>
      <div className="storage-items">{storageGroups.map(item)}</div>
      <Caption>{t('storage.toolData')}</Caption>
      <div className="storage-items">{toolGroups.map(item)}</div>
      {tools.length > 0 && <div className="storage-tools">
        <small>{t('storage.privateTools')}</small>
        {tools.map(({ key, name, data }) => <div key={key} className="storage-tool">
          <div className="h-stack">
            <strong className="fill">{name}</strong>
            <strong>{fileSize(toolCategories.reduce((sum, category) => sum + data[category], 0))}</strong>
          </div>
          <div className="storage-categories">
            {toolCategories.map(category => <Fact key={category} label={t('storage.tool.' + category)}>
              {fileSize(data[category])}
            </Fact>)}
          </div>
        </div>)}
      </div>}
      {usage.toolRuns.length > 0 && <details className="storage-runs">
        <summary>{t('storage.toolRuns')}</summary>
        <div className="stat-grid">
          {usage.toolRuns.map(({ plugin, count, oldest }) => <Fact key={plugin}
            label={t(home?.plugins.find(p => p.id === plugin)?.nameKey ?? 'task.' + plugin)}>
            {t('storage.runDetails', { count: count.toLocaleString('zh-CN'), time: new Date(oldest).toLocaleString('zh-CN') })}
          </Fact>)}
        </div>
      </details>}
      <small className="copy">{t(usage.partial ? 'storage.partial' : 'storage.current')} {home?.dataRoot}</small>
    </> : <p role="status">{t(loading ? 'common.loading' : 'storage.scanFailed')}</p>}
  </section>
}

function Storage({ settings, update }: SectionProps) {
  const active = useActive()
  const { busy, run } = useAction()
  const [selection, setSelection] = useState('history')
  const [days, setDays] = useState(7)
  const [preview, setPreview] = useState<Commands['previewStorage'][1]>()
  const [confirmed, setConfirmed] = useState(false)
  const [result, setResult] = useState('')
  const storage = useStorageUsage()
  const cacheTools = storage.tools.filter(row => row.data.cacheFiles > 0)
  const selected = cacheTools.find(row => row.key === selection)
  const scope = storageScopes.find(key => key === selection) ?? 'toolCache'
  const query: Commands['previewStorage'][0] | undefined = scope === 'toolCache'
    ? selected && { scope, days, ...selected.target } : { scope, days }
  const history = preview?.history
  const hasItems = history ? history.runs + history.batches + history.discoveries > 0 : !!preview?.count
  const close = () => { setPreview(undefined); setConfirmed(false) }
  const scopeName = selected ? t('storage.toolCacheName', { name: selected.name }) : t('storage.' + scope)
  const eggImages = isEggScope(scope)
  const unavailable = eggImages && storage.usage?.eggDetails[scope].unavailable
  const disabled = active || busy || unavailable || !query || ((eggImages || scope === 'toolCache') && storage.loading)
  const scopeHelp = t(eggImages ? 'storage.eggHelp' : `storage.${scope}Help`)
  const reviewImages = scope === 'images' || scope === 'legacy'
  const cutoffLabel = eggImages ? 'storage.eggBefore' : history || reviewImages ? 'storage.before' : 'storage.modifiedBefore'
  const age = days === 0 ? t('storage.allClosed') : t('storage.olderThan', { days })
  async function clean() {
    if (!preview || !confirmed || disabled) return
    try {
      const done = await request('cleanStorage', { id: preview.id })
      setResult(history ? t('storage.done', { runs: history.runs, discoveries: history.discoveries })
        : t('storage.filesDone', { scope: scopeName, count: done.count, size: fileSize(done.bytes), skipped: done.skipped }))
    } finally {
      storage.refresh()
      close()
    }
  }
  return <>
    <StorageUsage {...storage} busy={busy || !!preview} />
    <section className="panel panel-section stack">
      <Caption>{t('storage.manual')}</Caption>
      <div className="two">
        <Field label={t('storage.scope')}>
          <select disabled={busy} value={selection} onChange={e => {
            const next = e.target.value
            close()
            setSelection(next)
            setDays(next === 'images' ? 1 : 7)
            setResult('')
          }}>
            {!query && <option disabled value={selection}>{t('storage.chooseScope')}</option>}
            {storageScopes.map(key => <option key={key} value={key}>{t('storage.' + key)}</option>)}
            {cacheTools.length > 0 && <optgroup label={t('storage.toolCache')}>
              {cacheTools.map(({ key, name }) => <option key={key} value={key}>{t('storage.toolCacheName', { name })}</option>)}
            </optgroup>}
          </select>
        </Field>
        <Field label={t('storage.age')}>
          <select disabled={busy || !query} value={days} onChange={e => { close(); setDays(Number(e.target.value)); setResult('') }}>
            {reviewImages && <option value={0}>{t('storage.allClosed')}</option>}
            {[1, 3, 7, 15, 30].map(n => <option key={n} value={n}>{t('storage.olderThan', { days: n })}</option>)}
          </select>
        </Field>
      </div>
      {query && <p className="storage-help">{selected && <strong>{scopeName}<br /></strong>}{scopeHelp}</p>}
      <small className={scope === 'history' || unavailable ? 'warning' : undefined}>
        {t(unavailable ? 'storage.eggUnavailable' : scope === 'history' ? 'storage.shared' : 'storage.manualFiles')}
      </small>
      <div className="h-stack">
        {query && <button className="button primary" disabled={disabled} onClick={() => run(async () => {
          setResult('')
          setPreview(await request('previewStorage', query))
        })}>{t(busy ? 'common.loading' : 'storage.preview')}</button>}
        <small className="storage-result" role="status">{result}</small>
      </div>
    </section>
    <section className="panel panel-section stack">
      <Caption>{t('storage.auto')}</Caption>
      <small>{t('storage.globalRetention')}</small>
      <Field label={t('settings.patrolRetention')} help={t(settings.gameLocale === 'ja-JP' ? 'jp.retention' : 'settings.patrolRetentionHelp')}>
        <select disabled={settings.gameLocale === 'ja-JP'} value={settings.patrolRetentionDays} onChange={e => update({ patrolRetentionDays: Number(e.target.value) })}>
          {[1, 3, 7, 15].map(days => <option key={days} value={days}>{t('settings.retentionDays', { days })}</option>)}
          <option value={0}>{t('settings.retentionNever')}</option>
        </select>
      </Field>
      <div className="storage-retention">
        <b>{t('storage.group.review')}</b><small>{t('storage.imageRetention')}</small>
        <b>{t('storage.group.logs')}</b><small>{t('storage.logRetention')}</small>
        <b>{t('storage.group.exports')}</b><small>{t('storage.exportRetention')}</small>
      </div>
    </section>
    {preview && <Dialog className="storage-preview" title={t('storage.preview')} close={close} busy={busy} focusBody footer={<>
      <button className="button" disabled={busy} onClick={close}>{t('common.cancel')}</button>
      {hasItems && <button className="button danger" disabled={disabled || !confirmed} onClick={() => run(clean)}>{t('storage.confirm')}</button>}
    </>}>
      <strong>{scopeName} · {age}</strong>
      <p>{scopeHelp}</p>
      {history && <small>{t('storage.shared')}</small>}
      {days > 0 && <p>{t(cutoffLabel, { time: time(preview.cutoff, true) })}</p>}
      <div className="stat-grid">
        {history ? (['batches', 'runs', 'defaultRuns', 'japaneseRuns', 'samples', 'moduleLogs', 'discoveries', 'reviewed'] as const)
          .map(key => <Fact key={key} label={t('storage.' + key)}>{history[key].toLocaleString('zh-CN')}</Fact>) : <>
          <Fact label={t('storage.eligible')}>{t('storage.fileCount', { count: preview.count.toLocaleString('zh-CN') })}</Fact>
          <Fact label={t('storage.reclaimable')}>{fileSize(preview.bytes)}</Fact>
        </>}
      </div>
      {hasItems ? <>
        <p className="warning">{t(eggImages ? 'storage.eggWarning' : `storage.${scope}Warning`)}</p>
        <label className="storage-consent">
          <input type="checkbox" checked={confirmed} disabled={disabled} onChange={e => setConfirmed(e.target.checked)} />
          {history ? t('storage.consent') : t('storage.fileConsent', { scope: scopeName })}
        </label>
      </> : <p>{t('storage.empty')}</p>}
    </Dialog>}
  </>
}

export default function Preferences({ appearance }: { appearance: AppearanceProps }) {
  const { home, saveSettings, savingSettings, tab, setTab, settingsEdits, setSettingsEdits } = useWorkspace()
  const draft = home && { ...home.settings, ...settingsEdits }
  const { run } = useAction()
  const [saveConsent, setSaveConsent] = useState(false)
  const active = useActive()
  const dirty = !!settingsEdits
  const warnCore = !!(draft?.excludeFirstCore && !home?.settings.excludeFirstCore)
  const warnHigh = draft?.gamePriority === 'high' && home?.settings.gamePriority !== 'high'
  const warnRetention = !!(draft?.patrolRetentionDays && draft.patrolRetentionDays !== home?.settings.patrolRetentionDays)
  const persist = () => {
    if (!draft || active || savingSettings || invalid) return
    setSaveConsent(false)
    run(async () => {
      await saveSettings(draft, true)
      notify(t('common.saved'))
    })
  }
  const invalid = draft && (!!partyIssue(draft) || scales.some(key => !validNumber(draft[key], limits[key])))
  const Section = tab === 'appearance' ? null : { device: Device, cloud: Cloud, keys: Keys, map: Calibration, storage: Storage, general: General }[tab]
  return <div className="page preferences">
    <div className="toolbar">
      <Segments label={t('settings.tabs')} items={tabs} value={tab} onChange={setTab} />
    </div>
    {!Section ? <AppearancePanel {...appearance} /> : home && draft ? <>
      <div className="page-scroll fill stack" key={tab}>
        {active && <div className="warning">{t(tab === 'device' ? 'boxes.running' : 'settings.running')}</div>}
        <Section settings={draft} update={changed => setSettingsEdits(current => ({ ...current, ...changed }))} />
      </div>
      <div className="actions">
        {invalid ?
          <button className="link danger" onClick={() => setTab('map')}>{t('settings.invalidScale')}</button> :
          <small className="fill">{t(dirty ? 'settings.unsaved' : 'settings.noChanges')}</small>}
        <button className="button" disabled={savingSettings || !dirty} onClick={() => setSettingsEdits(undefined)}>
          <RotateCcw size={15} />{t('common.reset')}
        </button>
        <button className="button primary" disabled={savingSettings || active || invalid || !dirty} onClick={() => { if (warnCore || warnHigh || warnRetention) setSaveConsent(true); else persist() }}><Check size={16} />{t('settings.save')}</button>
      </div>
      {saveConsent && <Dialog title={t(warnRetention ? 'storage.auto' : 'settings.cpuConfirm')} close={() => setSaveConsent(false)}
        footer={<>
          <button className="button" onClick={() => setSaveConsent(false)}>{t('common.cancel')}</button>
          <button className="button primary" disabled={active || savingSettings} onClick={persist}>{t('settings.save')}</button>
        </>}>
        {warnCore && <p>{t('settings.cpuWarnCore')}</p>}
        {warnRetention && <p className="warning">{t('storage.globalRetention')} {t('storage.autoWarning', { days: draft.patrolRetentionDays })}</p>}
        {warnHigh && <p>{t('settings.cpuWarnHigh')}</p>}
      </Dialog>}
    </> : <div className="panel fill"><Blank icon={AppWindow}
      title={t('shell.desktopOnly')} text={t('shell.offline')} /></div>}
  </div>
}
