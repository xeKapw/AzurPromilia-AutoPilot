import { useEffect, useRef, useState } from 'react'
import { ChevronsUpDown, Clock, Copy, FileArchive, FileDown, FileUp, ListOrdered, PanelRight, Pencil, Play, Plus, Square, Trash2 } from 'lucide-react'
import { desktop, receive, request, useTaskActive, useSnapshot } from './bridge'
import { emergencyStop, useWorkspace, workflowResult } from './workspace'
import type { WorkflowResult } from './model'
import { RoutePreview } from './RoutePreview'
import { HeightReadout } from './Jobs'
import { Dialog, notify, report, useAction } from './ui'
import { mapName, t, time } from './text'
import { branchDepth, compile, copyRows, dismissMigration, flatten, homeMigration, insert, invalidInfiniteFarm, maxWorkflowBytes, packLabel, playlistForExport, readWorkflow, routeIssue, row, runnable, workflowFile, workflowSelection, type ModuleLog, type Kind, type Plan, type Row } from './workflowPlan'
import { history, historyError } from './workflowMemory'
import { WorkflowPicker } from './WorkflowPicker'
import { WorkflowRows, WorkflowTaskDialog } from './WorkflowRows'
import './workflow.css'

type Migration = NonNullable<Plan[typeof homeMigration]>
function MigrationNotice({ changes, close }: { changes: Migration; close: () => void }) {
  function tasks(items: Kind[]) {
    const counts = new Map<Kind, number>()
    for (const kind of items) counts.set(kind, (counts.get(kind) ?? 0) + 1)
    return Array.from(counts, ([kind, n]) => t('task.' + kind) + ' × ' + n).join(' · ')
  }
  return <div className="wf-notice" role="status">
    <span>{t('wf.homeRemoved', { tasks: tasks(changes.removed) })}
      {!!changes.disabled.length && t('wf.homeDisabled', { tasks: tasks(changes.disabled) })}</span>
    <button onClick={close}>{t('common.close')}</button>
  </div>
}

const fresh = (): Plan => ({ id: crypto.randomUUID(), name: t('wf.mine'), rows: [] })
export default function Workflow() {
  const { disabledPlugins, pluginFocus, setPluginFocus, go, home, patrol, start, starting, workflowLibrary, storePlans, farmShiny } = useWorkspace()
  const data = useSnapshot()
  const input = useRef<HTMLInputElement>(null)
  const list = useRef<HTMLDivElement>(null)
  const [exporting, setExport] = useState<ReturnType<typeof playlistForExport>>()
  const { busy, run } = useAction()
  const active = useTaskActive()
  const locked = active || starting || busy
  const { data: { plans, selected }, issue } = workflowLibrary
  const plan = plans.find(p => p.id === selected) ?? plans[0]
  const [dismissed, dismiss] = useState('')
  const flow = data?.workflow?.id !== dismissed && data?.workflow?.plan === plan.id ? data.workflow : undefined
  const [open, expand] = useState<string[]>(pluginFocus ? [pluginFocus] : [])
  useEffect(() => {
    if (pluginFocus) {
      document.getElementById('wf-' + pluginFocus)?.scrollIntoView({ block: 'nearest' })
      setPluginFocus('')
    }
  }, [pluginFocus, setPluginFocus])
  const [picker, pick] = useState<string>()
  const [draft, setDraft] = useState<Row>()
  const [edit, setEdit] = useState<'rename' | 'new' | 'remove'>()
  const [name, rename] = useState('')
  const [timer, setTimer] = useState(false)
  const [clock, setClock] = useState('')
  const [past, showHistory] = useState(false)
  const [info, showInfo] = useState(false)
  const all = flatten(plan.rows)
  const bound = all.some(r => r.community)
  const target = picker && all.some(r => r.id === picker || picker === 'else:'+r.id) ? picker : ''
  const showing = picker !== undefined && !locked
  const selectable = all.filter(r => r.kind !== 'shutdown')
  const enabled = plan.rows.filter(runnable)
  const blocked = flatten(enabled, true).find(r => disabledPlugins.includes(r.kind))
  const blockedPower = home?.sessionChild && enabled.some(r => r.kind === 'shutdown')
  const expanded = all.length > 0 && all.every(r => open.includes(r.id))
  const power = flow?.phase === 'task.shutdown'
  const current = active && flow ? all.find(r => power ? r.kind === 'shutdown' : r.id === flow.step) : undefined
  const review = flow?.phase === 'wf.review' && data?.state === 'paused'
  const logs = flow ? data?.logs.filter(l => Date.parse(l.time) >= Date.parse(flow.started)) ?? [] : []
  useEffect(() => {
    if (active && current) document.getElementById('wf-' + current.id)?.scrollIntoView({ block: 'nearest' })
  }, [active, current?.id])
  function update(rows: Row[]) {
    if (invalidInfiniteFarm(rows, farmShiny.loop) && !invalidInfiniteFarm(plan.rows, farmShiny.loop)) {
      report(new Error('wf.farmShinyUnbounded'))
      return
    }
    if (flow) dismiss(flow.id)
    storePlans({ plans: plans.map(p => p === plan ? { ...p, rows } : p), selected: plan.id })
  }
  function choose(next: Plan, list = plans) {
    pick(undefined)
    const issue = storePlans({ plans: list, selected: next.id })
    expand([])
    setTimer(false)
    setClock('')
    return issue
  }
  function addPlan(next: Plan) { return choose(next, [...plans, next]) }
  function changePlan() {
    if (edit === 'remove') {
      const rest = plans.filter(p => p !== plan)
      if (!rest.length) rest.push(fresh())
      choose(rest[0], rest)
    } else if (edit === 'new') addPlan({ ...fresh(), name: name.trim() })
    else storePlans({ plans: plans.map(p => p === plan ? { ...p, name: name.trim() } : p), selected })
    setEdit(undefined)
  }
  function add(kind: Kind) {
    const item = row(kind)
    if (kind !== 'condition' && kind !== 'loop' && kind !== 'shutdown') {
      setDraft(item)
      return
    }
    append(item)
  }
  function append(item: Row) {
    const { kind } = item
    update(insert(plan.rows, item, kind === 'shutdown' ? '' : target))
    if (kind !== 'patrol' && kind !== 'farm_shiny') expand([...open, item.id])
    if (kind === 'loop' || kind === 'condition') pick(item.id)
    if (kind === 'shutdown') pick('')
    requestAnimationFrame(() => document.getElementById('wf-' + item.id)?.scrollIntoView({ block: 'nearest' }))
  }
  function applyTask(item: Row) {
    setDraft(undefined)
    if (!all.some(r => r.id === item.id)) return append(item)
    const replace = (rows: Row[]): Row[] => rows.map(r => r.id === item.id ? item : {
      ...r, body: replace(r.body), ...(r.alternate && { alternate: replace(r.alternate) }),
    })
    update(replace(plan.rows))
  }
  async function exportPlan() {
    const started = performance.now()
    let file: ReturnType<typeof workflowFile>, blob: Blob
    try {
      file = workflowFile(plan, timer ? clock : '')
      blob = new Blob([JSON.stringify(file, null, 2)], { type: 'application/json' })
      if (blob.size > maxWorkflowBytes) throw new Error('wf.tooLarge')
    } catch (error) {
      workflowResult(started, exportError(error), 0, 'exportWorkflow')
      throw error
    }
    if (desktop) {
      const path = await request('exportWorkflow', file)
      if (path) notify(t('common.exported', { path }))
      return
    }
    const link = document.createElement('a')
    link.href = URL.createObjectURL(blob)
    link.download = plan.name + '.workflow.json'
    link.click()
    setTimeout(() => URL.revokeObjectURL(link.href), 1000)
  }
  async function importPlan(file: File) {
    const started = performance.now()
    let count = 0
    let result: WorkflowResult = 'failed'
    try {
      if (file.size > maxWorkflowBytes) throw new Error('wf.tooLarge')
      const text = await file.text().catch(() => { throw new Error('storage.io') })
      const imported = readWorkflow(text, plans)
      const tasks = flatten(imported.plan.rows)
      count = tasks.length
      const missing = tasks.some(r => r.kind === 'patrol' && routeIssue(r, patrol.catalog) ||
        r.kind === 'farm_shiny' && routeIssue(r, farmShiny.catalog))
      result = addPlan(imported.plan) ? 'memoryOnly' : 'ok'
      setTimer(!!imported.clock)
      setClock(imported.clock)
      if (result === 'memoryOnly') report(new Error('wf.memoryOnly'))
      else notify([t('wf.loaded', { name: imported.plan.name }), missing && t('wf.missingRoutes'),
        imported.disarmed && t('wf.disarmed')].filter(Boolean).join(' · '))
    } catch (error) {
      if (error instanceof Error && (error.message === 'wf.badFile' || error.message === 'wf.tooLarge' || error.message === 'storage.io'))
        result = error.message
      throw error
    } finally { workflowResult(started, result, count) }
  }
  function exportJobs() {
    const started = performance.now()
    if (enabled.some(r => ['loop', 'condition', 'wait', 'shutdown'].includes(r.kind) || r.rules || r.bindings || r.when || r.binding || r.repeats > 1 || r.gap || r.skip || r.confirm)) {
      workflowResult(started, 'wf.exportSimple', 0, 'exportPlaylist')
      notify(t('wf.exportSimple'))
      return
    }
    try {
      setExport(playlistForExport(plan, patrol.jobs(), home?.routes ?? [], farmShiny.checked, farmShiny.loop))
    } catch (error) {
      workflowResult(started, exportError(error), 0, 'exportPlaylist')
      report(error)
    }
  }
  function exportError(error: unknown): WorkflowResult {
    const key = error instanceof Error ? error.message : ''
    return key === 'wf.missingRoutes' || key === 'wf.tooLarge' || key === 'pack.routeUnavailable' ? key : 'failed'
  }
  async function execute() {
    try {
      const { jobs, workflow } = compile(plan, patrol.jobs(), timer ? clock : '', home?.routes,
      { lines: farmShiny.checked, loop: farmShiny.loop })
      pick(undefined)
      await start(jobs, workflow)
    } catch (error) { report(error) }
  }
  const [details, viewDetails] = useState<{ id: string; page: number; items: ModuleLog[] }>()
  function loadDetails(id: string, page: number) {
    run(async () => viewDetails({ id, page, items: await request('flowLogs', { id, page }) }))
  }
  const records = past ? history() : []
  const routeRows = all.filter(s => s.kind === 'patrol' || s.kind === 'farm_shiny')
  const shown = current ?? routeRows.find(r => r.id === open.at(-1)) ?? routeRows.find(r => r.enabled)
  const source = shown?.kind === 'farm_shiny' ? farmShiny : patrol
  const idleRoutes = shown && (shown.kind === 'farm_shiny' || shown.kind === 'patrol')
    ? workflowSelection(shown, shown.sourcePack && home ? home.routes : source.catalog, source.checked) : []
  const maps = current?.kind === 'worldLevel' ? mapName(current.map) : [...new Set(idleRoutes.map(r => mapName(r.mapId)))].join('、') || mapName(home?.atlas.id)
  const state = flow && data ? data.state === 'done' ? data.status : 'task.' + data.state : 'wf.pending'
  function entry(e: ModuleLog) {
    const name = e.plugin === 'rewards' ? 'task.' + e.category : home?.plugins.find(p => p.id === e.plugin)?.nameKey ?? 'task.' + e.plugin
    const detail = e.plugin === 'worldLevel' ? mapName(e.category) : e.plugin === 'duel' ? t('duel.mode.' + e.category) : e.routeId
    return [time(e.startedAt, true), t(name), detail,
      e.attemptId && t('history.attemptId', { id: e.attemptId }), packLabel(e.sourcePack),
      e.completedActions && e.outputs.actions == null && t('history.confirmedActions', { n: e.completedActions }),
      t('wf.iteration', { round: e.round, repeat: e.repeat, job: e.jobRound, retry: e.retry }), t(e.status), e.summary !== e.status && t(e.summary), ...e.warnings.map(w => t(w)), e.durationMs + ' ms',
      ...Object.entries(e.outputs).map(([k,v]) => t('var.' + k) + '=' + (['error','status','result'].includes(k) ? t(String(v)) : String(v)))].filter(Boolean).join(' · ')
  }
  function summary(report?: import('./workflowPlan').Report) {
    if (!report) return []
    return [t('wf.report', { succeeded: report.succeeded, failed: report.failed, retries: report.retries,
      excluded: report.excluded, cancelled: report.cancelled }), ...(report.recent ?? []).map(entry)]
  }
  const lines = past ? records.map(r => <span key={r.id}>{[time(r.started, true) + (r.finished ? ' → ' + time(r.finished, true) + ' · ' + Math.max(0, Math.round((Date.parse(r.finished)-Date.parse(r.started))/1000)) + ' s' : ''), r.name, t(r.status), t('wf.finished', { done: r.done, total: r.total, skipped: r.skipped })].join(' · ')}<br />{summary(r.report)[0]} {r.report && <button onClick={() => loadDetails(r.id,0)}>{t('wf.details')}</button>}</span>)
    : [...summary(flow?.report), ...logs.slice().reverse().map(l => [time(l.time), t(l.key), l.detail].join(' '))]
  return <section className="wf" onKeyDown={e => {
    if (e.key === 'Escape' && showing && !edit && !draft) { e.preventDefault(); pick(undefined) }
  }}>
    <header className="wf-tabs">
      <div>{plans.map(p => <button key={p.id} disabled={locked} aria-pressed={p === plan}
        onClick={() => { if (p !== plan) choose(p) }} onDoubleClick={() => { rename(p.name); setEdit('rename') }}>{p.name}</button>)}</div>
      <button disabled={locked} title={t('wf.new')} onClick={() => { rename(t('wf.mine') + (plans.length + 1)); setEdit('new') }}><Plus /></button>
      <span className="fill" />
      <button className="wf-info" aria-pressed={info} title={t('wf.info')} onClick={() => showInfo(!info)}><PanelRight /></button>
      <button disabled={locked || bound || !enabled.length} title={t(bound ? 'community.flowLocked' : 'queue.exportTitle')} onClick={exportJobs}><FileArchive /></button>
      <input hidden type="file" ref={input} accept=".json,application/json" onChange={e => {
        const file = e.target.files?.[0]
        e.target.value = ''
        if (file && !locked) void run(() => importPlan(file))
      }} />
      <button disabled={locked} title={t('wf.import')} onClick={() => input.current?.click()}><FileUp /></button>
      <button disabled={locked || bound} title={t(bound ? 'community.flowLocked' : 'wf.export')} onClick={() => run(exportPlan)}><FileDown /></button>
      <button disabled={locked} title={t('wf.rename')} onClick={() => { rename(plan.name); setEdit('rename') }}><Pencil /></button>
      <button disabled={locked || bound} title={t(bound ? 'community.flowLocked' : 'wf.copy')} onClick={() => addPlan({ id: crypto.randomUUID(), name: plan.name + t('wf.suffix'), rows: copyRows(plan.rows) })}><Copy /></button>
      <button disabled={locked} title={t('wf.remove')} onClick={() => setEdit('remove')}><Trash2 /></button>
    </header>
    {(issue || historyError) && <p role="alert">{t(issue === 'queue.readError' ? 'wf.readError' : issue || 'queue.writeError')}</p>}
    {plan[homeMigration] && <MigrationNotice changes={plan[homeMigration]}
      close={() => storePlans(dismissMigration(workflowLibrary.data))} />}
    <div className="wf-main">
      <div className="wf-editor">
        <RoutePreview root={list} />
        <div className="wf-scroll" ref={list}>
          <WorkflowRows list={plan.rows} set={update} locked={locked} pick={pick} editTask={setDraft} current={active ? current?.id : undefined}
            open={open} toggle={id => expand(open.includes(id) ? open.filter(v => v !== id) : [...open, id])} />
          {!all.length && <div className="wf-empty">{showing ? <small>{t('wf.pickHint')}</small> : <>
            <ListOrdered /><b>{t('wf.first')}</b><small>{t('wf.firstHint')}</small>
            <button className="wf-start" disabled={locked} onClick={() => pick('')}><Plus />{t('wf.add')}</button>
          </>}</div>}
        </div>
        {blockedPower && <span className="warning">{t('session.power')}</span>}
        {blocked && <button className="warning" onClick={() => go('plugins')}>{t('plugins.blocked', { name: t('task.' + blocked.kind) })}</button>}
        {showing && <WorkflowPicker depth={branchDepth(plan.rows,target)} rows={all} inside={target} pick={pick} add={add} />}
        {active && flow && (review || flow.left > 0) && <div className="wf-notice" role="status">
          {review ? <>{t('wf.reviewHint')} · {idleRoutes.map(s => s.name).join('、')}
            <button onClick={() => void request('resume').then(receive, report)}>{t('task.goOn')}</button></> :
            t(flow.phase) + ' · ' + t('wf.waiting', { n: flow.left })}</div>}
        {timer && !active && <div className="wf-notice"><input type="time" aria-label={t('wf.timer')} value={clock}
          onChange={e => setClock(e.target.value)} />{t('wf.clockHint')}</div>}
        <footer className="wf-footer">
          <label><input type="checkbox" disabled={locked || !selectable.length}
            checked={!!selectable.length && selectable.every(s => s.enabled)}
            onChange={e => {
              const toggle = (r: Row): Row => ({ ...r, enabled: e.target.checked, body: r.body.map(toggle),
                ...(r.alternate && { alternate: r.alternate.map(toggle) }) })
              update(plan.rows.map(r => r.kind === 'shutdown' ? r : toggle(r)))
            }} />{t('wf.all')}</label>
          <button disabled={!all.length} onClick={() => expand(expanded ? [] : all.map(r => r.id))}><ChevronsUpDown />{t(expanded ? 'wf.collapse' : 'wf.expand')}</button>
          <button disabled={locked} aria-expanded={showing} aria-pressed={showing} aria-controls="workflow-picker"
            onClick={() => pick(showing ? undefined : '')}><Plus />{t('wf.add')}</button>
          <span className="fill" />
          <button disabled={locked} aria-pressed={timer} onClick={() => setTimer(!timer)}><Clock />{t('wf.timer')}</button>
          {active && flow ? <button className="wf-stop" onClick={emergencyStop}><Square size={13} fill="currentColor"/>{t(power ? 'wf.cancelPower' : 'wf.stop')}</button>
            : <button className="wf-start" disabled={blockedPower || !!blocked || locked || !enabled.some(r => r.kind !== 'shutdown') || (timer && !clock)} onClick={execute}><Play size={15} fill="currentColor"/>{t(timer ? 'wf.confirmTimer' : 'wf.start')}</button>}
        </footer>
      </div>
      <aside className={info ? 'visible' : ''}>
        <div className="wf-state">
          <div><b>{t(state)}</b><small>{flow ? flow.done + '/' + flow.total : t('wf.selected', { n: enabled.length })}</small></div>
          <progress value={flow?.done || 0} max={flow?.total || 1} />
          <dl>
            <dt>{t('wf.current')}</dt><dd>{current && flow ? t('task.' + current.kind) + ' · ' + t('wf.stepInfo', { round: flow.round, repeat: flow.repeat }) : '—'}</dd>
            <dt>{t('wf.engine')}</dt><dd>{data ? t(flow && active ? flow.phase || data.status : data.device.state) : t('shell.preview')}</dd>
            {current?.kind === 'duel' ? <>
              <dt>{t('duel.option.mode')}</dt><dd>{t('duel.mode.' + current.duelMode)}</dd>
              {data?.plugin === 'duel' && data.goalCount > 0 && <>
                <dt>{t('var.count')}</dt><dd>{t('duel.progress', { n: data.goalIndex, total: data.goalCount })}</dd>
                {(current.duelMode === 'daily' || current.duelMode === 'weekly') &&
                  <><dt>{t('duel.thisRun')}</dt><dd>{t('duel.option.games', { n: data.completedActions ?? 0 })}</dd></>}
              </>}
            </> : <>
              <dt>{t('wf.map')}</dt><dd>{flow && active && data?.mapId ? mapName(data.mapId) : maps}</dd>
              <dt>{t('wf.lines')}</dt><dd>{(flow && active && data?.plugin === 'patrol' && data.routeName) || idleRoutes.map(r => r.name).join('、') || t('wf.none')}</dd>
            </>}
          </dl>
          {active && flow && data && <HeightReadout data={data}/>}
        </div>
        <div className="wf-log">
          <div>{['wf.logs','wf.history'].map((k, i) => <button key={k} aria-pressed={past === !!i} onClick={() => showHistory(!!i)}>{t(k)}</button>)}</div>
          <section>{lines.map((line, i) => <p key={i}>{line}</p>)}
            {!lines.length && <p>{t(past ? 'wf.noHistory' : 'wf.noLogs')}</p>}</section>
        </div>
      </aside>
    </div>
    {draft && !locked && <WorkflowTaskDialog item={draft} adding={!all.some(r => r.id === draft.id)}
      close={() => setDraft(undefined)} save={applyTask} />}
    {details && <Dialog title={t('wf.details')} close={() => viewDetails(undefined)} busy={busy} footer={<>
      <button disabled={busy || !details.page} onClick={() => loadDetails(details.id,details.page-1)}>{t('wf.prevPage')}</button>
      <button disabled={busy || details.items.length <= 50} onClick={() => loadDetails(details.id,details.page+1)}>{t('wf.nextPage')}</button>
    </>}>
      {details.items.slice(0,50).map((e,i) => <p key={i}>{entry(e)}</p>)}
      {!details.items.length && <p>{t('wf.noLogs')}</p>}
    </Dialog>}
    {exporting && <Dialog title={t('queue.exportTitle')} close={() => setExport(undefined)} busy={busy} footer={<>
      <button className="button" disabled={busy} onClick={() => setExport(undefined)}>{t('common.cancel')}</button>
      <button className="button primary" disabled={busy} onClick={() => run(async () => {
        const path = await request('exportPlaylist', { jobs: exporting.jobs })
        setExport(undefined)
        if (path) notify(t('common.exported', { path }))
      })}>{t('queue.choosePath')}</button></>}>
      <p>{t('queue.exportInfo', { n: exporting.jobs.length })}</p>
      {!!exporting.routes.length && <><p>{t('queue.exportRoutes', { n: exporting.routes.length })}</p>
        <ul className="export-routes copy">{exporting.routes.map(route => <li key={route.id}>{mapName(route.mapId)} · {route.name}</li>)}</ul></>}
      <p>{t('queue.exportLocal')}</p>
    </Dialog>}
    {edit && <Dialog title={t('wf.' + edit)} close={() => setEdit(undefined)} footer={<>
      <button className="button" onClick={() => setEdit(undefined)}>{t('common.cancel')}</button>
      <button className="button primary" disabled={locked || (edit !== 'remove' && !name.trim())} onClick={changePlan}>{t('wf.ok')}</button></>}>
      {edit === 'remove' ? <p>{t('wf.confirm', { name: plan.name })}</p> : <input value={name} maxLength={40} onChange={e => rename(e.target.value)}
        onKeyDown={e => { if (e.key === 'Enter' && name.trim() && !locked && !e.nativeEvent.isComposing) changePlan() }} />}
    </Dialog>}
  </section>
}
