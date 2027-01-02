import { useEffect, useId, useMemo, useState } from 'react'
import { ChevronDown, FolderInput, History, PencilLine, Play, Settings2, Square, Swords, X } from 'lucide-react'
import { useSnapshot } from '../bridge'
import type { FoundEvents } from '../FarmShinyRecords'
import { Progress, StateTag } from '../Jobs'
import type { Atlas, Job, Route, Point } from '../model'
import { farmStops } from '../routes'
import { mapName, t } from '../text'
import { Dialog, IconButton, notify } from '../ui'
import { groundDraft } from '../workflowPlan'
import { emergencyStop, useWorkspace } from '../workspace'
import { useRoutePanel } from './useRoutePanel'
import { FarmDetails, FarmStations } from './FarmShinyPanel'
import { FarmRecordPanel } from './FarmRecordPanel'
import { FarmSettings, groundKey, readGround } from './FarmSettings'
import { AxisSelector, FarmAxisSettings } from './FarmAxisSettings'
import './patrol.css'
import './farmPanel.css'

type Popup = 'axis' | 'general' | 'details' | 'logs'
export function FarmPanel({ atlas, route: loaded, records, locate, hover }: { hover: (id: string) => void; locate: (point: Point) => void; atlas?: Atlas; route?: Route; records: FoundEvents }) {
  const { home, page, go, farmShiny, selected, setSelected, requestRouteFocus, edit, start, enqueue, starting,
    switchingMap, selectMap, showDiscoveries } = useWorkspace()
  const { loop, checked, order, hidden, toggle: check } = farmShiny
  const live = useSnapshot()
  const [ground, save] = useState(readGround)
  const [popup, open] = useState<Popup>()
  const [expanded, expand] = useState(false)
  const stationPanel = useId()
  const batch = page === 'farm_shiny'
  const map = atlas?.id
  const current = live?.plugin === page && live.state !== 'idle' ? live : undefined
  const panel = useRoutePanel(map, hover, current?.activeLine || current?.routeId || '')
  const { lines, here, active, locked, busy, run, mapLocked } = panel
  const running = !!current && active
  const protect = loop.settings?.findAction !== 'off'
  const held = new Set(records.events.filter(event => !event.state).map(event => event.line))
  const rank = new Map(order.map((id, i) => [id, i + 1]))
  const showing = running ? current.activeLine || current.routeId || selected :
    batch && (hidden.includes(selected) || !here.some(row => row.id === selected)) ? checked.find(row => row.mapId === map && !hidden.includes(row.id))?.id ?? selected : selected
  useEffect(() => { expand(false) }, [showing, page, map])
  const summary = here.find(row => row.id === showing)
  const route = summary && loaded?.id === showing ? loaded : undefined
  const remote = checked.filter(row => row.mapId !== map).map(row => row.id)
  const over = batch && order.length > 256 && farmShiny.jobs().some(job => job.lines!.length > 256)
  const draft = groundDraft(ground, route?.farmOptions)
  const disabled = locked || over || (batch ? !order.length : !route || summary?.previewOnly !== false)
  const stops = useMemo(() => route && batch ? farmStops(route) : [], [route, batch])
  const info = !route ? '' : !batch ? t('farm.summary', { n: route.points.length, count: route.points.filter(p => p.station).length })
    : route.purpose !== 'farm_shiny' ? t('mixed.info', { points: route.points.length,
      normal: stops.filter(p => p.station?.combat !== 's').length, shiny: stops.filter(p => p.station?.combat === 's').length })
    : t('farmShiny.lineInfo', { stops: stops.length, passes: route.points.slice(1).filter(point => point.kind === 'pass').length })
  useEffect(() => {
    if (!running || !showing) return
    document.querySelector('.farm-panel [aria-current="true"]')?.scrollIntoView({ block: 'nearest' })
  }, [running, showing])
  useEffect(() => { open(undefined) }, [page, map, active])
  function close() { open(undefined) }
  function jobs(): Job[] {
    return batch ? farmShiny.jobs() : [{ plugin: 'farm', category: 'daily', routeId: selected, rounds: draft.rounds || 1,
      resume: false, deathRetryCount: draft.deathRetryCount, smart: draft.smart, axis: draft.axis, delay: draft.delay,
      cooldown: draft.cooldown, dwell: draft.dwell, soft: draft.soft, collect: draft.collect ?? true,
      fightSeconds: draft.seconds, farmSettings: loop.settings }]
  }
  return <aside className="inspector patrol-panel farm-panel">
    <div className="patrol-top">
      <div className="caption farm-heading"><h2>{t('farm.runTitle')}</h2>
        {batch && <FarmRecordPanel mapId={map} locked={locked || !home}/>}
        <div className="actions">
          {panel.tools}
          {!batch && <IconButton icon={PencilLine} label={t('editor.open')} disabled={locked || !summary} onClick={() => edit(showing)}/>}
        </div>
      </div>
      {!!home?.atlases.length && <div className="segments patrol-maps" role="group" aria-label={t('atlas.title')}>
        {home.atlases.map(a => <button key={a.id} aria-pressed={a.id === map} disabled={mapLocked || busy || starting || switchingMap}
          onClick={() => run(() => selectMap(a.id))}>{mapName(a.id)}
          <b>{(batch ? checked : lines).filter(row => row.mapId === a.id).length}</b>
        </button>)}
      </div>}
      {running ? <div className="patrol-live">
        <div className="caption"><StateTag snapshot={current}/><span className="line fill">{!current.status.startsWith('nav.returnManual') && t(current.status)}</span>
          <button className="link" onClick={() => open('logs')}>{t('task.events')}</button></div>
        <Progress data={current}/>
      </div> : panel.filters}
      <div className="patrol-selection">
        {batch ? <>
          {panel.selection}
          <span className="fill"/>
          <button className="link" onClick={() => showDiscoveries(map, undefined, true)}><History size={14}/>{t('farmShiny.records')}{held.size > 0 && <b>{held.size}</b>}</button>
        </> : <small>{t('farm.groundHint')}</small>}
      </div>
    </div>
    {panel.renderList((line, { index, grip, actions }) => {
      const chosen = batch ? rank.has(line.id) : line === summary
      const invisible = hidden.includes(line.id)
      const details = batch && line === summary && route && stops.length ? route : undefined
      function focus() {
        setSelected(line.id)
        if (batch && invisible) farmShiny.visibility(line.id)
      }
      return <div data-sort-row={batch ? index : undefined}
        className={'route-card' + (chosen ? ' checked' : '') + (line === summary ? ' current' : '') +
          (details ? ' with-stations' : '')}>
        <div className="route-check">
          <input type={batch ? 'checkbox' : 'radio'} aria-label={line.name} checked={chosen}
            disabled={locked || batch && line.previewOnly} onChange={e => {
              if (batch) check([line.id], e.target.checked)
              else if (e.target.checked) focus()
            }}/>
        </div>
        <div className="route-brief">
          <div className="route-title">
            <button className="line fill" title={line.name} disabled={locked} aria-current={line === summary || undefined}
              onClick={() => { focus(); requestRouteFocus({ id: line.id }) }}>{line.name}</button>
            {line.hasRouteAxis && <span className="farm-axis-tag" title={t('farm.routeAxisTagHint')}>{t('farm.routeAxisTag')}</span>}
            {line.previewOnly && <small className="warn-ink" title={t(line.previewReason ?? 'route.previewOnly')}>{t('patrol.preview')}</small>}
            {batch && held.has(line.id) && <button className="link farm-held" onClick={() => showDiscoveries(line.mapId)}>{t(protect ? 'farmShiny.held' : 'farmShiny.unprotected')}</button>}
            {actions}
          </div>
          <div className="route-description">
            <span>{t('patrol.points', { n: line.pointCount })}</span><span>· {t('task.' + line.source)}</span>
            {details && <button type="button" className="farm-station-toggle" aria-expanded={expanded}
              aria-controls={expanded ? stationPanel : undefined} onClick={() => expand(!expanded)}>
              {t('farm.details')}<span>{stops.length}</span><ChevronDown size={12}/>
            </button>}
            {batch && chosen && <b title={t('patrol.orderHelp')}>#{rank.get(line.id)}</b>}
          </div>
        </div>
        {grip}
        {details && expanded && <FarmStations id={stationPanel} route={details} stops={stops} summary={info}
          locate={point => { focus(); locate(point) }} showDetails={() => open('details')}/>}
      </div>
    })}
    <div className="patrol-footer">
      {!batch && route && <div className="farm-preview">
        <div className="line" title={route.name}>{route.name}</div>
        <button className="link" onClick={() => open('details')}>{info}</button>
      </div>}
      {summary?.previewOnly && <small className="warn-ink">{t(summary.previewReason ?? 'route.previewOnly')}</small>}
      {!batch && route && !route.points[0]?.teleport && <small className="warn-ink">{t('convert.startHere')}</small>}
      {over && <small className="danger">{t('farm.batchLimit')}</small>}
      <div className="selection-info">
        {batch && <><span>{t('patrol.checked', { n: order.length })}</span>
          {!!remote.length && <button className="patrol-other" disabled={locked} title={t('patrol.otherMap')}
            onClick={() => check(remote, false)}>{t('patrol.remote', { n: remote.length })}<X size={12}/></button>}
          <button disabled={!order.length || locked} onClick={() => check(order, false)}>{t('patrol.clear')}</button></>}
        {current && !running && <button onClick={() => open('logs')}>{t('farm.lastBatch')}</button>}
        <button className="link" disabled={disabled} onClick={() => { if (enqueue(jobs())) go('workflow') }}>
          <FolderInput size={14}/>{t('farm.queue')}</button>
      </div>
      <div className="farm-summary">
        <AxisSelector axes={farmShiny.axes} change={farmShiny.setAxes} locked={locked}/>
        <span>{batch && !loop.rounds ? t('farm.infinite') : t('task.roundCount', { n: batch ? loop.rounds : draft.rounds })}
          {batch && loop.multi && ' · ' + t('farm.cooling', { n: loop.cooldownMin })}</span>
      </div>
      <div className="job-buttons h-stack">
        {running ? <button className="button stop fill" onClick={emergencyStop}><Square size={13} fill="currentColor"/>{t('task.stop')}</button>
          : <button className="button primary fill" disabled={disabled || batch && protect && !order.some(id => !held.has(id))}
            onClick={() => run(() => start(jobs()))}><Play size={14} fill="currentColor"/>{t('farm.run')}</button>}
        <button className="button" disabled={locked} onClick={() => open('axis')}><Swords size={14}/>{t('farm.sharedAxis')}</button>
        <button className="button" disabled={locked} onClick={() => open('general')}><Settings2 size={14}/>{t('farm.general')}</button>
      </div>
    </div>
    {popup === 'axis' && <FarmAxisSettings close={close} locked={locked}/>}
    {popup === 'general' && <FarmSettings close={close} locked={locked}
      ground={ground} saveGround={value => {
        save(value)
        try { localStorage.setItem(groundKey, JSON.stringify(value)) } catch { notify(t('farm.saveFailed')) }
      }}/>}
    {popup === 'details' && <FarmDetails locate={locate} route={route} close={close}/>}
    {panel.dialogs}
    {popup === 'logs' && current && <Dialog title={t('task.events')} close={close}
      footer={<button className="link" onClick={() => go('diagnostics')}>{t('nav.logs')}</button>}>
      <Progress data={current}/>
      <ol className="log-list copy">{current.logs.slice(-30).reverse().map((line, index) =>
        <li key={line.time + index}><div>{t(line.key)}{line.detail && <small>{line.detail}</small>}</div></li>)}</ol>
    </Dialog>}
  </aside>
}
