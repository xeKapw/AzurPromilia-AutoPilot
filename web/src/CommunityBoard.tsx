import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { History, Play, ShieldCheck, Square, Route } from 'lucide-react'
import { request, useActive, useSnapshot } from './bridge'
import { emergencyStop, useWorkspace } from './workspace'
import { mapName, t } from './text'
import { report } from './ui'
import { defaultRouteUi, routeMaps, routeEntry, chestAttempts, validChestLines } from './communityModel'
import { ChestHistory } from './ChestHistory'
import type { CommunityPanel, CommunityRow, Outcome, RoutePoint } from './communityModel'
import type { Point } from './model'
import { PluginScreen } from './PluginScreen'
import type { ScreenRow } from './communityModel'
import { TerrainMap } from './map/TerrainMap'
import { CommunityRouteMap } from './CommunityRouteMap'
import './communityBoard.css'

export default function CommunityBoard() {
  const { board } = useWorkspace()
  return board && <RouteBoard key={board.row.item.digest} {...board} />
}

function RouteBoard({ row, panel }: { row: CommunityRow; panel: CommunityPanel }) {
  const { start, starting, home, openBoard, selectMap, switchingMap } = useWorkspace()
  const live = useSnapshot()
  const active = useActive()
  const board = live?.communityRun?.digest === row.item.digest && live.plugin === 'daily-chests' ? live.communityRun : null
  const entries = Object.entries(panel.program.actions).flatMap(([id, a]) => {
    const node = a.nodes[a.entry]
    return node.op === 'task.chests' ? [{ ...node, id }] : []
  }).sort((a, b) => b.limit - a.limit)
  const ui = panel.program.routine?.ui ?? defaultRouteUi
  const maps = routeMaps(entries, ui.mapOrder)
  const selected = routeEntry(entries, maps, home?.atlas.id, active ? board?.entry : undefined)
  const route = panel.routes?.[selected.mapId]
  const atlas = home?.atlases.find(a => a.id === selected.mapId)
  const watching = !!board && board.entry === selected.id
  const running = watching && active
  const [focus, select] = useState(0)
  const [jump, reveal] = useState<Point[]>()
  const [busy, wait] = useState(false)
  const [offer, confirm] = useState<Outcome['chests']>()
  const [records, show] = useState(false)
  const [custom, choose] = useState<Set<string>>()
  const [expired, expire] = useState(false)
  const list = useRef<HTMLDivElement>(null)
  const previous = useRef(false)
  // Snapshots are decoded afresh even when the route and ledger have not changed.
  const runId = running ? board?.runId : undefined
  const history = useMemo(() => (running ? board?.history : null) ?? route?.history ?? [],
    [running, runId, board?.history?.length, route])
  const latest = useMemo(() => chestAttempts(history), [history])
  const candidates = useMemo(() => route?.points?.slice(0, selected.limit) ?? [], [route, selected.limit])
  const untried = useMemo(() => new Set(candidates.filter(p => !latest.has(p.id)).map(p => p.id)), [candidates, latest])
  const checked = custom ?? untried
  const controls = panel.program.routine?.controls ?? ['all', 'clear', 'continue', 'retry'] as const
  const retry = panel.program.routine?.retry ?? ['unopened', 'review']
  function pick(action: typeof controls[number]) {
    if (action === 'continue') return choose(undefined)
    choose(new Set(candidates.filter(p => {
      const status = latest.get(p.id)
      return action === 'all' || action === 'retry' && status != null && retry.includes(status)
    }).map(p => p.id)))
  }
  const points = useMemo(() => running ? board?.lines ?? candidates : offer?.lines ?? candidates,
    [running, runId, candidates, offer])
  const current = running ? Math.min(live?.goalIndex ?? 0, points.length) : 0
  const locked = active || busy || starting || switchingMap || !!offer
  const index = running ? Math.min(current, points.length - 1) : focus
  const item = points[index]
  const planned = !!offer || running || checked.size === points.length
  const first = planned && item ? points.findIndex(p => p.segment === item.segment) : -1
  const last = first < 0 ? -1 : first + points.filter(p => p.segment === item.segment).length - 1
  const taken = history.filter(h => h.status === 'taken').length
  useEffect(() => {
    if (!records) list.current?.children[index]?.scrollIntoView({ block: 'nearest' })
  }, [index, selected.id, records])
  useEffect(() => {
    if (!offer) return
    const timer = setTimeout(() => { confirm(null); expire(true) }, 60000)
    return () => clearTimeout(timer)
  }, [offer])
  useEffect(() => {
    if (running) { confirm(null); reveal(undefined); choose(undefined) }
    if (!active && previous.current) { select(0); void openBoard(row) }
    previous.current = running
  }, [running, active])
  useEffect(() => { choose(undefined); confirm(null); select(0); reveal(undefined) }, [route, selected.id])
  useEffect(() => { show(false); expire(false) }, [selected.mapId])
  function changeMap(map: string) {
    if (!locked && maps.includes(map)) void selectMap(map).catch(report)
  }
  const toggle = useCallback((i: number) => {
    const p = points[i]
    if (!p || locked) return
    select(i)
    const next = new Set(checked)
    if (next.has(p.id)) next.delete(p.id)
    else next.add(p.id)
    choose(next)
  }, [checked, points, locked])
  async function prepare() {
    wait(true)
    expire(false)
    try {
      const result = await request('communityRun', { source: row.source, digest: row.item.digest,
        entry: selected.id, args: {}, targets: [...checked] })
      const c = result.chests
      if (!c || c.mapId !== selected.mapId || c.limit !== selected.limit || c.fanDeg !== selected.fanDeg ||
        c.distanceCm !== selected.distanceCm || !validChestLines(c.lines, checked)) throw new Error('community.expired')
      select(0)
      reveal(undefined)
      confirm(c)
    } catch (error) { report(error) } finally { wait(false) }
  }
  async function launch() {
    if (!offer || active || starting) return
    await start({ communityTask: offer.token, kind: 'chestRoute' })
    confirm(null)
  }
  const kind = (p: RoutePoint) => t(p.walk ? 'board.walk' : p.cave ? 'board.cave' : 'board.air')
  const visible = new Set([records ? 'history' : 'plan'])
  if (!records && item) visible.add('focus')
  if (!records && !running && !offer) visible.add('selecting')
  if (running) visible.add('running')
  if (offer) visible.add('preview')
  const screen: ScreenRow[] = panel.program.routine?.screen ?? [
    { layout: 'split', when: 'always', items: ['title:{title}', 'muted:' + t('board.collected', { n: taken })] },
    ...ui.header.map(block => ({ layout: 'row' as const, when: block === 'controls' ? 'selecting' : 'always', items: [block] })),
    { layout: 'row', when: 'plan', items: ['summary'] },
    { layout: 'card', when: 'focus', items: ui.details },
    { layout: 'list', when: 'plan', items: ['points'] },
    { layout: 'list', when: 'history', items: ['history'] },
  ]
  const data = {
    title: row.item.title, map: mapName(selected.mapId), taken, attempts: history.length,
    total: running ? points.length : candidates.length, selected: running || offer ? points.length : checked.size,
    remaining: running || offer ? Math.max(0, points.length - current) : checked.size, progress: current,
    segments: planned ? new Set(points.map(p => p.segment)).size : '—',
    retry: candidates.filter(p => { const state = latest.get(p.id); return state && retry.includes(state) }).length,
    number: item ? index + 1 : '', id: item?.id.split('-').at(-1) ?? '', kind: item ? kind(item) : '',
    x: item?.x.toFixed(1) ?? '', y: item?.y.toFixed(1) ?? '', z: item?.z.toFixed(1) ?? '',
    segment: item && planned ? item.segment : '—', status: item ? t('board.' + (latest.get(item.id) ?? 'untried')) : '',
  }
  function command(name: string, label: string) {
    if (name === 'plan' || name === 'history') {
      const viewHistory = name === 'history'
      return <button aria-pressed={records === viewHistory} disabled={!!offer && viewHistory}
        onClick={() => show(viewHistory)}>{viewHistory ? <History size={15}/> : <Route size={15}/>}{label}</button>
    }
    if (name === 'locate') return <button className="link" disabled={!item} onClick={() => reveal([item])}>{label}</button>
    if (name === 'all' || name === 'clear' || name === 'retry' || name === 'continue')
      return <button className="link" disabled={locked} onClick={() => pick(name)}>{label}</button>
  }
  const all = checked.size > 0 && checked.size === candidates.length
  const widgets = {
    maps: <div className="segments patrol-maps">{maps.map(map =>
      <button key={map} disabled={locked} aria-pressed={map === selected.mapId}
        onClick={() => changeMap(map)}>{mapName(map)}</button>)}</div>,
    tabs: <div className="segments">{command('plan', t('board.plan'))}{command('history', t('board.history'))}</div>,
    controls: <div className="sdk-actions">{controls.map(action =>
      <button key={action} disabled={locked} onClick={() => pick(action)}>{t('board.' + action)}</button>)}</div>,
    selectAll: <label className="check"><input type="checkbox" checked={all} disabled={locked || !candidates.length}
      ref={node => { if (node) node.indeterminate = !all && checked.size > 0 }}
      onChange={e => pick(e.target.checked ? 'all' : 'clear')}/>{t('common.selectAll')}</label>,
    summary: <div className="caption"><strong>{t('board.count', { n: data.selected, total: data.total })}</strong>
      <small>{planned ? t('board.segments') + ' ' + data.segments : t('board.pendingPlan')}</small></div>,
    identity: item && <b>#{data.number} · {data.id} · {data.kind}</b>,
    coordinates: item && <span>X {data.x} · Y {data.y} · Z {data.z}</span>,
    segment: item && planned && <strong>{t('board.segment', { n: item.segment })} · {first + 1}
      {last > first && (last > first + 1 ? ' → … → ' : ' → ') + (last + 1)}</strong>,
    history: records && <ChestHistory history={history}/>,
    points: !records && <div ref={list} className="sdk-list">{points.map((p, i) =>
          <div key={p.id} className="sdk-choice">
            {!offer && !running && <input type="checkbox" aria-label={p.id} disabled={locked}
              checked={checked.has(p.id)} onChange={() => toggle(i)}/>}
            <button aria-pressed={i === index} disabled={running} onClick={() => { select(i); reveal([p]) }}>
              <span>{i + 1}</span><strong>{p.id.split('-').at(-1)}</strong>
              <small>{planned && t('board.segment', { n: p.segment })}</small><span>{t('board.' + (latest.get(p.id) ?? 'untried'))}</span>
            </button>
          </div>)}</div>,
  }
  return <TerrainMap atlas={atlas}><div className="map-workspace patrol-view sdk-board">
    <CommunityRouteMap showArrows={ui.arrows === 'current'} key={selected.id} atlas={atlas} points={points} focus={index} processed={current}
      locked={locked || records} running={running} changeMap={changeMap} select={toggle} jump={jump}
      checked={offer || running ? undefined : checked}/>
    <aside className="inspector patrol-panel">
      {route?.error && <p role="alert">{t(route.error)}</p>}
      {!records && !points.length && !route?.error && <p>{t('board.noMore')}</p>}
      <PluginScreen rows={screen} visible={visible} data={data} widgets={widgets} command={command}/>
      <footer className="patrol-footer">
        {expired && <p>{t('community.expired')}</p>}
        {!records && !running && <>
          {offer ? <div className="sdk-confirm">{t('community.chestNotice')}
            <button className="link" onClick={() => confirm(null)}>{t('board.cancel')}</button>
          </div> : <small>{t('board.policy')}</small>}
          <button className="button primary" disabled={busy || active || starting || switchingMap || !checked.size}
            onClick={() => void (offer ? launch() : prepare())}>{offer ? <ShieldCheck size={16}/> : <Play size={16}/>}
            {offer ? t('board.confirm', { n: points.length }) : t('community.prepare')}</button>
        </>}
        {running && <><button className="button" onClick={emergencyStop}><Square size={15}/>{t('task.stop')}</button>
          <div className="caption"><strong>{t(live!.status)}</strong><b>{current} / {points.length}</b></div>
          <progress max={points.length || 1} value={current}/></>}
      </footer>
    </aside>
  </div></TerrainMap>
}
