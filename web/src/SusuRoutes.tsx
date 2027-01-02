import { useEffect, useMemo, useState } from 'react'
import { createPortal } from 'react-dom'
import { ChevronLeft, ChevronRight, Download, MapPinned, RefreshCw } from 'lucide-react'
import L from 'leaflet'
import 'leaflet/dist/leaflet.css'
import { desktop, receive, request, updateWikiResources, useSnapshot, useTaskActive, useWikiUpdate } from './bridge'
import type { Atlas, Point, SusuCatalog, SusuRoute, SusuSegmentSelection } from './model'
import { latLng } from './map/Drawing'
import { MapControls } from './map/MapControls'
import { useAtlasMap } from './map/useAtlasMap'
import { mapName, message, t } from './text'
import { Dialog, IconButton, Loading, useAction } from './ui'
import { useWorkspace } from './workspace'
import './map/canvas.css'
import './susuRoutes.css'

function title(route: SusuRoute) {
  return t('susu.' + route.kind, { area: route.area })
}

function Preview({ atlas, route, starts, part, setPart }: {
  atlas: Atlas; route: SusuRoute; starts: number[]; part: number; setPart: (part: number) => void
}) {
  const { map, box, follow, setFollow, imageError, retry } = useAtlasMap(atlas, true)
  const legs = useMemo(() => {
    const start = part < 0 ? 0 : starts[part]
    const end = part < 0 ? route.legs.length : starts[part + 1] ?? route.legs.length
    const position = (p: Point) => latLng({
      x: p.x * atlas.width * atlas.metersPerPixel, y: p.y * atlas.height * atlas.metersPerPixel,
    })
    return route.legs.slice(start, end).map((leg, index) => {
      const path: L.LatLng[][] = [[]]
      const dashed: L.LatLng[][] = []
      const points = leg.map(p => {
        const at = position(p)
        path.at(-1)!.push(at)
        if (p.exit) {
          const exit = position(p.exit)
          dashed.push([at, exit])
          path.push([exit])
        }
        for (const branch of p.branches ?? []) dashed.push([at, position(branch)])
        return { number: p.number, position: at }
      })
      return { color: route.colors[start + index], points, path, dashed }
    })
  }, [route, atlas, part, starts])
  const bounds = useMemo(() => L.latLngBounds(legs.flatMap(leg => [...leg.path.flat(), ...leg.dashed.flat()])), [legs])
  function focus() {
    map?.fitBounds(bounds, { animate: false, maxZoom: 2, padding: [42, 36] })
  }
  useEffect(() => {
    if (!map) return
    const group = L.layerGroup().addTo(map)
    L.polyline(legs.flatMap(leg => leg.path), { color: '#142a38', opacity: .85, weight: 5, interactive: false }).addTo(group)
    L.polyline(legs.flatMap(leg => leg.dashed), { color: '#142a38', opacity: .85, weight: 5, dashArray: '8 5', interactive: false }).addTo(group)
    for (const { color, path, dashed } of legs) {
      L.polyline(path, { color, weight: 2.5, interactive: false }).addTo(group)
      if (dashed.length) L.polyline(dashed, { color, weight: 2.5, dashArray: '8 5', interactive: false }).addTo(group)
    }
    const markers = legs.flatMap(({ color, points }) => points.map(({ position, number }) => {
      const transfer = number === 0
      const marker = L.circleMarker(position, {
        radius: transfer ? 6 : 4, fillColor: transfer ? '#47adff' : color, fillOpacity: 1,
        color: transfer ? '#fff' : '#142a38', weight: 1.5,
      }).addTo(group)
      return { marker, position, number }
    }))
    focus()
    function labels() {
      if (!map) return
      const used: L.Point[] = []
      for (const { marker, position, number } of markers) {
        const at = map.latLngToContainerPoint(position)
        const permanent = number === 1 || part >= 0 && number > 0 &&
          !used.some(p => Math.abs(p.x - at.x) < 30 && Math.abs(p.y - at.y) < 20)
        if (permanent) used.push(at)
        if (marker.getTooltip()?.options.permanent === permanent) continue
        marker.unbindTooltip().bindTooltip(number ? String(number) : t('susu.transfer'), {
          permanent, direction: 'top', offset: [0, -5], className: 'susu-number',
        })
      }
    }
    labels()
    map.on('zoomend', labels)
    return () => { map.off('zoomend', labels); group.remove() }
  }, [map, legs, route.kind, bounds, part])
  return <div className="susu-preview">
    <div className="h-stack susu-segments">
      <strong className="fill">{title(route)}</strong>
      <IconButton icon={ChevronLeft} label={t('susu.previous')} disabled={part < 0} onClick={() => setPart(part - 1)}/>
      <select aria-label={t('susu.leg')} value={part} onChange={e => setPart(Number(e.target.value))}>
        <option value={-1}>{t('susu.overview', { n: starts.length })}</option>
        {starts.map((_, i) => <option key={i} value={i}>{t('susu.part', { n: i + 1 })}</option>)}
      </select>
      <IconButton icon={ChevronRight} label={t('susu.next')} disabled={part >= starts.length - 1} onClick={() => setPart(part + 1)}/>
    </div>
    <div className="canvas susu-map">
      <div className="map-surface" ref={box} aria-label={title(route)}/>
      <MapControls map={map} atlas={atlas} focus={focus} follow={follow} setFollow={setFollow}/>
      {imageError && <button className="button susu-retry" onClick={() => retry(n => n + 1)}>{t('susu.retryImage')}</button>}
    </div>
    <small>{t('susu.legend')}</small>
  </div>
}

function Picker({ catalog, busy, save }: {
  catalog: SusuCatalog; busy: boolean; save: (mapId: string, segments: SusuSegmentSelection[], show: boolean) => void
}) {
  const { home, disabledPlugins, downloadMissingMap, downloadingMap } = useWorkspace()
  const snapshot = useSnapshot()
  const options = snapshot?.overlayOptions
  const wikiUpdate = useWikiUpdate()
  const task = useTaskActive() || snapshot?.codexActive
  const [mapId, chooseMap] = useState(home?.atlas.id)
  const [focusId, chooseRoute] = useState('')
  const [requestedPart, setPart] = useState<number>()
  const byMap = useMemo(() => {
    const groups = new Map<string, SusuRoute[]>()
    for (const route of catalog.routes) {
      const group = groups.get(route.mapId)
      if (group) group.push(route)
      else groups.set(route.mapId, [route])
    }
    return groups
  }, [catalog])
  const maps = home?.atlases.filter(a => byMap.has(a.id)) ?? []
  const atlas = maps.find(a => a.id === mapId) ?? maps[0]
  const routes = byMap.get(atlas?.id) ?? []
  const selected = (options?.susuSegments ?? []).filter(s => routes.some(r => r.id === s.routeId &&
    s.segment >= 0 && s.segment < (r.segmentStarts?.length ?? r.legs.length)))
  const detail = routes.find(r => r.id === focusId)
  const route = detail ?? routes.find(r => selected.some(s => s.routeId === r.id)) ?? routes[0]
  const starts = useMemo(() => route?.segmentStarts ?? route?.legs.map((_, i) => i) ?? [], [route])
  if (!atlas || !route) return <p role="alert">{t('susu.reload')}</p>
  const parts = selected.filter(s => s.routeId === route.id).map(s => s.segment)
  const initialPart = parts.length ? Math.min(...parts) : 0
  const part = requestedPart != null && requestedPart < starts.length ? requestedPart : initialPart
  const enabled = snapshot?.susuOverlayEnabled === true
  const registered = atlas.standardBounds
  const disabled = busy || !options || home?.sessionChild || disabledPlugins.includes('overlay')
  return <>
    <div className="h-stack susu-bar">
      <div className="segments" role="group" aria-label={t('susu.map')}>
        {maps.map(a => <button key={a.id} aria-pressed={a.id === atlas.id} onClick={() => {
          chooseMap(a.id); chooseRoute(''); setPart(undefined)
        }}>{mapName(a.id)}</button>)}
      </div>
      {!atlas.hasImage && <button className="button" disabled={!!downloadingMap || !!home?.sessionChild}
        onClick={() => void downloadMissingMap(atlas.id)}><Download size={15}/>
        {t(downloadingMap === atlas.id ? 'susu.downloading' : 'susu.base')}</button>}
    </div>
    <div className="susu-layout">
      <div className="susu-choices">
        <div className="h-stack susu-count"><b>{t('susu.chosen', { n: selected.length })}</b><span className="fill"/>
          <button className="link" disabled={disabled || !selected.length} onClick={() => save(atlas.id, [], false)}>{t('susu.clear')}</button>
        </div>
        {detail ? <>
          <div className="h-stack susu-detail">
            <IconButton icon={ChevronLeft} label={t('susu.back')} onClick={() => { chooseRoute(''); setPart(undefined) }}/>
            <strong>{title(route)}</strong>
          </div>
          <div className="susu-list susu-parts" key={route.id}>
            {starts.map((start, i) => {
              const points = route.legs.slice(start, starts[i + 1]).flat().filter(p => p.number > 0)
              const label = t('susu.part', { n: i + 1 })
              const checked = parts.includes(i)
              return <section className="susu-part" key={i} data-current={part === i}>
                <div className="h-stack susu-part-head">
                  <button type="button" className="fill" aria-pressed={part === i} onClick={() => setPart(i)}>{label}</button>
                  <input type="checkbox" role="switch" aria-label={t('susu.show', { name: title(route), part: label })}
                    checked={checked} disabled={disabled || !registered && !checked || !route.segmentStarts && i > 0 && !checked}
                    onChange={() => {
                      setPart(i)
                      save(atlas.id, checked ? selected.filter(s => s.routeId !== route.id || s.segment !== i) :
                        [...selected, { routeId: route.id, segment: i }], !checked)
                    }}/>
                  <small>{t('susu.points', { n: points.length })}</small>
                  <i className="susu-color" style={{ background: route.colors[start] }}/>
                </div>
                <ul className="susu-targets">
                  {points.map(p => <li key={p.number}>{p.name || t('susu.target', { n: p.number })}</li>)}
                </ul>
              </section>
            })}
          </div>
        </> : <div className="susu-list">
          {routes.map(item => {
            const count = selected.filter(s => s.routeId === item.id).length
            const colors = item.segmentStarts?.slice(0, 3).map(index => item.colors[index]) ?? item.colors.slice(0, 3)
            return <button type="button" className="susu-row" key={item.id} onClick={() => {
              chooseRoute(item.id); setPart(undefined)
            }}>
              <i className="susu-color" style={{ background: colors.length > 1 ? 'conic-gradient(' + colors.join(',') + ')' : colors[0] }}/>
              <span>{title(item)}</span>
              <small>{count ? t('susu.chosen', { n: count }) : t('susu.parts', { n: item.segmentStarts?.length ?? item.legs.length })}</small>
              <ChevronRight size={14}/>
            </button>
          })}
        </div>}
        {registered && !task && !enabled && selected.length > 0 && <button className="button primary" disabled={disabled}
          onClick={() => save(atlas.id, selected, true)}>{t(snapshot?.susuOverlayEnabled == null ? 'susu.applyPreset' : 'susu.enable')}</button>}
        {registered && selected.length > 0 && enabled && !snapshot?.wiki && <>
          <button className="button" disabled={disabled || wikiUpdate.pending} onClick={() => void updateWikiResources()}>
            {t(wikiUpdate.pending ? 'susu.loadingResources' : wikiUpdate.error ? 'susu.retryResources' : 'hud.download')}
          </button>
          {!!wikiUpdate.error && <small role="alert" className="danger">{message(wikiUpdate.error)}</small>}
        </>}
        <small>{t(disabledPlugins.includes('overlay') ? 'susu.plugin' : 'susu.how')}</small>
        <small role="status">{!atlas.hasImage ? t('susu.noImage') : !registered ? t('susu.unregistered') : task && selected.length ? t('susu.paused') : enabled && options && selected.length ?
          t('susu.active', { key: options.toggleKey }) : t('susu.inactive')}</small>
      </div>
      {registered && <Preview key={route.id} atlas={atlas} route={route} starts={starts} part={part} setPart={setPart}/>}
    </div>
  </>
}

// A download can outlive the workshop tab. The tools dialog joins the same request.
let pendingUpdate: Promise<SusuCatalog> | undefined
const refresh = () => pendingUpdate ??= request('updateSusuRoutes').finally(() => { pendingUpdate = undefined })

export default function SusuRoutes({ close }: { close?: () => void }) {
  const { home, disabledPlugins, go, setPluginFocus } = useWorkspace()
  const { run, busy } = useAction()
  const [catalog, setCatalog] = useState<SusuCatalog | null>()
  const [error, setError] = useState('')
  const [updating, setUpdating] = useState(false)
  useEffect(() => {
    if (!desktop || home?.sessionChild) return
    let live = true
    const read = () => request('susuRoutes')
    const inFlight = pendingUpdate
    const loading = inFlight ? inFlight.catch(reason => {
      if (live) setError(message(reason))
      return read()
    }) : read()
    void loading.then(async value => {
      if (!live) return
      setCatalog(value ?? null)
      if (inFlight || !value || value.version === 2) return
      setUpdating(true)
      try {
        const migrated = await refresh()
        if (live) setCatalog(migrated)
      } catch (reason) {
        if (live) setError(message(reason))
      } finally {
        if (live) setUpdating(false)
      }
    }, reason => {
      if (live) { setCatalog(null); setError(message(reason)) }
    })
    return () => { live = false }
  }, [home?.sessionChild])
  function update() {
    void run(async () => {
      setError(''); setUpdating(true)
      try { setCatalog(await refresh()) }
      catch (reason) { setError(message(reason)) }
      finally { setUpdating(false) }
    })
  }
  function save(mapId: string, segments: SusuSegmentSelection[], show: boolean) {
    void run(async () => {
      const snapshot = await request('selectSusuRoutes', { mapId, segments, show })
      receive(snapshot)
      if (show && !snapshot.wiki) void updateWikiResources()
    })
  }
  const open = (target: 'susu' | 'susuLicense') => void run(() => request('openAboutLink', { target }))
  const content = <div className="susu-content">
    <div className="h-stack susu-bar">
      {!close && <h2>{t('susu.title')}</h2>}
      {catalog && <small>{t('susu.updated', { time: new Date(catalog.updated).toLocaleString('zh-CN') })}</small>}
      <span className="fill"/>
      {catalog && <button className="button" disabled={busy || updating || home?.sessionChild} onClick={update}>
        <RefreshCw size={15} className={updating ? 'spin' : ''}/>{t(updating ? 'susu.downloading' : 'susu.refresh')}</button>}
      {!close && <button className="button" onClick={() => {
        if (disabledPlugins.includes('overlay')) go('plugins')
        else { setPluginFocus('overlay'); go('tools') }
      }}>
        <MapPinned size={15}/>{t('hud.title')}</button>}
    </div>
    {error && <p role="alert" className="danger">{error}</p>}
    {!desktop || home?.sessionChild ? <p>{t(desktop ? 'session.guard.overlay' : 'shell.desktopOnly')}</p> :
      catalog === undefined ? <Loading/> : catalog ? <Picker catalog={catalog} busy={busy || updating} save={save}/> :
      <div className="susu-start">
        <MapPinned size={36}/><h2>{t('susu.first')}</h2><p>{t('susu.intro')}</p>
        <button className="button primary" disabled={busy} onClick={update}>
          <Download size={16}/>{t(updating ? 'susu.downloading' : 'susu.download')}</button>
      </div>}
    <div className="susu-credit">
      <button className="link" disabled={busy || !desktop || home?.sessionChild} onClick={() => open('susu')}>{t('susu.source')}</button>
      <button className="link" disabled={busy || !desktop || home?.sessionChild} onClick={() => open('susuLicense')}>{t('susu.license')}</button>
      <span>{t('susu.credit')}</span>
    </div>
  </div>
  if (close) return createPortal(<div className="susu-modal"><Dialog title={t('susu.title')} close={close} busy={busy} focusBody
    className="susu-dialog" footer={<button className="button" disabled={busy} onClick={close}>{t('common.close')}</button>}>
    {content}
  </Dialog></div>, document.body)
  return <div className="page susu-page">{content}</div>
}
