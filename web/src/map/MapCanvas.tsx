import { useRelief } from './TerrainMap'
import { useEffect, useMemo, useRef, useState } from 'react'
import { discoveryLayer } from './discoveryFilters'
import { LayerMenu } from './LayerMenu'
import { AtlasSwitcher, MapControls } from './MapControls'
import { useMapLayers } from './useMapLayers'
import { DiscoveryPins } from './DiscoveryPins'
import { PointCard, usePointCard } from './PointCard'
import { hasSavedView, useAtlasMap } from './useAtlasMap'
import 'leaflet/dist/leaflet.css'
import {
  ChevronDown, Crosshair, ImagePlus,
  MapPinPlus, MapPinned, PanelRightClose, PanelRightOpen, Settings2,
} from 'lucide-react'
import { request, useActive, useRunId, useRunningMap, useRunningPlugin, useSnapshot } from '../bridge'
import type { FoundEvents } from '../FarmShinyRecords'
import type { Atlas, Point, Route } from '../model'
import type { KiboSite } from '../kibo'
import { useCatalog, KiboSites, useKibo } from './KiboCatalog'
import { pointLabel, t } from '../text'
import { Dialog, Field, IconButton, notify, report, useAction } from '../ui'
import { useWorkspace } from '../workspace'
import { boundsOf, CooldownRings, Drawing, fitAtlas, fitPoints, fitTrack, latLng, LiveDrawing, RouteTrack,
  RouteLegend } from './Drawing'
import { EditHint, EditTools } from './EditorPanel'
import { SpawnSites } from './SpawnPicker'
import type { Editor } from './useEditor'
import { readRoute, type Preview } from './usePlan'
import { DiscoveryFilters, PatrolDrawing } from './PatrolDrawing'
import { FarmShinyDrawing, FIT_FARM_SHINY } from './FarmShinyDrawing'
import { ExploreControls, ExploreStatus, type ExploreMenu } from './ExploreControls'
import './canvas.css'

export function MarkDialog({ position, close, mapId }: { position: Point; close: () => void; mapId: string }) {
  const relief = useRelief()
  const [detail, setDetail] = useState('')
  const { run, busy } = useAction()
  const { inspect } = useWorkspace()
  function save() {
    void run(async () => {
      const discovery = await request('mark', { position, detail: detail.trim(), mapId })
      close()
      inspect({ discovery })
      notify(t('map.markSaved'))
    })
  }
  return <Dialog title={t('map.markTitle')} close={close} busy={busy} footer={<>
    <button className="button" disabled={busy} onClick={close}>{t('common.cancel')}</button>
    <button className="button primary" disabled={busy} onClick={save}>{t('map.markSave')}</button>
  </>}>
    <p className="copy">{t('map.markInfo')} · {pointLabel(position, relief)}</p>
    <Field label={t('map.markName')}><textarea maxLength={512} value={detail} placeholder={t('map.markPlaceholder')}
      onChange={e => setDetail(e.target.value)} /></Field>
  </Dialog>
}

function MeasuredMark({ mark }: { mark: (point: Point) => void }) {
  const snapshot = useSnapshot()
  const measured = snapshot?.state === 'running' ? snapshot.pose : undefined
  return <IconButton className="float" icon={Crosshair} label={t('map.measuredMark')} disabled={!measured}
    onClick={() => measured && mark(measured)} />
}

type CanvasProps = {
  activeLine: string
  station?: Point
  reviewing: boolean
  reviewMap: (id: string) => void
  hovered: string
  atlas?: Atlas
  visible: boolean
  ed?: Editor
  route?: Route
  records: FoundEvents
  preview: Preview
  panelOpen?: boolean
  onTogglePanel?: () => void
}
export function MapCanvas({ activeLine, station, records, atlas, visible, reviewing, reviewMap, hovered, ed, route, preview, panelOpen = true, onTogglePanel }: CanvasProps) {
  const { farmShiny, patrol, showMapDialog, edit, configure, highlight, selectMap, home, inspect, today, page, routeFocus, requestRouteFocus } = useWorkspace()
  const liveMap = useRunningMap()
  const atHome = home?.atlas.id === atlas?.id
  const liveVisible = !liveMap || liveMap === atlas?.id
  const switching = useAction()
  const otherMap = atlas?.id === 'felis' ? 'sprout-valley' : 'felis'
  const [menu, setMenu] = useState<'atlas' | 'layers' | ExploreMenu>()
  const shiny = page === 'farm_shiny'
  const prefs = useMapLayers(reviewing ? 'history' : ed ? ed.group === 'shiny' ? 'farmEdit' : 'patrolEdit'
    : shiny || page === 'farm' ? 'farm' : 'patrol')
  const { layers, set: setLayers } = prefs
  const [marking, mark] = useState(false)
  const [position, setPosition] = useState<Point>()
  const [show, setShow] = useState(!document.hidden)
  const [opened, setOpened] = useState(visible)
  useEffect(() => { if (visible) setOpened(true) }, [visible])
  const { map, box, click, coords, imageError, retry, follow, setFollow } = useAtlasMap(atlas, (opened || visible) && layers.image,
    visible && !reviewing ? prefs.page : undefined)
  const focus = reviewing && (!highlight?.row.mapId || highlight.row.mapId === atlas?.id) ? highlight : undefined
  const active = visible && show
  const taskActive = useActive()
  const plugin = useRunningPlugin()
  const runId = useRunId()
  const editing = !!ed
  const autoFocus = !editing && !reviewing && visible && liveVisible &&
    (shiny ? plugin === 'farm_shiny' : plugin === 'patrol' || plugin === 'farm')
  const liveCatalog = useKibo(active && !editing && !reviewing ? atlas?.id : undefined)
  const catalog = useCatalog(ed?.catalog ?? liveCatalog, layers, prefs.page)
  const drawing = !!ed && (ed.tool !== 'pan' || !!ed.sketch || !!ed.picker)
  const { card, close, events } = usePointCard(map, discovery => inspect({ discovery }), () => {
    setMenu(undefined)
    setFollow(false)
  })
  const site = card && !('position' in card.item) ? card.item : undefined
  const discovery = card && 'position' in card.item ? card.item : undefined
  // Open line events already own a catch card. Render the remaining daily discoveries once.
  const marks = useMemo(() => {
    const pending = new Set(shiny ? records.events.filter(e => !e.state && e.position).map(e => e.scope + ':' + e.line + ':' + e.id) : [])
    return today.marks.filter(m => m.mapId === atlas?.id && !m.unlocated && layers[discoveryLayer(m)] && !pending.has(m.source))
  }, [shiny, layers, records.events, today.marks, atlas?.id])
  function locate(point: Point) {
    if (!map) return
    setFollow(false)
    map.setView(latLng(point), Math.max(map.getZoom(), 2), { animate: false })
  }
  useEffect(() => { if (station && (shiny || page === 'farm')) locate(station) }, [station])
  useEffect(() => {
    if (!active || !map || editing || reviewing || !routeFocus || route?.id !== routeFocus.id) return
    setFollow(false)
    fitPoints(map, route.points)
    requestRouteFocus(undefined)
  }, [routeFocus, route, active, editing, reviewing, map, setFollow, requestRouteFocus])
  function view(item: KiboSite) {
    mark(false)
    locate(item)
    if (drawing) setMenu(undefined)
    else events.open(item)
  }
  const hasImage = atlas?.hasImage && !imageError
  const empty = !hasImage && !editing && !route?.points.length && !marking

  click.current = point => {
    setMenu(undefined)
    close()
    if (reviewing || !atlas || !boundsOf(atlas).contains(latLng(point))) return
    if (ed) { if (!ed.busy && !ed.picker) { setFollow(false); ed.place(point) } }
    else if (marking) { mark(false); setPosition(point) }
  }
  useEffect(() => {
    const sync = () => setShow(!document.hidden)
    document.addEventListener('visibilitychange', sync)
    return () => document.removeEventListener('visibilitychange', sync)
  }, [])
  useEffect(() => { if (drawing || marking) setFollow(false) }, [drawing, marking, ed?.tool, setFollow])
  useEffect(() => {
    mark(false)
    setPosition(undefined)
    close()
    setMenu(undefined)
    setFollow(false)
  }, [editing, visible, reviewing, page, prefs.page])
  useEffect(() => {
    if (autoFocus && layers.player) setFollow(true)
  }, [autoFocus, runId, page, setFollow])
  useEffect(() => {
    if (!shiny) return
    const stop = () => setFollow(false)
    window.addEventListener(FIT_FARM_SHINY, stop)
    return () => window.removeEventListener(FIT_FARM_SHINY, stop)
  }, [shiny, setFollow])
  useEffect(() => { if (drawing || marking || menu || !active) close() }, [drawing, marking, menu, active])
  const reviewCoverage = reviewing && layers.coverage
  const viewport = useRef<{ map: typeof map; mode: string; focus: typeof focus; manual: boolean } | undefined>(undefined)
  useEffect(() => {
    if (!active || !map) return
    map.invalidateSize({ animate: false })
    const mode = reviewing ? 'review' : editing ? 'edit' : 'live'
    if (viewport.current?.map !== map || viewport.current.mode !== mode || viewport.current.focus !== focus)
      viewport.current = { map, mode, focus, manual: false }
    const current = viewport.current
    if (follow || !reviewing && hasSavedView(map)) current.manual = true
    if (current.manual || (focus && !focus.loaded)) return
    // 自动预览跟随窗口大小，暂时隐藏页面也保留手动视角。
    const stopFit = () => { current.manual = true; map.off('resize', fit) }
    const fit = () => {
      map.off('movestart', stopFit)
      if (focus && (focus.track.length || focus.plans.length)) fitTrack(map, focus, reviewCoverage)
      else if (atlas) fitAtlas(map, atlas)
      map.on('movestart', stopFit)
    }
    fit()
    map.on('resize', fit)
    return () => { map.off('resize', fit); map.off('movestart', stopFit) }
  }, [active, map, focus, editing, reviewing, atlas, reviewCoverage, follow])
  useEffect(() => {
    if (!ed?.focus || !map) return
    setFollow(false)
    if (ed.focus.fit) fitPoints(map, ed.focus.fit)
    else if (ed.focus.zoom) locate(ed.focus.point)
    else map.panTo(latLng(ed.focus.point), { animate: false })
  }, [map, ed?.focus])
  useEffect(() => {
    if (!active) return
    function keyboard(event: KeyboardEvent) {
      if (event.key === 'Escape' && (menu === 'layers' || menu === 'explore' || menu === 'cursor' || menu === 'overlay')) {
        setMenu(undefined)
        return
      }
      if (event.target instanceof HTMLElement && event.target.closest('input, select, textarea, [role=dialog]')) return
      if (event.key === 'Escape') {
        if (ed?.picker) return ed.picker.cancel()
        setMenu(undefined)
        close()
        mark(false)
        if (!ed?.sketch) ed?.switchTool('pan')
      }
      if (ed?.picker) return
      if (event.key === 'Delete' && !event.repeat && ed && !ed.busy && !ed.sketch && !document.querySelector('[role=dialog], dialog[open]')) {
        ed.removePoint()
      }
      if (event.ctrlKey && ed && !ed.busy) {
        const key = event.key.toLowerCase()
        if (key === 'z' || key === 'y') {
          event.preventDefault()
          if (event.shiftKey || key === 'y') ed.redo()
          else ed.undo()
        }
      }
    }
    window.addEventListener('keydown', keyboard)
    return () => window.removeEventListener('keydown', keyboard)
  }, [ed, active, menu])
  if (reviewing) {
    const track = focus?.track
    const hasTrack = !!track?.length || !!focus?.plans.length
    return <div className="canvas review-map">
      <div ref={box} className="map-surface" aria-label={t('history.track')} />
      {map && atlas && active && hasTrack && <Drawing map={map} atlas={atlas} focus={focus} layers={layers}/>}
      {atlas && <div className="atlas-controls">
        <AtlasSwitcher atlas={atlas} atlases={home?.atlases} open={menu === 'atlas'}
          toggle={() => setMenu(menu === 'atlas' ? undefined : 'atlas')} change={reviewMap}/>
        {!hasImage && <button className="grid-badge float" onClick={() => imageError ? retry(n => n + 1) : configure('map')}>
          {t(imageError ? 'map.imageRetry' : 'map.empty')}
        </button>}
      </div>}
      <div className="map-top-right">
        <LayerMenu prefs={prefs} open={menu === 'layers'} toggle={() => setMenu(menu === 'layers' ? undefined : 'layers')}/>
      </div>
      {focus && !hasTrack && <span className="review-notice float" role="status">
        {t(!focus.loaded ? 'common.loading' : focus.row.emptyMap ? 'history.emptyMap' : 'history.noTrack')}
      </span>}
      <MapControls map={map} atlas={atlas} follow={follow} setFollow={setFollow} close={() => setMenu(undefined)}
        label="history.fit" focus={map && focus && hasTrack ? () => fitTrack(map, focus, layers.coverage) : undefined}/>
      <div className="map-info"><span className="map-coords" ref={coords}>{t('common.empty')}</span></div>
    </div>
  }
  const fallbackRoute = page === 'map' && patrol.checked.find(row => row.mapId === atlas?.id && !patrol.hidden.includes(row.id))
  const canFitBatch = shiny && farmShiny.checked.some(line => line.mapId === atlas?.id && !farmShiny.hidden.includes(line.id))
  const cursor = marking || (ed && ed.tool !== 'pan')
  return <>
    <div className={'canvas' + (cursor ? ' picking' : '')}>
      <div ref={box} className="map-surface" aria-label={t('map.title')} />
      {map && atlas && active && <>
        {shiny ? <FarmShinyDrawing map={map} atlas={atlas} layers={layers} records={records} hovered={hovered} activeLine={activeLine}/> :
          ed?.picker ? <SpawnSites map={map} picker={ed.picker} visited={catalog.visited}/> :
          <Drawing map={map} atlas={atlas} route={route} plan={preview.drawingPlan} ed={ed} layers={layers} />}
        {!ed?.picker && !marking && <KiboSites passive={drawing} map={map} data={catalog} events={events} selected={site?.id}/>}
        {!shiny && !ed?.picker && <PatrolDrawing hovered={hovered} map={map} atlas={atlas} layers={layers} route={route} farmEdit={ed?.group === 'shiny'}/>}
        {!ed?.picker && !marking && <DiscoveryPins map={map} items={marks} events={events} passive={drawing} selected={discovery?.id}/>}
        {!drawing && !marking && card && !menu && (!site || catalog.visible.includes(site)) &&
          (!discovery || marks.some(m => m.id === discovery.id)) &&
          <PointCard key={card.item.id} map={map} card={card} items={marks} visited={catalog.visited} close={close} locate={locate}/>}
        {(!ed || layers.measured) && liveVisible && <RouteTrack map={map} layers={layers} mapId={atlas.id} plugin={shiny || ed?.group === 'shiny' ? 'farm_shiny' : page === 'farm' ? 'farm' : 'patrol'}/>}
        {taskActive && liveVisible && <LiveDrawing map={map} layers={layers} follow={follow} adaptive={autoFocus} />}
      </>}
      <div className="atlas-toolbar">
      <div className="atlas-controls">
        <div className="atlas-anchor">
          <button className="atlas-title float" aria-expanded={menu === 'atlas'}
            onClick={() => setMenu(menu === 'atlas' ? undefined : 'atlas')}>
            <MapPinned size={16} /><b>{t(atlas?.id === 'felis' ? 'atlas.felis' : 'atlas.sprout-valley')}</b><ChevronDown size={14} />
          </button>
          {menu === 'atlas' && <div className="atlas-pop float">
            {atlas && <small>{t('map.version', { version: atlas.version })}</small>}
            {atlas && <button disabled={taskActive || switching.busy} onClick={() =>
              switching.run(async () => { await selectMap(otherMap); setMenu(undefined) })}>
              <MapPinned size={15} />{t('atlas.switch', { name: t('atlas.' + otherMap) })}
            </button>}
            <button disabled={!atlas || !atHome || taskActive} onClick={() => {
              setMenu(undefined)
              if (atlas?.hasImage) showMapDialog('import')
              else configure('atlas')
            }}>
              <ImagePlus size={15} />{t(atlas?.hasImage ? 'atlas.replace' : 'atlas.import')}
            </button>
            <button onClick={() => { setMenu(undefined); configure('map') }}>
              <Settings2 size={15} />{t('map.imageSettings')}
            </button>
          </div>}
        </div>
        {atlas && !hasImage && !empty && <button className="float grid-badge" onClick={() => {
          if (imageError) retry(n => n + 1)
          else configure('atlas')
        }}><ImagePlus size={14} />{t(imageError ? 'map.imageRetry' : 'map.import')}</button>}
        {atlas && !ed && (shiny || !empty) && <DiscoveryFilters mapId={atlas.id} layers={layers} setLayers={setLayers} />}
      </div>
      <div className="map-top-right">
        {!ed && taskActive && liveVisible && <MeasuredMark mark={setPosition}/>}
        {map && atlas && (shiny || page === 'farm' || ed?.group === 'shiny') && <CooldownRings map={map} layers={layers} mapId={atlas.id} />}
        {!ed && <IconButton className="float" icon={MapPinPlus} label={t('map.mark')} disabled={!map}
          active={marking} onClick={() => { setFollow(false); mark(!marking); setMenu(undefined) }} />}
        <LayerMenu prefs={prefs} open={menu === 'layers'} toggle={() => setMenu(menu === 'layers' ? undefined : 'layers')}
          picking={!!ed?.picker} catalog={catalog} choose={view}/>
        {onTogglePanel && <IconButton className="float" icon={panelOpen ? PanelRightClose : PanelRightOpen}
          label={t(panelOpen ? 'map.collapsePanel' : 'map.expandPanel')}
          onClick={() => { onTogglePanel(); setMenu(undefined) }} />}
      </div>
      </div>
      {empty && <div className="atlas-empty">
        <span className="atlas-emblem"><MapPinned size={32} /></span>
        <h2>{t(imageError ? 'map.imageError' : 'map.empty')}</h2>
        <p>{t(atlas ? 'map.emptyHelp' : 'map.browserHelp')}</p>
        {atlas && <div className="h-stack">
          <button className="button primary" disabled={!atHome || taskActive} onClick={() => showMapDialog('download')}>{t('atlas.download')}</button>
          <button className="button" disabled={!atHome || taskActive} onClick={() => showMapDialog('import')}>
            <ImagePlus size={16} />{t('map.import')}
          </button>
          {imageError ? <button className="button" onClick={() => retry(n => n + 1)}>{t('map.imageRetry')}</button>
            : <button className="button" onClick={() => edit('')}>{t('map.toEditor')}</button>}
        </div>}
      </div>}
      <MapControls map={map} atlas={atlas} follow={follow} setFollow={setFollow} player={layers.player} close={() => setMenu(undefined)}
        focus={map && ed?.picker?.picks.length ? () => fitPoints(map, ed.picker!.picks)
          : map && route?.points.length ? () => fitPoints(map, route.points)
          : fallbackRoute ? () => { void readRoute(fallbackRoute).then(row => fitPoints(map!, row.points), report) }
          : canFitBatch ? () => window.dispatchEvent(new Event(FIT_FARM_SHINY)) : undefined}>
        <ExploreControls menu={menu} change={setMenu} atlas={atHome ? atlas : undefined}
          reveal={() => setLayers({ ...layers, player: true })}/>
      </MapControls>
      {ed && !ed.picker && <><EditTools ed={ed} /><EditHint ed={ed} /></>}
      {marking && <div className="edit-hint float">{t('map.markMode')}
        <button className="link" onClick={() => mark(false)}>{t('common.cancel')}</button>
      </div>}
      {atlas && <div className="map-info">
        {active && liveVisible && <ExploreStatus />}
        <span className="map-coords" ref={coords} aria-label={t('map.position')}>{t('common.empty')}</span>
        {!ed?.picker && layers.path && <RouteLegend route={route} shiny={shiny}/>}
      </div>}
    </div>
    {position && atlas && <MarkDialog mapId={atlas.id} position={position} close={() => setPosition(undefined)} />}
  </>
}
