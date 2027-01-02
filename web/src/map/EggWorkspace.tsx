import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import L from 'leaflet'
import 'leaflet/dist/leaflet.css'
import { Egg, History, ListChecks, Play, SkipForward, Square } from 'lucide-react'
import { request, useDiscoveryRevision, useSnapshot, useTaskActive } from '../bridge'
import type { Atlas, EggPhoto, EggPreview, Job, Point } from '../model'
import { mapName, t } from '../text'
import { Blank, Dialog, report, useAction } from '../ui'
import { emergencyStop, useWorkspace } from '../workspace'
import { latLng, mapPanes, planStroke } from './Drawing'
import { plannedColor } from '../routeSketch'
import { TerrainMap } from './TerrainMap'
import { TaskMapControls, useTaskAtlas, useTaskMap } from './TaskMap'
import { KiboSites, useKibo, useSiteVisits } from './KiboCatalog'
import { eggMarkers } from './mapLayers'
import './canvas.css'
import './workspace.css'
import './patrol.css'
import './eggs.css'

function EggMap({ atlas, data, current, focus, hovered, toggle, showRecord, jump, changeMap, running }: {
  changeMap: (id: string) => void; running: boolean
  hovered?: string
  jump?: { mapId?: string; points: Point[] }
  atlas?: Atlas; data?: EggPreview; current?: string; focus: string; toggle: (id: string) => void; showRecord: (id: string) => void
}) {
  const view = useTaskMap(atlas, 'egg')
  const { map, box, prefs: { layers } } = view
  const { sites, mapId } = useKibo(layers.eggSites ? atlas?.id : undefined)
  const { visited, observed } = useSiteVisits(mapId, layers.scanRings)
  const reveal = layers.nests ? '' : focus
  const markers = useMemo(() => eggMarkers(data, layers.nests, layers.taken, reveal), [data, layers.nests, layers.taken, reveal])
  const fixed = useMemo(() => ({
    visible: sites.filter(site => site.kind === 'egg' && !markers.covered.has(site.id)),
    chosen: new Set<string>(),
  }), [sites, markers])
  const pinned = view.card?.item
  useEffect(() => {
    if (pinned?.kind === 'egg' && !fixed.visible.some(site => site.id === pinned.id)) view.close()
  }, [pinned, fixed])
  const target = data?.sites.find(site => site.id === (focus || current)) ?? data?.taken.find(site => site.id === focus)
  const points = target ? [target.at] : data?.stops.flatMap(stop => stop.path) ?? []
  useEffect(() => {
    if (!map || !data || !layers.path) return
    const group = L.layerGroup().addTo(map)
    for (const stop of data.stops) {
      if (!stop.path.length) continue
      L.polyline(stop.path.map(latLng), planStroke('air', false)).addTo(group)
      if (stop.walk) L.polyline(stop.walk.map(latLng), planStroke('ground', false)).addTo(group)
      L.circleMarker(latLng(stop.path[0]), { pane: mapPanes.route, color: '#fff', weight: 1.4,
        radius: 3.5, fillOpacity: 1, fillColor: plannedColor, interactive: false }).addTo(group)
    }
    return () => { group.remove() }
  }, [map, data, layers.path])
  useEffect(() => {
    if (!map || !layers.path || !hovered) return
    const stop = data?.stops.find(s => s.id === hovered)
    if (!stop?.path.length) return
    const line = L.polyline((stop.walk ? [...stop.path, ...stop.walk] : stop.path).map(latLng), planStroke('air', true)).addTo(map)
    return () => { line.remove() }
  }, [map, data, layers.path, hovered])
  useEffect(() => {
    if (!map || !data) return
    const group = L.layerGroup().addTo(map)
    for (const site of markers.receipts) {
      const icon = L.divIcon({ className: 'taken-egg' + (site.id === focus ? ' focused' : ''),
        iconSize: [20, 24], iconAnchor: [10, 12] })
      const title = t(site.manual ? 'find.caught' : 'find.eggThief') + ' · ' + site.id.split(':').at(-1)
      const marker = L.marker(latLng(site.at), { icon, title, autoPanOnFocus: false, keyboard: !site.manual }).addTo(group)
      if (!site.manual) marker.on('click', () => showRecord(site.id))
    }
    for (const site of markers.targets) {
      const number = markers.order.get(site.id)
      const hot = site.id === current || site.id === focus
      const icon = L.divIcon({ className: 'egg-pin' + (site.suspect ? ' suspect' : '') +
        (number ? ' selected' : '') + (hot ? ' hot' : ''), html: number ? String(number) : '',
        iconSize: [19, 22], iconAnchor: [9, 11] })
      const label = document.createElement('span')
      label.textContent = site.name + ' · ' + site.id.split(':').at(-1)
      L.marker(latLng(site.at), { icon, zIndexOffset: hot ? 900 : 0 })
        .bindTooltip(label, { direction: 'top', offset: [0, -10] })
        .on('click', () => toggle(site.id)).addTo(group)
    }
    return () => { group.remove() }
  }, [map, data, focus, current, toggle, showRecord, markers])
  return <div className="canvas">
    <div ref={box} className="map-surface" aria-label={t('map.title')} />
    {map && layers.eggSites && <KiboSites map={map} data={{ ...fixed, visited, observed }} events={view.events} pane={mapPanes.features}
      selected={pinned?.kind === 'egg' && !view.menu ? String(pinned.id) : undefined}/>}
    <TaskMapControls view={view} changeMap={changeMap} mapLocked={running} points={points} visited={visited}
      request={jump?.mapId === atlas?.id ? jump?.points : undefined}/>
  </div>
}

type Draft = { key: string; day: string; targets?: string[] }

function draftKey(plan: EggPreview) {
  return ['egg.selection.v2', plan.profile, plan.mapId].join('.')
}

function initialTargets(key: string, day: string): string[] | undefined {
  try {
    const saved = JSON.parse(localStorage.getItem(key) || 'null')
    if (saved?.day < day) localStorage.removeItem(key)
    if (saved?.day === day && Array.isArray(saved.targets) && saved.targets.length <= 128 &&
      saved.targets.every((i: unknown) => typeof i === 'string')) return saved.targets
  } catch { /* Start with confirmed sightings. */ }
}

function useEggPhotos(records: EggPreview['history'], open: boolean, refresh: () => void) {
  const [photos, setPhotos] = useState<Record<string, EggPhoto>>({})
  const files = open ? [...new Set(records.flatMap(({ result }) => result.evidence ? [result.evidence] : []))].join('|') : ''
  useEffect(() => {
    if (!files) { setPhotos({}); return }
    // Only the current read skips missing files. Reopening history will check them again.
    const names = files.split('|').filter(name => !photos[name])
    if (!names.length) return
    let live = true
    let timer: number | undefined
    async function read() {
      for (let i = 0; i < names.length; i += 16) {
        const items = await request('eggPhotos', { names: names.slice(i, i + 16) })
        if (!live) return
        setPhotos(old => ({ ...old, ...items }))
      }
      // Reading old photos may queue a name update on the writer.
      timer = window.setTimeout(refresh, 750)
    }
    void read().catch(e => { if (live) report(e) })
    return () => { live = false; clearTimeout(timer) }
  }, [files, refresh])
  return photos
}

export default function EggWorkspace() {
  const { home } = useWorkspace()
  return <EggView key={home?.settings.gameLocale} />
}

function EggView() {
  const { home, enqueue, go, start, starting, eggTarget, setEggTarget } = useWorkspace()
  const active = useTaskActive()
  const state = useSnapshot()
  const running = active && state?.plugin === 'egg'
  const current = running ? state.activeLine : undefined
  const revision = useDiscoveryRevision()
  const { run, busy } = useAction()
  const { atlas, previewMap, changeMap: switchAtlas, switchingMap } = useTaskAtlas(
    eggTarget?.mapId ?? (running ? state.mapId : undefined))
  const locked = active || busy || starting || switchingMap
  const [data, setData] = useState<EggPreview>()
  const [history, setHistory] = useState(!!eggTarget)
  const [focus, setFocus] = useState(eggTarget?.nestId ?? '')
  const [jump, setJump] = useState<{ mapId?: string; points: Point[]; id: string }>()
  const highlighted = useRef<HTMLDivElement>(null)
  const showRecord = useCallback((key: string) => {
    setEggTarget(undefined)
    setHistory(true)
    setFocus(key)
    requestAnimationFrame(() => highlighted.current?.scrollIntoView({ block: 'center' }))
  }, [setEggTarget])
  const [image, setImage] = useState('')
  const id = atlas?.id
  const visible = data?.mapId === id ? data : undefined
  const day = visible?.day
  const key = visible && draftKey(visible)
  const [draft, setDraft] = useState<Draft>()
  const select = useCallback((values?: string[]) => {
    if (!key || !day) return
    setDraft({ key, day, targets: values })
    try {
      if (values) localStorage.setItem(key, JSON.stringify({ day, targets: values }))
      else localStorage.removeItem(key)
    } catch { /* Keep the in-memory selection. */ }
  }, [key, day])
  const [loading, setLoading] = useState(true)
  const [cycle, setCycle] = useState(0)
  const refresh = useCallback(() => setCycle(i => i + 1), [])
  const completed = running ? state.completedActions : undefined
  const eggRun = state?.plugin === 'egg' ? state.runId : undefined
  const resetMap = useCallback(() => {
    setEggTarget(undefined)
    setJump(undefined)
    setDraft(undefined)
    setFocus('')
  }, [setEggTarget])
  function changeMap(next: string) {
    if (next !== id) switchAtlas(next, resetMap)
  }
  useEffect(() => {
    if (!eggTarget && running && state.mapId && state.mapId !== id) {
      previewMap(state.mapId)
      resetMap()
    }
  }, [running, state?.mapId, id, previewMap, resetMap, eggTarget])
  useEffect(() => {
    if (!id) return
    let live = true
    setLoading(true)
    void request('eggPlan', { mapId: id, targets: draft?.targets, nestId: eggTarget?.nestId, takenAt: eggTarget?.takenAt }).then(plan => {
      if (!live) return
      const key = draftKey(plan)
      // Never expose a plan computed with another profile's or business day's selection.
      if (draft?.key !== key || draft.day !== plan.day) {
        const targets = initialTargets(key, plan.day)
        if (targets || draft?.targets) {
          setData(undefined)
          setDraft({ key, day: plan.day, targets })
          return
        }
      }
      setData(plan)
      setLoading(false)
    }, e => { if (live) { setData(undefined); setLoading(false); report(e) } })
    return () => { live = false }
  }, [id, draft, revision, current, completed, active, eggRun, cycle, history, eggTarget])
  useEffect(() => {
    // The final progress tick can precede the async photo or ledger write.
    if (!visible?.saving) return
    const timer = window.setTimeout(refresh, 750)
    return () => clearTimeout(timer)
  }, [visible, refresh])
  useEffect(() => {
    if (!day) return
    try {
      // v1 omitted the profile. Only prune expired entries; never import them.
      for (const old of Object.keys(localStorage)) {
        const match = /^egg\.selection\.v1\.(\d{4}-\d{2}-\d{2})\.(sprout-valley|felis)$/.exec(old)
        if (match && match[1] < day) localStorage.removeItem(old)
      }
    } catch { /* Storage is optional. */ }
    const timer = window.setTimeout(() => { setDraft(undefined); if (!eggTarget) setFocus(''); refresh() },
      Math.max(1000, Date.parse(day + 'T04:00:00+08:00') + 86400250 - Date.now()))
    return () => clearTimeout(timer)
  }, [day, refresh, eggTarget])
  const selected = useMemo(() => visible?.stops.map(s => s.id) ?? [], [visible])
  const toggle = useCallback((key: string) => {
    if (locked || loading) return
    select(selected.includes(key) ? selected.filter(v => v !== key) : [...selected, key])
  }, [locked, loading, selected, select])
  const sites = visible?.sites ?? []
  const records = visible?.history ?? []
  const focusedRecord = history && focus ? records.find(({ result, today }) =>
    (eggTarget ? result.time === eggTarget.takenAt : today) && result.id === focus && result.reason === 'egg.taken')?.result : undefined
  const linkedTime = focusedRecord?.time
  useEffect(() => {
    if (linkedTime) highlighted.current?.scrollIntoView({ block: 'center' })
  }, [linkedTime, focus])
  const photos = useEggPhotos(records, history, refresh)
  const retry = visible?.retryIds ?? []
  const failed = new Set(retry)
  const seconds = Math.round(visible?.stops.reduce((sum, s) => sum + s.seconds, 0) ?? 0)
  const jobs: Job[] = [{ plugin: 'egg', category: id ?? '', targets: selected,
    rescan: sites.some(s => s.suspect && selected.includes(s.id)), routeId: '', rounds: 1, resume: false }]
  const disabled = locked || loading || !selected.length
  return <TerrainMap atlas={atlas}><div className="map-workspace patrol-view egg-workspace">
    <EggMap key={id} atlas={atlas} changeMap={changeMap} running={running}
      data={visible} current={current} jump={jump} hovered={history ? undefined : focus}
      focus={focus || (jump?.mapId === id ? jump?.id : undefined) || ''} toggle={toggle} showRecord={showRecord}/>
    <aside className="inspector patrol-panel">
      <div className="patrol-top">
        <div className="caption"><h2>{t('task.egg')}</h2>
          <span className="egg-meta">{t('egg.count', { n: visible?.todayCount ?? 0 })}</span>
        </div>
        {visible?.unsaved && <div className="warning" role="alert">{t('egg.unsaved')}</div>}
        <div className="segments patrol-maps">
          {home?.atlases.map(a => <button key={a.id} aria-pressed={a.id === id} disabled={running || switchingMap || starting}
            onClick={() => changeMap(a.id)}>{mapName(a.id)}</button>)}
        </div>
        <div className="segments">
          <button aria-pressed={!history} onClick={() => { setEggTarget(undefined); setHistory(false); setFocus('') }}><ListChecks size={15}/>{t('egg.plan')}</button>
          <button aria-pressed={history} onClick={() => setHistory(true)}><History size={15}/>{t('egg.history')}</button>
        </div>
        {!history && <div className="patrol-selection">
          <label className="check"><input type="checkbox" checked={!!sites.length && sites.length === selected.length}
            disabled={locked || loading || !sites.length}
            ref={el => { if (el) el.indeterminate = selected.length > 0 && selected.length < sites.length }}
            onChange={e => select(e.target.checked ? sites.map(s => s.id) : [])}/>{t('common.selectAll')}</label>
          <button className="link" disabled={locked || loading} onClick={() => select(undefined)}>{t('egg.confirmed')}</button>
          <span className="fill"/>
          {!!retry.length && <button className="link" disabled={locked || loading} onClick={() => select(retry)}>
            {t('egg.retryCount', { n: retry.length })}</button>}
        </div>}
      </div>
      <div className="route-list panel-scroll">
        {eggTarget && !loading && visible && !focusedRecord && <div className="warning">{t('egg.missingReceipt')}</div>}
        {!(history ? records : sites).length && !loading &&
          <Blank icon={Egg} title={t(history ? 'egg.noHistory' : 'egg.empty')}/>}
        {history ? records.map(({ result: r, today }) => {
          const photo = r.evidence ? photos[r.evidence] : undefined
          const name = r.eggName || photo?.eggName || (r.reason === 'egg.taken' ? t('egg.unnamed') : r.name)
          const stamp = new Date(r.time)
          const matched = r === focusedRecord
          return <div key={r.time + r.id} ref={matched ? highlighted : undefined}
            className={'route-card egg-record' + (matched ? ' current checked' : '')}>
            {r.evidence && photo ? <button className="egg-thumb" title={t('egg.photo')} aria-label={t('egg.photo') + ' · ' + name}
              onClick={() => void request('eggEvidence', { name: r.evidence! }).then(setImage, report)}>
              {photo.image ? <img src={photo.image} alt={name} loading="lazy"/> : <Egg size={20}/>}
            </button> : <span className="egg-thumb"><Egg size={20}/></span>}
            <div className="route-brief"><strong className="line" title={name}>{name}</strong>
              <small>{r.id.split(':').at(-1)} · {today ? stamp.toLocaleTimeString() : stamp.toLocaleString()}</small>
              <small>{t('egg.attempts', { n: r.attempts })}{r.interactions != null && ' · ' + t('egg.interactions', { n: r.interactions })}</small>
              {r.attemptId != null && <small>{t('history.attemptId', { id: r.attemptId })}</small>}
            </div>
            <span className={'egg-result' + (r.reason === 'egg.taken' ? ' taken' : '')}>{t(r.reason)}</span>
          </div>
        }) : sites.map(site => {
            const index = selected.indexOf(site.id)
            const stop = visible?.stops[index]
            const title = site.name + ' · ' + site.id.split(':').at(-1)
            const summary = [site.suspect && t('egg.uncertain'), failed.has(site.id) && t('egg.failed'),
              stop && t(stop.connect ? 'egg.connection' : 'egg.tp'), stop?.sideEntry && t('egg.side'),
              stop?.narrow && t('egg.precise'), Math.round(site.z) + ' m'].filter(Boolean).join(' · ')
            return <div key={site.id} className={'route-card' + (index >= 0 ? ' checked' : '') +
              (site.id === current || site.id === focus ? ' current' : '')}
              onPointerEnter={e => { if (!e.buttons && e.pointerType !== 'touch') setFocus(site.id) }}
              onPointerLeave={() => setFocus('')} onPointerCancel={() => setFocus('')}>
              <div className="route-check">
                <input type="checkbox" disabled={locked || loading} aria-label={title} checked={index >= 0} onChange={() => toggle(site.id)}/>
              </div>
              <div className="route-brief">
                <div className="route-title">
                  <button className="line fill" title={title} onClick={() => setJump({ mapId: id, id: site.id, points: [site.at] })}>
                    {title}</button>
                </div>
                <div className="route-description">
                  <span className="line" title={summary}>{summary}</span>
                  {index >= 0 && <b>#{index + 1}</b>}
                </div>
              </div>
            </div>
          })}
      </div>
      <div className="patrol-footer">
        <div className="egg-meta">{running ? t(state.status) : t('egg.estimate', { n: selected.length, m: Math.floor(seconds / 60), s: seconds % 60 })}</div>
        <div className="job-buttons h-stack">
          {running ? <>
            <button className="button stop fill" onClick={emergencyStop}><Square size={13}/>{t('task.stop')}</button>
            <button className="button" disabled={!current || state.state !== 'running'} onClick={() =>
              void request('eggSkip', { runId: state.runId, id: current! }).catch(report)}>
              <SkipForward size={14}/>{t('egg.skip')}</button></> : <>
            <button className="button primary fill" disabled={disabled} onClick={() => run(() => start(jobs))}>
              <Play size={14} fill="currentColor"/>{t('egg.start')}</button>
            <button className="button" disabled={disabled} onClick={() => { if (enqueue(jobs)) go('workflow') }}>
              {t('wf.append')}</button></>}
        </div>
      </div>
    </aside>
    {image && <Dialog footer={null} title={t('egg.photo')} close={() => setImage('')}><img className="egg-proof" src={image} alt={t('egg.photo')}/></Dialog>}
  </div></TerrainMap>
}
