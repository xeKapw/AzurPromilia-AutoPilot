import { useLayoutEffect, useRef, useState } from 'react'
import { request } from './bridge'
import { CloudSwitch } from './Session'
import { t } from './text'
import { report } from './ui'

function viewBounds(element: HTMLDivElement) {
  const { x, y, width, height } = element.getBoundingClientRect()
  const px = (value: number) => Math.round(value * window.devicePixelRatio)
  return { x: px(x), y: px(y), width: px(width), height: px(height) }
}

export function CloudWindow() {
  const slot = useRef<HTMLDivElement>(null)
  const [scale, setScale] = useState(100)
  const bounds = useRef<ReturnType<typeof viewBounds> | undefined>(undefined)
  const [interactive, setInteractive] = useState(false)
  const [busy, setBusy] = useState(false)
  const hidden = useRef(false)

  useLayoutEffect(() => {
    function hide() {
      hidden.current = true
      bounds.current = undefined
      void request('cloudView', { x: 0, y: 0, width: 0, height: 0, interactive: false }).catch(report)
    }
    function show() {
      if (!hidden.current) return
      hidden.current = false
      setInteractive(false)
    }
    hidden.current = false
    window.addEventListener('pageshow', show)
    window.addEventListener('pagehide', hide)
    return () => {
      window.removeEventListener('pageshow', show)
      window.removeEventListener('pagehide', hide)
      hide()
    }
  }, [])

  useLayoutEffect(() => {
    if (busy) return
    const element = slot.current!
    let timer = 0
    function update() {
      window.clearTimeout(timer)
      timer = window.setTimeout(() => {
        if (hidden.current) return
        const next = viewBounds(element)
        const old = bounds.current
        if (old && old.x === next.x && old.y === next.y && old.width === next.width && old.height === next.height) return
        bounds.current = next
        const visible = next.width > 0 && next.height > 0
        if (!visible) setInteractive(false)
        void request('cloudView', { ...next, interactive: visible && interactive }).catch(error => {
          if (bounds.current !== next) return
          bounds.current = undefined
          setInteractive(false)
          report(error)
        })
      }, 100)
    }
    const observer = new ResizeObserver(update)
    observer.observe(element)
    observer.observe(element.parentElement!)
    window.addEventListener('resize', update)
    window.addEventListener('pageshow', update)
    window.addEventListener('scroll', update, true)
    return () => {
      window.clearTimeout(timer)
      observer.disconnect()
      window.removeEventListener('resize', update)
      window.removeEventListener('pageshow', update)
      window.removeEventListener('scroll', update, true)
    }
  }, [interactive, busy])

  async function act(action: 'take' | 'release') {
    setBusy(true)
    try {
      const next = viewBounds(slot.current!)
      await request('cloudView', { ...next, interactive: action === 'take' })
      if (hidden.current) return
      bounds.current = next
      setInteractive(action === 'take' && next.width > 0 && next.height > 0)
    } catch (error) {
      bounds.current = undefined
      setInteractive(false)
      report(error)
    } finally { setBusy(false) }
  }
  return <section className="session-window">
    <div className="session-actions">
      <span className="tag good">{t(interactive ? 'cloud.control' : 'cloud.readOnly')}</span>
      <CloudSwitch />
      <button className="button primary" disabled={busy || interactive} onClick={() => void act('take')}>{t('cloud.take')}</button>
      <button className="button" disabled={busy || !interactive} onClick={() => void act('release')}>{t('cloud.release')}</button>
    </div>
    <div className="session-stage"><div ref={slot} className="session-slot"
      style={{ width: `min(${scale}cqw, ${scale}cqh * 16 / 9)` }} /></div>
    <div className="session-scale"><label htmlFor="cloud-scale">{t('cloud.scale')}</label>
      <input id="cloud-scale" type="range" min={50} max={100} step={1} value={scale} disabled={busy}
        onChange={event => setScale(event.currentTarget.valueAsNumber)} />
      <output>{scale}%</output>
      <button type="button" className="button" disabled={busy || scale === 100}
        onClick={() => setScale(100)}>{t('cloud.fit')}</button>
    </div>
    <small>{t('cloud.active')}</small>
  </section>
}