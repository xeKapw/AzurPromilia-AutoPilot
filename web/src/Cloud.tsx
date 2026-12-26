import { useLayoutEffect, useRef, useState } from 'react'
import { Cloud, LoaderCircle, Lock, LockOpen, LogOut, Volume2, VolumeX } from 'lucide-react'
import { request, useActive } from './bridge'
import { cloudDisplay, hidden, viewBounds } from './cloudView'
import { t } from './text'
import { report, useAction } from './ui'
import { useWorkspace } from './workspace'

function useCloudMode() {
  const { home, settingsEdits, savingSettings, starting, switchingMap, cloudPending, saveSettings, go } = useWorkspace()
  const active = useActive()
  const { busy, run } = useAction()
  const locked = active || starting || switchingMap || savingSettings || busy || !!cloudPending
  async function change(enabled: boolean) {
    if (!home || home.sessionChild) return
    if (settingsEdits) throw new Error('cloud.saveFirst')
    await saveSettings({ ...home.settings, cloud: {
      browserPath: '', profileDirectory: '', ...home.settings.cloud, enabled,
    } })
    go(enabled ? 'cloud' : 'home')
  }
  return { home, locked, change, run }
}

export function CloudSwitch() {
  const { home, locked, change, run } = useCloudMode()
  const { cloud, cloudConnect, go } = useWorkspace()
  if (!home || home.sessionChild) return null
  const open = home.settings.cloud?.enabled
  async function start() {
    if (!open) await change(true)
    else go('cloud')
    if (!cloud.connected) await cloudConnect()
  }
  return <button className="button session-switch" disabled={!open && locked}
    onClick={() => open && locked ? go('cloud') : void run(start)}>
    <Cloud size={15} />{t(open && (locked || cloud.connected) ? 'home.cloud.open' : 'home.cloud.start')}
  </button>
}

// Hide the native child for dialogs and send at most one outstanding placement while resizing.
function useCloudSlot(interactive: boolean, muted: boolean, preview: boolean) {
  const slot = useRef<HTMLDivElement>(null)
  const control = useRef(interactive)
  const mute = useRef(muted)
  const mirror = useRef(preview)
  const refresh = useRef<() => void>(() => {})
  useLayoutEffect(() => {
    const element = slot.current!
    let last: (typeof hidden & { muted: boolean; preview: boolean }) | undefined
    let frame = 0, disposed = false, pending = false, dirty = false, away = false
    function update() {
      frame = 0
      if (disposed) return
      if (pending) { dirty = true; return }
      const rect = away || document.hidden || document.querySelector('[role="dialog"]')
        ? hidden : viewBounds(element.getBoundingClientRect(), window.devicePixelRatio, control.current)
      const next = { ...rect, muted: mute.current, preview: mirror.current }
      if (last && last.preview === next.preview && last.muted === next.muted && last.x === next.x && last.y === next.y && last.width === next.width &&
          last.height === next.height && last.interactive === next.interactive) return
      pending = true
      void request('cloudView', next).then(() => { last = next }, error => {
        last = undefined
        if (!disposed) report(error)
      }).finally(() => {
        pending = false
        if (dirty && !disposed) { dirty = false; sync() }
      })
    }
    function schedule() {
      if (!frame) frame = requestAnimationFrame(update)
    }
    function sync() {
      cancelAnimationFrame(frame)
      update()
    }
    function hide() { away = true; sync() }
    function show() { away = false; sync() }
    refresh.current = sync
    const resize = new ResizeObserver(schedule)
    resize.observe(element)
    resize.observe(element.parentElement!)
    const dialogs = new MutationObserver(records => {
      if (records.some(r => [...r.addedNodes, ...r.removedNodes].some(node =>
        node instanceof Element && (node.matches('[role="dialog"]') || node.querySelector('[role="dialog"]'))))) sync()
    })
    dialogs.observe(document.body, { childList: true, subtree: true })
    window.addEventListener('pagehide', hide)
    window.addEventListener('pageshow', show)
    window.addEventListener('resize', schedule)
    window.addEventListener('scroll', schedule, true)
    document.addEventListener('visibilitychange', sync)
    return () => {
      disposed = true
      cancelAnimationFrame(frame)
      resize.disconnect()
      dialogs.disconnect()
      window.removeEventListener('pagehide', hide)
      window.removeEventListener('pageshow', show)
      window.removeEventListener('resize', schedule)
      window.removeEventListener('scroll', schedule, true)
      document.removeEventListener('visibilitychange', sync)
      void request('cloudView', { ...hidden, muted: mute.current, preview: false }).catch(report)
    }
  }, [])
  useLayoutEffect(() => {
    control.current = interactive
    mute.current = muted
    mirror.current = preview
    refresh.current()
  }, [interactive, muted, preview])
  return slot
}

function CloudPreview() {
  const image = useRef<HTMLImageElement>(null)
  useLayoutEffect(() => {
    const element = image.current!
    let timer: ReturnType<typeof setTimeout> | undefined
    const update = () => {
      clearTimeout(timer)
      if (!document.hidden) element.src = 'https://atlas.next.invalid/cloud.jpg?t=' + Date.now()
    }
    element.onload = () => {
      element.hidden = false
      timer = setTimeout(update, 100)
    }
    element.onerror = () => {
      element.hidden = true
      timer = setTimeout(update, 250)
    }
    document.addEventListener('visibilitychange', update)
    update()
    return () => {
      clearTimeout(timer)
      document.removeEventListener('visibilitychange', update)
      element.onload = element.onerror = null
      element.removeAttribute('src')
    }
  }, [])
  return <>
    <img className="cloud-preview" ref={image} alt={t('cloud.readOnly')} draggable={false} hidden />
    <span className="cloud-wait">{t('cloud.wait.frame')}</span>
  </>
}

export function CloudWindow() {
  const { cloud, cloudConnect, cloudDisconnect, cloudError, cloudPending, starting } = useWorkspace()
  const { locked, change, run } = useCloudMode()
  const active = useActive() || starting
  const [scale, setScale] = useState(() => Math.max(50, Math.min(100, Number(sessionStorage.getItem('apap.cloud.scale')) || 100)))
  const [manual, setManual] = useState(false)
  useLayoutEffect(() => {
    if (active || !cloud.connected) setManual(false)
  }, [active, cloud.connected])
  const { interactive, preview } = cloudDisplay(cloud.connected, cloud.phase, manual, active)
  const [muted, setMuted] = useState(() => sessionStorage.getItem('apap.cloud.muted') === '1')
  const slot = useCloudSlot(interactive, muted, preview)
  const status = cloudError ? 'cloud.statusError' : cloudPending === 'disconnect' ? 'cloud.pending.disconnect' : cloud.labelKey
  return <section className="session-window">
    <div className="session-actions">
      <span role="status" className={cloud.ready ? 'tag good' : 'tag'} title={cloud.detailKey ? t(cloud.detailKey) : undefined}>
        {cloudPending && <LoaderCircle className="spin" size={14} />}{t(status)}
        {cloud.connected && ' · ' + t(interactive ? 'cloud.control' : 'cloud.readOnly')}
      </span>
      {cloud.connected && <button className="button" aria-pressed={muted} onClick={() => {
        setMuted(!muted)
        sessionStorage.setItem('apap.cloud.muted', muted ? '0' : '1')
      }}>
        {muted ? <VolumeX size={15} /> : <Volume2 size={15} />}{t(muted ? 'cloud.unmute' : 'cloud.mute')}
      </button>}
      {cloud.connected && <button className={interactive ? 'button primary' : 'button'} disabled={!interactive && locked}
        title={t(active ? 'cloud.running' : interactive ? 'cloud.active' : 'cloud.managed')}
        onClick={() => setManual(!interactive)}>
        {interactive ? <Lock size={15} /> : <LockOpen size={15} />}{t(interactive ? 'cloud.release' : 'cloud.take')}
      </button>}
      <button className={cloud.connected ? 'button' : 'button primary'} disabled={locked}
        onClick={() => void run(cloud.connected ? cloudDisconnect : cloudConnect)}>
        {t(cloud.connected ? 'settings.cloudDisconnect' : 'settings.cloudConnect')}
      </button>
      <button className="button" disabled={locked} onClick={() => void run(() => change(false))}>
        <LogOut size={15} />{t('cloud.exit')}
      </button>
    </div>
    <div className="session-stage"><div ref={slot} className="session-slot cloud-slot"
      style={{ width: 'min(' + scale + 'cqw, ' + scale + 'cqh * 16 / 9)' }}>
      {preview && <CloudPreview />}
      {!cloud.connected && <><Cloud size={32} /><span>{t(cloudPending ? status : 'cloud.empty')}</span></>}
    </div></div>
    <div className="session-scale"><label htmlFor="cloud-scale">{t('cloud.scale')}</label>
      <input id="cloud-scale" type="range" min={50} max={100} step={1} value={scale}
        onChange={event => {
          setScale(event.currentTarget.valueAsNumber)
          sessionStorage.setItem('apap.cloud.scale', event.currentTarget.value)
        }} />
      <output>{scale}%</output>
      <button type="button" className="button" disabled={scale === 100}
        onClick={() => { setScale(100); sessionStorage.removeItem('apap.cloud.scale') }}>{t('cloud.fit')}</button>
    </div>
    <small>{t(active ? 'cloud.running' : interactive ? 'cloud.active' : cloud.connected ? 'cloud.managed' : 'cloud.empty')}</small>
  </section>
}
