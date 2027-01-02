import { useEffect, useMemo, useState } from 'react'
import L from 'leaflet'
import 'leaflet/dist/leaflet.css'
import { Camera, CircleHelp, Eye, EyeOff, FolderInput, History, ListChecks, Package, Play, RefreshCw, Square } from 'lucide-react'
import { request, useChestProgress, useRunId, useRunningPlugin, useTaskActive } from '../bridge'
import { DragHandle } from '../DragHandle'
import { LiveProgress } from './PatrolPanel'
import type { Atlas, DailyChestMarker, DailyChestSegment, DailyChestsPlan, Job, Point } from '../model'
import { elapsed, mapName, t, time } from '../text'
import { Blank, IconButton, Loading, report, Switch, useAction } from '../ui'
import { emergencyStop, useWorkspace } from '../workspace'
import { latLng, mapPanes } from './Drawing'
import { plannedColor } from '../routeSketch'
import { replaceSlots } from './routeOrder'
import { TerrainMap } from './TerrainMap'
import { TaskMapControls, useTaskAtlas, useTaskMap } from './TaskMap'
import './canvas.css'
import './workspace.css'
import './patrol.css'
import './dailyChests.css'
import { chestMarkerState, chestRecords } from './chestRecords'
import { useChestViews } from './ChestViews'

const keyOf = (s: DailyChestSegment) => JSON.stringify([s.mapId, s.id])
const statusKey = { pending: 'patrol.pending', done: 'patrol.success', failed: 'patrol.failure' }

const chestSvg = '<svg viewBox="0 0 20 20" width="18" height="18" aria-hidden="true">' +
  '<rect x="2.5" y="5.5" width="15" height="11" rx="2.5" class="dc-chest-box"/>' +
  '<path d="M2.5 9.8h15" class="dc-chest-band"/>' +
  '<rect x="8.3" y="8" width="3.4" height="3.8" rx="1" class="dc-chest-lock"/>' +
  '</svg>'

function chestIcon(chest: DailyChestMarker, highlight: boolean, photos: boolean) {
  return L.divIcon({
    className: 'dc-chest ' + chestMarkerState(chest) + (highlight ? ' focus' : '') + (photos ? ' dc-review' : ''),
    html: chestSvg, iconSize: [18, 18], iconAnchor: [9, 9],
  })
}

function takeoffIcon(highlight: boolean) {
  return L.divIcon({
    className: 'dc-takeoff' + (highlight ? ' focus' : ''),
    html: '<span />', iconSize: [10, 10], iconAnchor: [5, 5],
  })
}

function ChestMap({ atlas, lines, focus, request, recordId, changeMap, show, hide }: {
  request?: Point[]; atlas?: Atlas; lines: DailyChestSegment[]; focus: string; recordId?: string; changeMap: (id: string) => void
  show: ReturnType<typeof useChestViews>['show']; hide: () => void
}) {
  const view = useTaskMap(atlas, 'chest')
  const { map, box, prefs: { layers } } = view
  const target = lines.find(s => keyOf(s) === focus) ?? lines[0]
  useEffect(() => {
    if (!map) return
    map.boxZoom.disable()
    map.keyboard.disable()
    map.touchZoom.disable()
    const group = L.layerGroup().addTo(map)
    const ordered = [...lines].sort((a, b) => Number(keyOf(a) === focus) - Number(keyOf(b) === focus))
    for (const segment of ordered) {
      const highlight = keyOf(segment) === focus
      const coordsList = segment.points.map(latLng)
      const pane = highlight ? mapPanes.highlight : mapPanes.route
      if (layers.path && coordsList.length > 1) {
        L.polyline(coordsList, {
          pane, interactive: false, color: '#0d2233',
          weight: highlight ? 7 : 5.5, opacity: highlight ? .48 : .32,
          lineCap: 'round', lineJoin: 'round',
        }).addTo(group)
        L.polyline(coordsList, {
          pane, interactive: false, color: highlight ? '#ffffff' : plannedColor,
          weight: highlight ? 4.5 : 3.2, opacity: highlight ? 1 : .92,
          lineCap: 'round', lineJoin: 'round',
        }).addTo(group)
      }
      if (layers.points && coordsList.length > 0)
        L.marker(coordsList[0], { pane, icon: takeoffIcon(highlight), interactive: false }).addTo(group)
      if (layers.points) for (let i = 1; i < coordsList.length; i++) {
        L.circleMarker(coordsList[i], {
          pane, radius: highlight ? 3.8 : 3.2, interactive: false,
          color: '#ffffff', weight: 1.4, opacity: highlight ? 1 : .9,
          fillColor: plannedColor, fillOpacity: 1,
        }).addTo(group)
      }
      if (layers.chests) for (const chest of segment.chests ?? []) {
        const photos = !!chest.record?.views?.length
        const marker = L.marker(latLng(chest), {
          pane: highlight ? mapPanes.track : mapPanes.highlight,
          icon: chestIcon(chest, recordId ? recordId === chest.id : highlight, photos),
          interactive: photos, keyboard: photos,
          zIndexOffset: recordId === chest.id ? 1000 : 0,
        }).addTo(group)
        if (photos) {
          marker.getElement()?.setAttribute('aria-label', t('dailyChests.viewMarker', { id: chest.id }))
          marker.on('mouseover', () => show(chest, marker.getElement()))
          marker.on('mouseout', hide)
          marker.on('click', () => show(chest, marker.getElement(), true))
          marker.on('keypress', e => {
            if (e.originalEvent.key === 'Enter' || e.originalEvent.key === ' ') show(chest, marker.getElement(), true)
          })
        }
      }
    }
    return () => { group.remove() }
  }, [map, lines, focus, layers, recordId, show, hide])
  return <div className="canvas">
    <div ref={box} className="map-surface" aria-label={t('map.title')} />
    <TaskMapControls view={view} changeMap={changeMap} points={target?.points.length ? target.points :
      lines.flatMap(line => line.chests).filter(chest => !recordId || chest.id === recordId)} request={request}/>
  </div>
}

type Draft = { checked: string[]; hidden: string[]; order: string[]; resume: boolean }
const storage = 'dailyChests.selection.v1'
function readDraft(): Draft {
  try {
    const draft = JSON.parse(localStorage.getItem(storage) || 'null')
    if (draft && typeof draft.resume === 'boolean' && [draft.checked, draft.hidden, draft.order]
      .every(ids => Array.isArray(ids) && ids.every(id => typeof id === 'string'))) return draft
  } catch { /* Use session defaults. */ }
  return { checked: [], hidden: [], order: [], resume: true }
}

export default function DailyChestsWorkspace() {
  const { home, enqueue, go, start, starting, saveSettings, savingSettings } = useWorkspace()
  const active = useTaskActive()
  const running = useRunningPlugin() === 'daily-chests'
  const runId = useRunId()
  const { busy, run } = useAction()
  const { atlas, changeMap: switchAtlas, switchingMap } = useTaskAtlas()
  const atlases = home?.atlases ?? []
  const [plans, setPlans] = useState<DailyChestsPlan[]>([])
  const [revision, refresh] = useState(0)
  const [loading, setLoading] = useState(true)
  const [draft, setDraft] = useState(readDraft)
  const [only, filter] = useState(false)
  const [history, setHistory] = useState(false)
  const progress = useChestProgress(true)
  const [recordId, setRecordId] = useState('')
  const [hovered, hover] = useState('')
  const [focused, focus] = useState('')
  const [jump, setJump] = useState<Point[]>()
  function changeMap(id: string) {
    switchAtlas(id, () => {
      setJump(undefined)
      setRecordId('')
      filter(false)
      hover('')
      focus('')
    })
  }
  useEffect(() => {
    try { localStorage.setItem(storage, JSON.stringify(draft)) } catch { /* Session only. */ }
  }, [draft])
  useEffect(() => {
    if (!home) { setLoading(false); return }
    let live = true
    setLoading(true)
    const maps = home.atlases?.length ? home.atlases : [home.atlas]
    void Promise.all(maps.map(a => request('dailyChestsPlan', { mapId: a.id })))
      .then(data => { if (live) setPlans(data) }, err => { if (live) report(err) })
      .finally(() => { if (live) setLoading(false) })
    return () => { live = false }
  }, [home?.atlases, home?.atlas, revision, runId, active, progress])
  useEffect(() => {
    const cycle = plans[0]?.cycleDate
    if (!cycle) return
    const until = Date.parse(cycle + 'T04:00:00+08:00') + 86400000 - Date.now()
    const timer = window.setTimeout(() => refresh(n => n + 1), Math.max(1000, until + 250))
    return () => clearTimeout(timer)
  }, [plans])

  const current = plans.find(p => p.mapId === atlas?.id)
  const records = useMemo(() => chestRecords(current?.segments ?? []), [current])
  const photos = useChestViews(records.rows)
  const record = history ? records.rows.find(row => row.chest.id === recordId) : undefined
  const rows = useMemo(() => {
    const priority = new Map(draft.order.map((id, i) => [id, i]))
    return [...(current?.segments ?? [])].sort((a, b) =>
      (priority.get(keyOf(a)) ?? Infinity) - (priority.get(keyOf(b)) ?? Infinity))
  }, [current, draft.order])
  const byId = new Map(plans.flatMap(p => p.segments).map(s => [keyOf(s), s]))
  const checked = [...new Set(draft.checked)].filter(id => byId.has(id))
  const selected = checked.map(id => byId.get(id)!)
  const local = rows.filter(s => checked.includes(keyOf(s)))
  const visible = only ? local : rows
  const chosen = visible.find(s => keyOf(s) === focused) ?? local[0] ?? visible[0]
  const preview = record?.segment ?? visible.find(s => keyOf(s) === hovered) ?? chosen
  const lines = useMemo(() => rows.filter(s => (s === preview || s === chosen || draft.checked.includes(keyOf(s)))
    && !draft.hidden.includes(keyOf(s))), [rows, draft.checked, draft.hidden, preview, chosen])
  const locked = active || busy || starting || loading || switchingMap
  const disabled = locked || !selected.length || selected.length > 256
  function toggle(ids: string[], add: boolean) {
    setDraft({ ...draft, checked: add ? [...new Set([...checked, ...ids])] : checked.filter(id => !ids.includes(id)) })
  }
  function move(from: number, to: number) {
    const reordered = visible.map(keyOf)
    reordered.splice(to, 0, ...reordered.splice(from, 1))
    const order = replaceSlots(rows.map(keyOf), reordered)
    setDraft({ ...draft, order: [...draft.order.filter(id => !order.includes(id)), ...order],
      checked: replaceSlots(checked, order.filter(id => checked.includes(id))) })
    hover('')
  }
  function jobs(items: DailyChestSegment[]): Job[] {
    return items.map(s => ({ plugin: 'daily-chests', category: s.mapId, routeId: s.id, rounds: 1, resume: draft.resume }))
  }
  const all = !!rows.length && local.length === rows.length
  return <TerrainMap atlas={atlas}><div className="map-workspace patrol-view daily-chests-workspace">
    <ChestMap key={atlas?.id + '/' + atlas?.revision} atlas={atlas} lines={history ? records.segments : lines}
      focus={history ? record ? keyOf(record.segment) : '' : preview ? keyOf(preview) : focused}
      recordId={record?.chest.id} request={jump} changeMap={changeMap} show={photos.show} hide={photos.hide} />
    {photos.preview}
    <aside className="inspector patrol-panel">
      <div className="patrol-top">
        <div className="caption">
          <h2>{t('task.dailyChests')}</h2>
          <Switch label={t('dailyChests.captureViews')}
            checked={home?.settings.dailyChestsCaptureViews ?? true}
            disabled={locked || savingSettings || !home}
            onChange={dailyChestsCaptureViews => {
              if (home) void run(() => saveSettings({ ...home.settings, dailyChestsCaptureViews }))
            }} />
        </div>
        <div className="segments patrol-maps" aria-label={t('atlas.title')}>
          {atlases.map(a => <button key={a.id} aria-pressed={a.id === atlas?.id} disabled={switchingMap || starting}
            onClick={() => changeMap(a.id)}>
            {mapName(a.id)}{!history && <b>{selected.filter(s => s.mapId === a.id).length}</b>}
          </button>)}
        </div>
        <div className="segments">
          <button aria-pressed={!history} onClick={() => { setHistory(false); setRecordId(''); setJump(undefined) }}>
            <ListChecks size={15}/>{t('dailyChests.plan')}</button>
          <button aria-pressed={history} onClick={() => { setHistory(true); hover(''); refresh(n => n + 1) }}>
            <History size={15}/>{t('dailyChests.records')}</button>
        </div>
        {running && !history && <LiveProgress/>}
        {history ? <div className="patrol-selection">
          <span className="fill">{t('dailyChests.summary', {
            opened: records.opened, unopened: records.unopened, empty: records.empty
          })}</span>
          <IconButton icon={RefreshCw} label={t('common.refresh')} disabled={loading} onClick={() => refresh(n => n + 1)} />
        </div> : <div className="patrol-selection">
          <label className="check"><input type="checkbox" checked={all} disabled={locked || !rows.length}
            ref={el => { if (el) el.indeterminate = !all && local.length > 0 }}
            onChange={e => toggle(rows.map(keyOf), e.currentTarget.checked)} />
            {t('common.selectAll')} · {rows.length}
          </label>
          <button type="button" className="link" aria-pressed={only} onClick={() => filter(!only)}>
            {t(only ? 'patrol.showAll' : 'patrol.onlyChecked')}
          </button>
          <span className="fill" />
          <span className="state-info" tabIndex={0} title={t('patrol.legend')} aria-label={t('patrol.legend')}>
            <CircleHelp size={14}/>{t('patrol.today')}
          </span>
          <IconButton icon={RefreshCw} label={t('common.refresh')} disabled={loading} onClick={() => refresh(n => n + 1)} />
        </div>}
      </div>
      {history ? <div key="history" className="route-list panel-scroll" aria-label={t('dailyChests.records')}>
        {!records.rows.length ? loading ? <Loading/> : <Blank icon={Package} title={t('dailyChests.noRecords')}/> :
          records.rows.map(({ segment, chest, index, entry, unopened }) =>
            <button key={chest.id} className={'route-card chest-record' + (chest.id === recordId ? ' current checked' : '')}
              onClick={() => { setRecordId(chest.id); setJump([chest]) }}>
              {entry.views?.length ? <Camera size={17} aria-label={t('dailyChests.viewTitle')}
                onMouseEnter={e => photos.show(chest, e.currentTarget)} onMouseLeave={photos.hide}
                onClick={e => { e.stopPropagation(); photos.show(chest, e.currentTarget, true) }}/> : <Package size={17}/>}
              <span className="route-brief">
                <strong className="line" title={segment.title}>{segment.title}</strong>
                <small>{t('dailyChests.number', { n: index + 1 })} · {time(entry.recordedAtUtc)} · {elapsed(entry.elapsedSeconds * 1000)}
                  {entry.attempts > 1 && ' · ' + t('dailyChests.entries', { n: entry.attempts })}</small>
              </span>
              <span className={'chest-outcome ' + (unopened ? 'unopened' : entry.status)}>
                {unopened ? t('dailyChests.unopened') : t('dailyChests.record.' + entry.status)}
              </span>
            </button>)}
      </div> : <div key="plan" data-sort-list className="route-list panel-scroll" aria-label={t('task.dailyChests')}>
        {!current && loading ? <Loading /> : !visible.length ?
          <Blank icon={Package} title={t(current?.configured && rows.length ? 'patrol.none' : 'dailyChests.empty')} /> :
          visible.map((s, index) => {
            const id = keyOf(s), order = checked.indexOf(id), hidden = draft.hidden.includes(id)
            const state = t(statusKey[s.status])
            return <div key={id} data-sort-row={index}
              className={'route-card' + (order >= 0 ? ' checked' : '') + (id === (hovered || focused) ? ' current' : '')}
              onPointerEnter={e => { if (!e.buttons && e.pointerType !== 'touch') hover(id) }}
              onPointerLeave={() => hover('')} onPointerCancel={() => hover('')}>
              <div className="route-check">
                <input type="checkbox" checked={order >= 0} aria-label={s.title} disabled={locked}
                  onChange={e => toggle([id], e.currentTarget.checked)} />
                <i role="img" className={'route-state ' + s.status} title={state} aria-label={state} />
              </div>
              <div className="route-brief">
                <div className="route-title">
                  <button type="button" className="line fill" title={s.title} onClick={() => {
                    focus(id)
                    setJump([...s.points])
                    if (hidden) setDraft({ ...draft, hidden: draft.hidden.filter(k => k !== id) })
                  }}>{s.title}</button>
                  <div className="route-tools">
                    <IconButton icon={FolderInput} label={t('wf.append')} onClick={() => enqueue(jobs([s]))} />
                    <IconButton icon={hidden ? Eye : EyeOff} label={t(hidden ? 'patrol.show' : 'patrol.hide')}
                      onClick={() => setDraft({ ...draft, hidden: hidden ? draft.hidden.filter(k => k !== id) : [...draft.hidden, id] })} />
                  </div>
                </div>
                <div className="route-description">
                  <span>{t('dailyChests.counts', { chests: s.chestCount, points: s.waypointCount })}</span>
                  {order >= 0 && <b title={t('dailyChests.order')}>#{order + 1}</b>}
                </div>
              </div>
              <DragHandle index={index} count={visible.length} label={s.title} disabled={locked} onMove={move} />
            </div>
          })}
      </div>}
      {(!history || running) && <div className="patrol-footer">
        {!history && preview && <div className="route-preview"><span className="line" title={preview.title}>{preview.title}</span>
          <span>· {t('dailyChests.preview', { distance: (preview.distanceMeters / 1000).toFixed(2) })}</span></div>}
        <div className="job-buttons h-stack">
          {running ? <button className="button stop fill" onClick={emergencyStop}><Square size={13} fill="currentColor"/>{t('task.stop')}</button>
            : <button className="button primary fill" disabled={disabled} onClick={() => run(() => start(jobs(selected)))}>
              <Play size={14} fill="currentColor"/>{t('dailyChests.start')}</button>}
          {!history && <><button className="button" disabled={disabled} onClick={() => { if (enqueue(jobs(selected))) go('workflow') }}>{t('wf.append')}</button>
          <Switch label={t('task.resume')} checked={draft.resume} disabled={locked}
            onChange={resume => setDraft({ ...draft, resume })} /></>}
        </div>
      </div>}
    </aside>
  </div></TerrainMap>
}
