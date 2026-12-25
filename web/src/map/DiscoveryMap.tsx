import { TerrainMap, useRelief } from './TerrainMap'
import type { Relief } from './relief'
import { useEffect, useMemo, useRef, useState } from 'react'
import { MapControls } from './MapControls'
import { LayerMenu } from './LayerMenu'
import { useMapLayers } from './useMapLayers'
import { ExploreControls, ExploreStatus, type ExploreMenu } from './ExploreControls'
import { discoveryLayer, filterDiscoveries, isFarm } from './discoveryFilters'
import { LocationIndicator } from './LocationIndicator'
import {
  ChevronDown, MapPinned,
  MapPinPlus, PanelRightClose, PanelRightOpen, RefreshCw, Search, Trash2,
} from 'lucide-react'
import { desktop, request, useActive, useRunningMap } from '../bridge'
import type { Atlas, Commands, Discovery, Point } from '../model'
import { mapName, pointLabel, t, time } from '../text'
import { Blank, Dialog, IconButton, notify, Segments, useAction } from '../ui'
import { useWorkspace } from '../workspace'
import { boundsOf, fitAtlas, fitPoints, latLng, LiveDrawing } from './Drawing'
import { categories, DiscoveryIcon, FarmDiscoveryIcon, estimatedDiscovery, fromFarmShiny, markerType, type Category } from './DiscoveryIcon'
import { DiscoveryPins } from './DiscoveryPins'
import { MarkDialog } from './MapCanvas'
import { displayPoint, type KiboSite } from '../kibo'
import { useCatalog, KiboSites, useKibo } from './KiboCatalog'
import { DiscoveryDetail } from './KiboDetail'
import { EggReceiptLink, PointCard, ReviewButtons, usePointCard } from './PointCard'
import { hasSavedView, useAtlasMap } from './useAtlasMap'
import './discovery.css'

const sources = [{ key: 'patrol', title: t('find.patrol') }, { key: 'farm', title: t('find.farm') }] as const
const scopes = [{ key: 'today', title: t('map.today') }, { key: 'all', title: t('history.all') }] as const
const reviews = ['all', 'pending', 'caught', 'falsePositive'] as const
type ReviewFilter = typeof reviews[number]
function status(item: Discovery) { return item.review || 'pending' }
type CategoryFilter = 'all' | Category
const filterTabs: readonly CategoryFilter[] = ['all', ...categories]

function itemSubtitle(item: Discovery, kind: Category, relief: Relief, allDates: boolean) {
  const parts = [time(item.time, allDates), item.unlocated ? t('find.noFix') : pointLabel(displayPoint(item), relief)]
  if (!item.unlocated && estimatedDiscovery(item)) parts.splice(1, 0, t('find.estimate'))
  if (kind === 'manual') {
    const note = item.detail.trim()
    if (note) parts.push(note.slice(0, 55))
  } else if (fromFarmShiny(item)) {
    parts.push(t('kibo.farmSource'))
  } else if (item.counts) {
    const total = item.counts.mini + item.counts.world
    if (total > 0) parts.push(t('find.observations', { n: total }))
  }
  return parts.join(' · ')
}

function MapView({ atlas, switchTo, source, setSource }: {
  atlas: Atlas; switchTo: (id: string) => void; source: 'patrol' | 'farm'; setSource: (next: 'patrol' | 'farm') => void
}) {
  const { home, discoveryTarget, today, allDates, setAllDates, configure, deleteMark } = useWorkspace()
  const relief = useRelief()
  const active = useActive()
  const liveMap = useRunningMap()
  const deleting = useAction()
  const [clearPlan, setClearPlan] = useState<Commands['previewStorage'][1]>()
  const [confirmClear, setConfirmClear] = useState(false)
  const shownKinds = categories.filter(kind => source !== 'farm' || kind !== 'manual')
  const prefs = useMapLayers('discover')
  const { layers, set: setLayers } = prefs
  const [reveal, setReveal] = useState<number>()
  const [category, setCategory] = useState<CategoryFilter>('all')
  const [menu, setMenu] = useState<'layers' | ExploreMenu>()
  const [panel, open] = useState(true)
  const [selected, select] = useState<number>()
  const [details, expand] = useState<number>()
  const [review, setReview] = useState<ReviewFilter>('pending')
  const catalog = useCatalog(useKibo(atlas.id), layers, 'discover')
  const [marking, mark] = useState(false)
  const [position, setPosition] = useState<Point>()
  const [query, search] = useState('')
  const [target, setTarget] = useState<Point>()
  const rowRefs = useRef(new Map<number, HTMLElement>())
  const { map, box, coords, click, imageError, retry, follow, setFollow } = useAtlasMap(atlas, layers.image, 'discover')
  const { card, close: closeCard, events } = usePointCard(map, item => choose(item, 'map'), () => {
    setMenu(undefined)
    setFollow(false)
  })
  const site = card && !('position' in card.item) ? card.item : undefined
  const showPlayer = active && liveMap === atlas.id && layers.player
  const data = allDates ? today.archive : today.marks
  const ready = today.ready && !!data
  const { local, visible, byKind, byReview, listed } = useMemo(() =>
    filterDiscoveries(data ?? [], atlas.id, source, layers, review, category, reveal),
    [data, atlas.id, source, layers, review, category, reveal])
  const hiddenByLayer = local.length > 0 && !local.some(item => layers[discoveryLayer(item)] || item.id === reveal)
  const current = listed.find(item => item.id === selected)
  const layerFor = (kind: Category) => source === 'farm' && kind === 'special' ? 'farmShiny' : kind

  function center(point: Point) {
    setFollow(false)
    const detailZoom = current?.habitat && point === current.position ? 4 : 2
    map?.setView(latLng(point), Math.max(detailZoom, map.getZoom()), { animate: false })
  }
  function focusItem(item: Discovery) {
    if (!map || item.unlocated) return
    const point = displayPoint(item)
    let nearest = Infinity
    for (const other of visible) {
      if (item.id === other.id) continue
      const neighbor = displayPoint(other)
      const spacing = Math.hypot(point.x - neighbor.x, point.y - neighbor.y)
      if (spacing > 0) nearest = Math.min(nearest, spacing)
    }
    // 保留真实坐标。选中重叠图标时，放大到最近两个标记可以分别点选的级别。
    const zoom = Math.min(map.getMaxZoom(), Math.ceil(Math.log2(42 / nearest) * 4) / 4)
    setFollow(false)
    map.setView(latLng(point), Math.max(2, zoom, map.getZoom()), { animate: false })
  }
  function chooseSite(item: KiboSite) {
    select(undefined)
    mark(false)
    setTarget(undefined)
    center(item)
    events.open(item)
  }
  function locate(point: Point) {
    setTarget(point)
    center(point)
  }
  function choose(item: Discovery, origin: 'map' | 'link' | 'list') {
    const kind = markerType(item)
    closeCard()
    select(item.id)
    expand(origin === 'list' ? item.id : undefined)
    if (origin === 'link' && review !== 'all') setReview(status(item))
    open(true)
    setMenu(undefined)
    mark(false)
    setTarget(undefined)
    setReveal(layers[layerFor(kind)] ? undefined : item.id)
    if (origin === 'map' && selected === item.id) rowRefs.current.get(item.id)?.scrollIntoView({ block: 'start' })
    if (origin === 'link' && category !== 'all' && category !== kind) setCategory('all')
    if (origin === 'map') setFollow(false)
    else focusItem(item)
  }
  function toggleRow(item: Discovery) {
    if (selected === item.id && details === item.id) {
      expand(undefined)
      setTarget(undefined)
    } else {
      choose(item, 'list')
    }
  }
  function fit() {
    if (!map) return
    setFollow(false)
    fitAtlas(map, atlas)
  }
  function fitResults() {
    if (!map || !visible.length) return
    setFollow(false)
    fitPoints(map, visible.map(displayPoint))
  }
  function searchPoint() {
    const nums = query.trim().split(/\s*[,，]\s*|\s+/).filter(Boolean).map(Number)
    const point = { x: nums[0], y: nums[1] }
    if ((nums.length !== 2 && nums.length !== 3) || !nums.every(Number.isFinite) || !boundsOf(atlas).contains(latLng(point))) {
      notify(t('find.invalid'))
      return
    }
    setTarget(point)
    closeCard()
    select(undefined)
    setMenu(undefined)
    center(point)
  }
  function toggle(kind: Category) {
    closeCard()
    setReveal(undefined)
    const key = layerFor(kind)
    setLayers({ ...layers, [key]: !layers[key] })
  }
  function selectCategory(next: CategoryFilter) {
    setCategory(next)
    if (next !== 'all' && !layers[layerFor(next)]) setLayers({ ...layers, [layerFor(next)]: true })
    if (next !== 'all' && current && markerType(current) !== next) {
      select(undefined)
      setTarget(undefined)
    }
  }
  function switchScope(key: 'today' | 'all') {
    if ((key === 'all') === allDates) return
    setAllDates(key === 'all')
    select(undefined)
    closeCard()
    setTarget(undefined)
  }
  function count(kind: CategoryFilter, rows = listed) {
    if (!ready) return '—'
    return kind === 'all' ? rows.length : rows.filter(item => markerType(item) === kind).length
  }
  function removeManual(item: Discovery) {
    void deleting.run(async () => {
      if (await deleteMark(item.id)) {
        notify(t('map.markDeleted'))
        if (selected === item.id) {
          select(undefined)
          setTarget(undefined)
        }
      }
    })
  }
  function previewClear() {
    void deleting.run(async () => {
      const plan = await request('previewStorage', { scope: 'allPatrol', days: 0 })
      const history = plan.history
      if (!history || !(history.batches + history.runs + history.discoveries)) return notify(t('storage.empty'))
      setConfirmClear(false)
      setClearPlan(plan)
    })
  }
  function clearPatrol() {
    if (active || !confirmClear || !clearPlan?.history) return
    const { runs, discoveries } = clearPlan.history
    void deleting.run(async () => {
      try {
        await request('cleanStorage', { id: clearPlan.id })
        select(undefined)
        expand(undefined)
        closeCard()
        setTarget(undefined)
        today.refresh()
        notify(t('storage.done', { runs, discoveries }))
      } finally { setClearPlan(undefined) }
    })
  }
  click.current = point => {
    closeCard()
    setMenu(undefined)
    if (marking && boundsOf(atlas).contains(latLng(point))) { mark(false); setPosition(point) }
  }
  useEffect(() => {
    if (!map) return
    const item = discoveryTarget.mark
    if (item && item.mapId === atlas.id && isFarm(item) === (source === 'farm')) choose(visible.find(m => m.id === item.id) ?? item, 'link')
    else if (!hasSavedView(map)) fit()
  }, [map, discoveryTarget])
  useEffect(() => {
    if (!showPlayer) setFollow(false)
  }, [showPlayer, setFollow])
  useEffect(() => {
    if (!panel || selected == null) return
    const row = rowRefs.current.get(selected)
    if (!row) return
    row.scrollIntoView({ block: 'start', behavior: 'instant' })
    // End-of-list items gain scroll space after the evidence loads.
    const observer = new ResizeObserver(() => {
      if (!row.querySelector('.kibo-evidence')) return
      row.scrollIntoView({ block: 'start', behavior: 'instant' })
      observer.disconnect()
    })
    observer.observe(row)
    return () => observer.disconnect()
  }, [panel, selected, details, category, review, listed.length, discoveryTarget])
  useEffect(() => {
    if (selected != null && ready && !current && local.some(item => item.id === selected)) {
      select(undefined)
      setTarget(undefined)
    }
  }, [current, selected, ready, local])
  useEffect(() => { if (selected == null) setReveal(undefined) }, [selected])
  useEffect(() => { closeCard(); setTarget(undefined) }, [review, category, layers])
  useEffect(() => { if (menu || marking) closeCard() }, [menu, marking])
  useEffect(() => {
    function close(e: KeyboardEvent) {
      if (e.key !== 'Escape' || position || clearPlan ||
          e.composedPath().some(node => node instanceof HTMLElement && node.role === 'dialog')) return
      if (menu) setMenu(undefined)
      else if (marking) mark(false)
      else if (card) closeCard()
      else if (selected != null || target) { select(undefined); setTarget(undefined) }
      else open(false)
    }
    window.addEventListener('keydown', close)
    return () => window.removeEventListener('keydown', close)
  }, [menu, position, marking, card, selected, target, clearPlan])

  return <div className="discoveries">
    <section className={'canvas findings-map' + (marking ? ' picking' : '')}>
      <div className="map-surface" ref={box} aria-label={t('nav.discover')} />
      {map && <>
        {!marking && <KiboSites map={map} data={catalog} selected={site?.id} events={events}/>}
        <LocationIndicator map={map} target={target} item={current?.unlocated ? undefined : current}/>
        {!marking && <DiscoveryPins map={map} items={visible} selected={selected} events={events} />}
        {card && !menu && !marking && (!site || catalog.visible.includes(site)) &&
          <PointCard key={card.item.id} map={map} card={card} items={visible} visited={catalog.visited} close={closeCard} locate={center}/>}
        {active && liveMap === atlas.id && <LiveDrawing map={map} layers={layers} follow={follow} />}
      </>}
      <div className="findings-toolbar">
        <label className="float findings-atlas">
          <MapPinned size={16}/>
          <select aria-label={t('atlas.title')} value={atlas.id} onChange={e => switchTo(e.target.value)}>
            {(home?.atlases ?? [atlas]).map(a => <option key={a.id} value={a.id}>{mapName(a.id)}</option>)}
          </select>
        </label>
        <form className="float finding-search" onSubmit={e => { e.preventDefault(); searchPoint() }}>
          <input aria-label={t('find.search')} placeholder={t('find.search')} value={query}
            onChange={e => search(e.target.value)} />
          <IconButton icon={Search} label={t('find.locate')} onClick={searchPoint} />
        </form>
        <div className="fill" />
        {source === 'patrol' && <IconButton icon={MapPinPlus} className="float" label={t('map.mark')} active={marking}
          onClick={() => { setFollow(false); mark(!marking); setMenu(undefined) }} />}
        <LayerMenu prefs={prefs} open={menu === 'layers'} toggle={() => setMenu(menu === 'layers' ? undefined : 'layers')} catalog={catalog} choose={chooseSite} source={source}/>
        <IconButton icon={panel ? PanelRightClose : PanelRightOpen} className="float"
          label={t(panel ? 'find.collapse' : 'find.expand')} onClick={() => { open(!panel); setMenu(undefined) }} />
      </div>
      <div className="findings-filters">
        <Segments label={t('history.scope')} value={allDates ? 'all' : 'today'} items={scopes} onChange={switchScope} />
        <div className="finding-chips float">
          {shownKinds.map(kind => <button type="button" key={kind} className={layerFor(kind)} onClick={() => toggle(kind)}
            aria-label={t('discovery.' + kind)} title={t('discovery.' + kind)} aria-pressed={layers[layerFor(kind)]}>
            {layerFor(kind) === 'farmShiny' ? <FarmDiscoveryIcon/> : <DiscoveryIcon kind={kind}/>}
            <span>{t('discovery.' + kind)}</span><b>{count(kind)}</b>
          </button>)}
        </div>
        <IconButton icon={RefreshCw} className="float" label={t('common.refresh')} onClick={today.refresh} />
      </div>
      {(!atlas.hasImage || imageError) && <button className="float findings-warning"
        onClick={() => imageError ? retry(n => n + 1) : configure('map')}>
        {t(imageError ? 'map.imageRetry' : 'map.empty')}
      </button>}
      <div className="map-info">
        {liveMap === atlas.id && <ExploreStatus/>}
        <span className="map-coords" ref={coords} aria-label={t('map.position')}>{t('common.empty')}</span>
      </div>
      <MapControls map={map} atlas={atlas} follow={follow} setFollow={setFollow} player={layers.player} close={() => setMenu(undefined)}
        label="find.fit" focus={visible.length ? fitResults : undefined}>
        <ExploreControls menu={menu} change={setMenu} atlas={atlas.id === home?.atlas.id ? atlas : undefined} reveal={() => setLayers({ ...layers, player: true })}/>
      </MapControls>
      {marking ? <div className="edit-hint float">{t('map.markMode')}
        <button className="link" onClick={() => mark(false)}>{t('common.cancel')}</button>
      </div> : (today.error || !ready || !visible.length) && <span className="findings-empty float" role="status">
        {today.error || t(!ready ? 'common.loading' : local.length ? listed.length ? 'find.listOnly' : hiddenByLayer ? 'find.hidden' : 'find.emptyReview' : allDates ? 'history.emptyDiscoveries' : 'history.emptyToday')}
      </span>}
    </section>
    {panel && <aside className="findings-panel">
      <div className="findings-panel-head">
        <div className="caption">
          <Segments label={t('find.list')} items={sources} value={source} onChange={value => {
            if (source === value) return
            closeCard()
            setSource(value)
            setCategory('all')
            select(undefined)
            setTarget(undefined)
            mark(false)
          }}/>
        </div>
        <div className="findings-panel-controls">
          <Segments label={t('find.reviewStatus')} value={review} onChange={setReview}
            items={reviews.map(key => ({
              key, title: t(key === 'all' ? 'history.all' : 'find.' + key) + ' ' +
                (key === 'all' ? byKind.length : byKind.filter(item => status(item) === key).length),
            }))}/>
          <div className="finding-category-tabs" role="tablist" aria-label={t('find.category')}>
            {filterTabs.filter(tab => source !== 'farm' || tab !== 'manual').map(tab => <button key={tab} type="button" role="tab" aria-selected={category === tab}
              className={tab} onClick={() => selectCategory(tab)}>
              {tab !== 'all' && <DiscoveryIcon kind={tab} />}
              <span>{t(tab === 'all' ? 'history.all' : 'discovery.' + tab)}</span>
              <b>{count(tab, byReview)}</b>
            </button>)}
          </div>
        </div>
      </div>
      <div className="findings-panel-body">
        {!ready ? <small className="findings-panel-status">{t('common.loading')}</small> :
          listed.length ? <div className="finding-list" role="list">
            {listed.map(item => {
              const kind = markerType(item)
              const highlighted = selected === item.id
              const expanded = highlighted && details === item.id
              const title = item.encounter ? t(item.review ? 'find.reviewedAlert' : 'find.alert') : item.habitat?.label ? t(item.kind) + ' · ' + item.habitat.label : t(item.kind)
              return <div key={item.id} role="listitem"
                className={'finding-item' + (highlighted ? ' highlighted' : '') + (expanded ? ' expanded' : '')}
                ref={node => {
                  if (node) rowRefs.current.set(item.id, node)
                  else rowRefs.current.delete(item.id)
                }}>
                <div className="finding-row-bar">
                  <div className="finding-row">
                    {fromFarmShiny(item) ? <FarmDiscoveryIcon/> : <DiscoveryIcon kind={kind} />}
                    <div className="finding-row-text">
                      <button type="button" className="finding-toggle line" aria-expanded={expanded}
                        onClick={() => toggleRow(item)}>{title}</button>
                      {item.eggThief && <EggReceiptLink item={item} className="egg-source"/>}
                      <small className="line">{itemSubtitle(item, kind, relief, allDates)}</small>
                    </div>
                    <ChevronDown size={15} className="finding-row-chevron" />
                  </div>
                  {kind === 'manual' && <IconButton icon={Trash2} className="danger finding-row-delete"
                    label={t('map.deleteMark')} disabled={deleting.busy}
                    onClick={e => { e.stopPropagation(); removeManual(item) }} />}
                </div>
                {kind !== 'manual' && <ReviewButtons item={item}/>}
                {expanded && <div className="finding-item-body">
                  <DiscoveryDetail item={item}
                    center={() => { setTarget(undefined); focusItem(item) }}
                    locate={locate}
                    onDeleted={() => { select(undefined); setTarget(undefined) }} />
                </div>}
              </div>
            })}
          </div> :
          <Blank icon={MapPinned}
            title={t(hiddenByLayer ? 'find.hidden' : local.length ? 'find.emptyReview' : allDates ? 'history.emptyDiscoveries' : 'history.emptyToday')}
            text={!local.length && allDates ? t('history.emptyDiscoveriesInfo') : undefined} />}
      </div>
      <footer className="findings-footer panel-footer h-stack">
        <small className="fill">{ready && t('history.total', { n: listed.length })}</small>
        {source === 'patrol' && <button type="button" className="button compact danger"
          disabled={!desktop || active || deleting.busy} title={active ? t('settings.running') : t('find.clearPatrol')}
          onClick={previewClear}><Trash2 size={14}/>{t('find.clearPatrol')}</button>}
      </footer>
    </aside>}
    {clearPlan?.history && <Dialog key={String(confirmClear)} focusBody busy={deleting.busy}
      title={t(confirmClear ? 'find.clearFinal' : 'find.clearPatrol')} close={() => setClearPlan(undefined)} footer={<>
        <button className="button" disabled={deleting.busy} onClick={() => setClearPlan(undefined)}>{t('common.cancel')}</button>
        {confirmClear ? <button className="button danger" disabled={active || deleting.busy} onClick={clearPatrol}>
          {t('find.clearDelete')}</button> : <button className="button" disabled={active} onClick={() => setConfirmClear(true)}>
          {t('find.clearNext')}</button>}
      </>}>
      <p>{t('find.clearCounts', { runs: clearPlan.history.runs, discoveries: clearPlan.history.discoveries,
        samples: clearPlan.history.samples })}</p>
      <p className={confirmClear ? 'warning' : undefined}>{t(confirmClear ? 'find.clearWarning' : 'find.clearScope')}</p>
    </Dialog>}
    {position && <MarkDialog position={position} close={() => setPosition(undefined)} mapId={atlas.id} />}
  </div>
}

export default function DiscoveryMap() {
  const { home, discoveryTarget } = useWorkspace()
  const liveMap = useRunningMap()
  const [source, setSource] = useState(discoveryTarget.group ?? 'patrol')
  useEffect(() => { setSource(discoveryTarget.group ?? 'patrol') }, [discoveryTarget])
  const [id, setMap] = useState(() => discoveryTarget.mapId || liveMap || home?.atlas.id)
  useEffect(() => { if (discoveryTarget.mapId) setMap(discoveryTarget.mapId) }, [discoveryTarget])
  const atlas = home?.atlases?.find(a => a.id === id) ?? home?.atlas
  if (!atlas) return <Blank icon={MapPinned} title={t('map.empty')} text={t('map.browserHelp')} />
  return <TerrainMap atlas={atlas}><MapView key={atlas.id + '/' + atlas.revision} atlas={atlas} switchTo={setMap} source={source} setSource={setSource}/></TerrainMap>
}
