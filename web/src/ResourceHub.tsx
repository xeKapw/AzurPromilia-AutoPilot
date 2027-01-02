import { useEffect, useLayoutEffect, useRef, useState } from 'react'
import { desktop, request, useActive } from './bridge'
import { Dialog, report } from './ui'
import { mapName, message, t } from './text'
import type { Route } from './model'
import { useWorkspace } from './workspace'
import Workshop from './Workshop'
import Community from './Community'
import SusuRoutes from './SusuRoutes'
import './plugins.css'

const communityTabs = ['routes', 'plugins', 'favorites', 'published'] as const

export default function ResourceHub({ installed, susu }: { installed: boolean; susu: boolean }) {
  const { home, go, shareId, setShareId, refreshRoutes, start, starting, disabledPlugins,
    japanese, savingSettings, resources, catalogRequest, setCatalogRequest } = useWorkspace()
  const locked = useActive() || starting || savingSettings || resources.installing
  const [ready, setReady] = useState(false)
  const [plugins, showPlugins] = useState(false)
  const [focus, focusVersion] = useState<string>()
  const [packs, showPacks] = useState(false)
  useEffect(() => {
    if (!ready || installed || susu || catalogRequest === undefined) return
    focusVersion(catalogRequest)
    setCatalogRequest(undefined)
    showPlugins(true)
  }, [ready, installed, susu, catalogRequest, setCatalogRequest])
  const slot = useRef<HTMLDivElement>(null)
  const [mode, setMode] = useState<'choose' | 'import' | ''>('')
  const [routes, setRoutes] = useState<Route[]>([])
  const [selected, select] = useState<string[]>([])
  const [busy, setBusy] = useState(false)
  const [error, fail] = useState('')
  const [retry, reload] = useState(0)
  const [susuTab, setSusuTab] = useState(false)
  const [communityTab, setCommunityTab] = useState<typeof communityTabs[number]>()
  const browsing = !installed && !susu && !plugins
  const local = home?.routes.filter(r => r.source === 'local') ?? []
  const share = useRef(shareId)
  const modal = useRef(false)
  const openSusu = useRef(go)
  openSusu.current = go

  useLayoutEffect(() => {
    if (!desktop) return
    function receive(event: Event) {
      const value = (event as CustomEvent).detail
      if (value?.type === 'loading' || value?.type === 'error') {
        if (value.type === 'error') fail(t('hub.unavailable'))
        setReady(false)
        setSusuTab(false)
        return
      }
      if (value?.type === 'susuTab') { setSusuTab(value.attached === true); return }
      if (!modal.current && value?.type === 'susu') { openSusu.current('susu'); return }
      if (value?.type === 'ready') {
        fail('')
        setReady(true)
        if (!share.current) return
        const id = share.current
        share.current = ''
        setShareId('')
        void request('shareRoute', { id }).then(route => {
          if (!active) return
          return request('hubView', { action: 'send', message: { type: 'publish', routes: [route] } })
        }).catch(e => { if (active) report(e) })
      } else if (!modal.current && value?.type === 'plugins') {
        focusVersion(value.focus)
        showPlugins(true)
      } else if (!modal.current && value?.type === 'choose') {
        select([])
        setMode('choose')
      } else if (!modal.current && value?.type === 'import' && Array.isArray(value.routes) &&
        value.routes.length > 0 && value.routes.length <= 40 && value.routes.every((r: Route) =>
          typeof r?.name === 'string' && typeof r.mapId === 'string' && Array.isArray(r.points))) {
        setRoutes(value.routes)
        setMode('import')
      }
    }
    let active = true
    window.addEventListener('apap-hub', receive)
    return () => {
      active = false
      window.removeEventListener('apap-hub', receive)
      void request('hubView', { action: 'close' }).catch(report)
    }
  }, [retry, setShareId])

  useLayoutEffect(() => {
    modal.current = !!mode || !browsing
    if (!desktop) return
    const element = slot.current!
    const panel = element.closest('main')!
    let active = true
    function position() {
      const rect = element.getBoundingClientRect()
      const root = document.documentElement.getBoundingClientRect()
      const style = getComputedStyle(panel)
      const radius = parseFloat(style.borderBottomLeftRadius) - parseFloat(style.borderBottomWidth)
      // Round margins inward in device pixels. Never rescale them by the last reported viewport.
      const inset = (css: number) => Math.ceil(css * devicePixelRatio)
      const { palette, theme } = document.documentElement.dataset
      const hidden = !browsing || !rect.width || !rect.height || mode || error || document.querySelector('.shade, :popover-open')
      void request('hubView', hidden ? { action: 'hide' } :
        { action: 'show', leftPx: inset(rect.left), topPx: inset(rect.top),
          rightPx: inset(root.right - rect.right), bottomPx: inset(root.bottom - rect.bottom),
          radiusPx: inset(radius),
          theme: { type: 'theme', palette, theme, pluginCatalog: true, pluginPicker: true } })
        .catch(() => { if (active) fail(t('hub.unavailable')) })
    }
    const sizes = new ResizeObserver(position)
    sizes.observe(element)
    sizes.observe(document.documentElement, { box: 'device-pixel-content-box' })
    const observer = new MutationObserver(position)
    observer.observe(document.documentElement, { attributes: true, attributeFilter: ['data-theme','data-palette'] })
    const dialogs = new MutationObserver(changes => {
      if (changes.some(c => [...c.addedNodes,...c.removedNodes].some(n => n instanceof Element && n.matches('.shade')))) position()
    })
    dialogs.observe(document.body, { childList: true, subtree: true })
    document.addEventListener('toggle', position, true)
    position()
    return () => {
      active = false
      document.removeEventListener('toggle', position, true)
      sizes.disconnect()
      observer.disconnect()
      dialogs.disconnect()
    }
  }, [browsing, mode, error, retry])

  useEffect(() => {
    if (!desktop || !ready || !browsing || communityTab === undefined) return
    setCommunityTab(undefined)
    void request('hubView', { action: 'tab', tab: communityTab }).catch(report)
  }, [ready, browsing, communityTab])

  useEffect(() => {
    if (!desktop || !browsing || ready || error) return
    const timer = window.setTimeout(() => fail(t('hub.unavailable')), 90000)
    return () => window.clearTimeout(timer)
  }, [browsing, ready, retry, error])

  async function finish(accept: boolean) {
    if (busy) return
    setBusy(true)
    try {
      if (accept && mode === 'choose') {
        const shared = []
        for (const id of selected) shared.push(await request('shareRoute', { id }))
        await request('hubView', { action:'send', message:{ type:'publish', routes: shared } })
      } else if (accept) {
        let count = 0
        const errors = []
        for (const route of routes) {
          try { await request('importShared', { route }); count++ }
          catch (e) { errors.push(route.name + ' · ' + message(e)) }
        }
        await refreshRoutes().catch(report)
        await request('hubView', { action:'send', message:{ type:'result', text:[t('hub.done',{count}), ...errors].join('\n') } })
      } else await request('hubView', { action:'send', message:{ type:'cancel' } })
    } catch (e) { report(e) }
    finally { setBusy(false); setMode(''); setRoutes([]) }
  }

  const choosing = mode === 'choose'
  return <>
    {installed && <div className="installed-library">
      <div className="segments">
        <button aria-pressed={!packs} onClick={() => showPacks(false)}>{t('community.title')}</button>
        <button aria-pressed={packs} onClick={() => showPacks(true)}>{t('hub.pluginResources')}</button>
      </div>
      {packs ? <Workshop /> : <div className="page page-scroll plugins">
        <Community key={String(japanese)} locked={locked} start={start} disabled={disabledPlugins}/>
      </div>}
    </div>}
    {!installed && !susu && plugins && <div className="page page-scroll plugins">
      <button className="button" onClick={() => { focusVersion(undefined); showPlugins(false) }}>{t('community.back')}</button>
      <Community key={String(japanese)} locked={locked} start={start} disabled={disabledPlugins} workshop focus={focus}/>
    </div>}
    <div className="hub-community" hidden={!browsing && !susu}>
      {(susu || !ready) && <nav className="hub-community-tabs" aria-label={t('hub.browse')}>
        {communityTabs.map((key, index) => <div key={key}>
          <button aria-current={!susu && index === 0 ? 'page' : undefined} disabled={!susu && index !== 0}
            onClick={() => { setCommunityTab(key); go('resources') }}>{t('hub.' + key)}</button>
          {index === 0 && desktop && <button aria-current={susu ? 'page' : undefined}
            onClick={() => go('susu')}>{t('susu.tab')}</button>}
        </div>)}
      </nav>}
      {!susu && ready && !susuTab && <nav className="hub-community-tabs" aria-label={t('hub.browse')}>
        <button onClick={() => go('susu')}>{t('susu.tab')}</button>
      </nav>}
      {susu && <SusuRoutes/>}
      <section className="hub-community-view" hidden={susu}>
        <div ref={slot} style={{ flex:1, minHeight:0, display:'grid', placeItems:'center' }}>
          {!desktop ? <a href="https://ap.88480721.xyz/next/" target="_blank" rel="noreferrer">{t('hub.open')}</a>
            : error ? <div>{error} <button className="button" onClick={() => { fail(''); setReady(false); reload(n=>n+1) }}>{t('common.retry')}</button></div>
            : !ready && <small>{t('hub.loading')}</small>}
        </div>
      </section>
    </div>
    {mode && <Dialog title={t(choosing?'hub.select':'hub.import')} busy={busy} focusBody close={()=>void finish(false)}
      footer={<><button className="button" disabled={busy} onClick={()=>void finish(false)}>{t('common.cancel')}</button>
      <button className="button primary" disabled={busy || choosing && !selected.length} onClick={()=>void finish(true)}>{t(choosing?'hub.next':'hub.import')}</button></>}>
      <p>{t(choosing?'hub.confirm':'hub.copy')}</p>
      {choosing ? local.length ? local.map(r=><label className="h-stack" key={r.id} style={{paddingBlock:6}}>
        <input type="checkbox" disabled={busy || selected.length>=40 && !selected.includes(r.id)}
          checked={selected.includes(r.id)} onChange={()=>select(ids=>ids.includes(r.id)?ids.filter(id=>id!==r.id):ids.concat(r.id))}/>
        {r.name} <small>{mapName(r.mapId)}</small></label>) : <small>{t('hub.empty')}</small>
      : routes.map((r,i)=><p key={i}>{r.name} · {mapName(r.mapId)} · {r.points.length}</p>)}
    </Dialog>}
  </>
}
