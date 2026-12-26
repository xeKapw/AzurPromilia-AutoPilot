import { useEffect, useState } from 'react'
import { Archive, Camera, CircleAlert, CircleCheck, Copy, FileText, FolderOpen, LoaderCircle, RefreshCw, TriangleAlert } from 'lucide-react'
import { desktop, receive, request, useActive, useSnapshot } from './bridge'
import { Frame, Progress, StateTag } from './Jobs'
import { HistoryLogs, Logs } from './Logs'
import type { Snapshot } from './model'
import { elapsed, pointLabel, t, time } from './text'
import { Caption, Dialog, Fact, Field, IconButton, Loading, notify, Segments, Switch, useAction } from './ui'
import { useWorkspace } from './workspace'
import './diagnostics.css'

function ExecutionLogs() {
  const live = useSnapshot()
  const [paused, setPaused] = useState<Pick<Snapshot, 'logs' | 'logIssues' | 'logSession' | 'logFocus'>>()
  const data = paused ?? live
  if (desktop && !data) return <Loading />
  const focus = data?.logFocus
  const Icon = !focus ? CircleCheck : focus.level === 'error' ? CircleAlert : TriangleAlert
  return <>
    {data && <section className={'panel panel-section issue-summary copy event-' + (focus?.level ?? 'clear')}>
      <Icon size={23} aria-hidden="true" />
      <div>
        <div className="caption">
          <h2>{focus ? t('diagnostics.' + focus.level) + ' · ' + t(focus.key) : t('diagnostics.clear')}</h2>
          {focus && <time>{time(focus.time, true)}</time>}
          <button className="button compact" aria-pressed={!!paused} onClick={() => setPaused(paused ? undefined : {
            logs: data.logs, logSession: data.logSession, logIssues: data.logIssues, logFocus: data.logFocus,
          })}>{t(paused ? 'logs.resume' : 'logs.pause')}</button>
        </div>
        <p>{t(focus ? focus.hint ?? 'hint.check' : 'diagnostics.clearHelp')}</p>
        {focus && <details>
          <summary>{t('diagnostics.code')}</summary>
          <small>{focus.key} {focus.detail}</small>
        </details>}
      </div>
    </section>}
    <Logs sessionLines={data?.logSession} lines={data?.logs} issues={data?.logIssues} />
  </>
}

function Export() {
  const { run, busy } = useAction()
  const [images, setImages] = useState(15)
  const [saved, setSaved] = useState('')
  return <section className="panel stack panel-section feedback-panel">
    <Caption>{t('diagnostics.title')}</Caption>
    <p>{t('diagnostics.text')}</p>
    <Field label={t('diagnostics.frames')} help={images > 0 ? t('diagnostics.privacy') : undefined}>
      <select value={images} onChange={e => setImages(Number(e.target.value))}>
        {[0, 1, 3, 15].map(n => <option key={n} value={n}>
          {n ? t('diagnostics.images', { n }) : t('diagnostics.noImages')}
        </option>)}
      </select>
    </Field>
    <button className="button primary" disabled={!desktop || busy} onClick={() => run(async () => {
      const result = await request('diagnostics', { images })
      if (result) setSaved(t(result.complete ? 'diagnostics.saved' : 'diagnostics.partial', { path: result.path }))
    })}><Archive size={16} />{t('diagnostics.export')}</button>
    {saved && <small role="status" className="copy">{saved}</small>}
    <div className="feedback-stop">
      <p>{t('diagnostics.shortcut')}</p>
      <small>{t('diagnostics.retention')}</small>
      <button className="link" disabled={!desktop || busy} onClick={() => run(() => request('openExports'))}>
        <FolderOpen size={16} />{t('diagnostics.openExports')}
      </button>
    </div>
  </section>
}

export function ThirdParty() {
  const { busy, run } = useAction()
  const [content, setContent] = useState('')
  const close = () => setContent('')
  async function read() {
    const response = await fetch('./third-party.txt')
    if (!response.ok || response.headers.get('content-type')?.startsWith('text/html')) {
      throw new Error('diagnostics.readError')
    }
    setContent(await response.text())
  }
  return <>
    <button className="link" disabled={busy} onClick={() => run(read)}>
      <FileText size={15} />{t('diagnostics.notices')}
    </button>
    {content && <Dialog title={t('diagnostics.notices')} close={close}
      footer={<button className="button" onClick={close}>{t('common.close')}</button>}>
      <pre className="notices-text copy" tabIndex={0}>{content}</pre>
    </Dialog>}
  </>
}

function Versions() {
  const { home, saveSettings, savingSettings } = useWorkspace()
  const active = useActive()
  const { run, busy } = useAction()
  return <section className="panel panel-section stack">
    <Caption>{t('diagnostics.version')}</Caption>
    <div className="stat-grid">
      <Fact label={t('diagnostics.runtime')}>{home?.version}</Fact>
      <Fact label={t('diagnostics.map')}>{home?.atlas.version}</Fact>
      {home?.plugins.map(plugin => <Fact key={plugin.id} label={t(plugin.nameKey)}>{plugin.version}</Fact>)}
    </div>
    {home && <small className="copy">{home.dataRoot}</small>}
    <button className="button" disabled={busy || !desktop} onClick={() => run(() => request('openData'))}>
      <FolderOpen size={16} />{t('diagnostics.openData')}
    </button>
    <Switch label={t('diagnostics.dev')} help={t(active ? 'settings.running' : 'diagnostics.devNote')}
      disabled={!home || busy || active || savingSettings} checked={!!home?.settings.developer} onChange={developer => {
        if (home) void run(() => saveSettings({ ...home.settings, developer }))
      }} />
    <ThirdParty />
  </section>
}

function CapturePanel() {
  const data = useSnapshot()
  const { busy, run } = useAction()
  const shot = data?.screenshot
  useEffect(() => {
    if (!desktop) return
    void request('watchPreview', { visible: true }).catch(() => {})
    return () => { void request('watchPreview', { visible: false }).catch(() => {}) }
  }, [])
  return <div className="shot-panel">
    <Frame snapshot={data} />
    <div className="shot-actions">
      <button className="button compact primary" disabled={!desktop || busy}
        onClick={() => run(() => request('screenshot'))} title={t('shot.help')}>
        {busy ? <LoaderCircle className="spin" size={15} /> : <Camera size={15} />}{t('shot.save')}
      </button>
      <IconButton icon={Copy} label={t('shot.copy')} disabled={!desktop || busy || !shot?.file}
        onClick={() => run(async () => { await request('copyScreenshot'); notify(t('shot.copied')) })} />
      <IconButton icon={FolderOpen} label={t('shot.folder')} disabled={!desktop || busy}
        onClick={() => run(() => request('openScreenshots'))} />
    </div>
    <small>{data?.screenshotKeyReady ? t('shot.shortcut') : t('shot.noKey')}</small>
    {shot?.file && <small className="copy" title={shot.file}>{shot.file}</small>}
  </div>
}

function Overview() {
  const data = useSnapshot()
  const { home, cloud } = useWorkspace()
  const { busy, run } = useAction()
  const device = data?.device
  const cloudMode = cloud.savedEnabled || cloud.runtimeEnabled
  const captureId = cloudMode && cloud.loaded ? cloud.captureId : device?.captureId
  const fps = cloudMode && cloud.loaded ? cloud.fps : device?.fps
  const angle = (degrees?: number | null) => degrees == null
    ? t('diagnostics.unknown') : t('unit.degree', { n: degrees.toFixed(1) })
  return <section className="panel stack panel-section">
    <Caption side={<div className="h-stack">
      <StateTag snapshot={data} />
      <IconButton icon={RefreshCw} label={t('diagnostics.refresh')} disabled={busy || !desktop}
        onClick={() => run(async () => receive(await request('ping')))} />
    </div>}>{t('diagnostics.overview')}</Caption>
    {data && data.plugin && <Progress data={data} />}
    <div className="diag-overview">
      <CapturePanel />
      <div className="stat-grid">
        <Fact label={t('diagnostics.run')}>{data?.runId || null}</Fact>
        <Fact label={t('task.screen')}>{data && t(data.pageCurrent ? data.page : 'vision.pending')}</Fact>
        <Fact label={t('diagnostics.overlay')}>{data?.pageCurrent ? t(data.overlay || 'task.noObstacle') : null}</Fact>
        <Fact label={t('task.status')}>{data && t(data.status)}</Fact>
        <Fact label={t('diagnostics.time')}>{data && data.frameAgeMs >= 0 ? elapsed(data.frameAgeMs) : null}</Fact>
      </div>
    </div>
    <div className="diag-overview stats">
      <div className="stat-grid">
        <h3>{t('diagnostics.device')}</h3>
        <Fact label={t('diagnostics.stream')}>{device && t(device.state)}</Fact>
        {cloud.loaded && cloudMode && <Fact label={t('diagnostics.cloudPhase')}>
          {cloud.phase}{cloud.phase && ' · '}{t(cloud.detailKey || cloud.labelKey)}
        </Fact>}
        <Fact label={t('diagnostics.preferred')}>{home && t('capture.' + home.settings.device.capture)}</Fact>
        <Fact label={t('diagnostics.client')}>{device?.width ? t('unit.pixels', { width: device.width, height: device.height }) : null}</Fact>
        <Fact label={t('diagnostics.capture')}>{device && (device.capture === 'cloud' || device.windowId) ? t('capture.' + device.capture) : null}</Fact>
        {cloudMode && captureId != null && <Fact label={t('diagnostics.captureId')}>{captureId}</Fact>}
        {fps != null && Number.isFinite(fps) && <Fact label={t('diagnostics.fps')}>{t('diagnostics.rate', { n: fps.toFixed(1) })}</Fact>}
        <Fact label={t('diagnostics.foreground')}>{device && t(device.foreground ? 'common.yes' : 'common.no')}</Fact>
        <Fact label={t('diagnostics.held')}>{device?.heldCount}</Fact>
        <Fact label={t('diagnostics.failed')}>{device?.inputErrors}</Fact>
      </div>
      <div className="stat-grid">
        <h3>{t('diagnostics.location')}</h3>
        <Fact label={t('task.pose')}>{pointLabel(data?.pose)}</Fact>
        <Fact label={t('task.direction')}>{angle(data?.headingDeg)}</Fact>
        <Fact label={t('task.camera')}>{angle(data?.cameraDeg)}</Fact>
        <Fact label={t('diagnostics.cameraSource')}>{data?.cameraSource && t('diagnostics.camera.' + data.cameraSource)}</Fact>
        <Fact label={t('diagnostics.accuracy')}>{data?.pose && t('unit.pct', { n: Math.round(data.confidence * 100) })}</Fact>
        <Fact label={t('diagnostics.hotkey')}>{home?.sessionChild ? t('session.key') : device && (device.hotkeyReady ? home?.settings.device.stopKey : t('diagnostics.noKey'))}</Fact>
      </div>
    </div>
  </section>
}

export default function Diagnostics() {
  const [tab, setTab] = useState('execution')
  return <div className="page">
    <div className="toolbar">
      <Segments label={t('nav.logs')} items={['execution', 'history', 'runtime'].map(key => ({ key, title: t('logs.' + key) }))}
        value={tab} onChange={setTab} />
    </div>
    <div key={tab} className="page-scroll fill stack diagnostic-page">
      {tab === 'execution' && <ExecutionLogs />}
      {tab === 'history' && <HistoryLogs />}
      {tab === 'runtime' && <div className="diagnostic-grid">
        <Overview />
        <div className="stack"><Export /><Versions /></div>
      </div>}
    </div>
  </div>
}
