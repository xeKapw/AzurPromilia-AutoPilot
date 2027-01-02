import { useEffect, useRef, useState } from 'react'
import { FileArchive, RefreshCw, Copy, Play, Square, ShieldCheck } from 'lucide-react'
import type { Job } from './model'
import { useWorkspace } from './workspace'
import { request } from './bridge'
import { Dialog, notify, report } from './ui'
import { mapName, t } from './text'
import { communityCards, updateCount, compareVersion, authorizedJob, defaults, initialPresets, validArgs, observationPlan, type Action, type Args, type Outcome, copyDraft, initialPanel, type CommunityItem, type CommunityList,
  type CommunityPlan, type CommunityStart, type CommunityPanel, type CommunityRow, type CommunityState } from './communityModel'
import { CodexBlock, Dashboard } from './CommunityDashboard'
import { invalidField, type DashboardState } from './communityDashboardModel'

function key(row: CommunityRow) { return { source: row.source, digest: row.item.digest } }

function permission(item: CommunityItem, cap: string) {
  const task = ['task.patrol', 'task.daily', 'task.mail'].includes(cap)
  return t((task && item.capabilities.includes('workflow.add') ? 'community.planAccess.' : 'community.') + cap)
}

function Info({ item }: { item: CommunityItem }) {
  return <div className="community-info">
    <h3>{item.title} <small>v{item.version}</small></h3>
    <p>{item.description}</p>
    <small>{item.author} · {item.id} · {t('community.minimum', { version: item.minHost })}</small>
    <div className="community-caps">{!item.capabilities.length && <span>{t('community.noAccess')}</span>}{item.capabilities.map(cap => <span key={cap}>{permission(item, cap)}</span>)}</div>
  </div>
}

function PlanDetails({ plan }: { plan: CommunityPlan }) {
  if (plan.op === 'task.patrol') return <small>{t('community.planRoute', {
    map: mapName(plan.mapId), route: plan.routeId,
  })}</small>
  if (plan.op !== 'task.home') return <small>{t('community.planReward', { name: t(plan.op) })}</small>
  return <>
    <small>{t('task.home')} · {t('hub.' + plan.module)} · {plan.module === 'mill'
      ? t('community.planRecipe', { recipe: t('recipe.' + plan.recipe), quantity: plan.quantity })
      : t('community.planHatch')}</small>
    <small>{t(plan.revisit ? 'community.planRevisit' : 'community.planOnce')}</small>
  </>
}

type TaskProps = { start?: (job: CommunityStart) => Promise<void>; disabled?: string[]; locked?: boolean }

export function Panel({ panel, row, close, preview = false, calculate, workflow, start, disabled = [], locked }: TaskProps & {
  panel: CommunityPanel; row: CommunityRow; close: () => void; preview?: boolean
  workflow?: { name: string; enqueue: (jobs: Job[]) => boolean }
  calculate?: (action: Action, args: Args) => Outcome
}) {
  const { actions, view } = panel.program
  const [state, edit] = useState<CommunityState>(() => initialPanel(panel))
  const initial = useRef(state)
  const [draft, pick] = useState(0)
  const [entry, choose] = useState(Object.keys(actions)[0])
  const plans = panel.program.plans ?? []
  const [section, switchTo] = useState(view ? 'view' : entry ? 'action' : 'plans')
  const inView = section === 'view'
  const inAction = section === 'action'
  const [confirming, confirmPlan] = useState<string>()
  const [sets, change] = useState(() => initialPresets(panel))
  const [selected, select] = useState(0)
  const [revision, revise] = useState(panel.presetRevision ?? '')
  const [saved, markSaved] = useState(false)
  const [panelRevision, setPanelRevision] = useState(panel.revision ?? '')
  const [savedPanel, rememberPanel] = useState<CommunityState>()
  const [busy, wait] = useState(false)
  const [result, show] = useState<Outcome>()
  const observing = useRef(false)
  const pendingTask = useRef(false)
  useEffect(() => () => {
    if (observing.current || pendingTask.current) void request('communityCancel').catch(report)
  }, [])
  const drafts = state as number[][]
  const dashboard = view?.source === 'dashboard' ? view : undefined
  const board = state as DashboardState
  const issue = dashboard?.tabs.flatMap(tab => tab.blocks.filter(b => invalidField(b, board[b.key]))
    .map(block => ({ tab: tab.label, label: block.label })))[0]
  const applyLayers = dashboard?.layers.length && !preview
  const stale = !savedPanel && panel.state != null && initial.current !== panel.state
  const dirty = dashboard && state !== (savedPanel ?? initial.current)

  const action = actions[entry]
  const profiles = sets[entry] ?? []
  const args = profiles[selected]
  const plan = action && observationPlan(action, args)
  const readsScene = plan?.steps.length > 0
  const readsTask = plan?.results.length > 0
  const offersTask = plan?.chests.length > 0 || plan?.patrols.length > 0 || plan?.destinations.length > 0 || plan?.rewards.length > 0
  const offer = result?.patrol
  const reward = result?.reward
  const chests = result?.chests
  const kind = chests ? 'dailyChests' : reward?.category ?? 'patrol'
  const blocked = disabled.includes(kind)
  const presets = panel.program.presets
  const invalid = action && !validArgs(action, args)
  const invalidSets = Object.entries(sets).some(([k, list]) => list.some(s => !validArgs(actions[k], s)))
  function update(list: Args[], index = selected) {
    change({ ...sets, [entry]: list })
    select(index)
    markSaved(false)
    show(undefined)
  }
  function setArg(name: string, value: number | boolean) {
    update(profiles.map((v, i) => i === selected ? { ...v, [name]: value } : v))
  }
  async function submit(save = false) {
    if (busy || observing.current) return
    if (preview) {
      if (!save && canPreview && calculate) show(calculate(action, args))
      return
    }
    wait(true)
    try {
      if (inView) {
        const data = await request('community', { action: 'save', ...key(row), revision: panelRevision, state })
        if (!action && !dashboard) close()
        else if ('program' in data) { setPanelRevision(data.revision!); rememberPanel(state) }
      } else if (save) {
        const data = await request('community', { action: 'savePresets', ...key(row), revision, state: sets })
        if ('program' in data) { revise(data.presetRevision!); markSaved(true) }
      } else {
        observing.current = true
        show(undefined)
        const outcome = await request('communityRun', { ...key(row), entry, args })
        pendingTask.current = Boolean(outcome.patrol || outcome.reward || outcome.chests)
        show(outcome)
      }
    } catch (error) { report(error) }
    finally { observing.current = false; wait(false) }
  }
  async function confirmTask() {
    const token = chests?.token ?? reward?.token ?? offer?.token
    if (!start || !token || preview || busy || locked || blocked) return
    pendingTask.current = false
    wait(true)
    show(undefined)
    try { await start({ communityTask: token, kind }) }
    finally { wait(false) }
  }
  async function appendPlan(plan: CommunityPlan) {
    if (preview || !workflow || busy || locked || confirming !== plan.id) return
    wait(true)
    try {
      const data = await request('community', { action: 'authorizePlan', ...key(row), plan: plan.id })
      workflow.enqueue([authorizedJob(data, row, plan.id)])
    } catch (error) { report(error) }
    finally { confirmPlan(undefined); wait(false) }
  }
  const canPreview = inAction && !readsScene && !readsTask && !offersTask && calculate
  return <Dialog className="community-panel" title={row.item.title} close={close} busy={busy} focusBody footer={<>
    {busy && observing.current ? <button className="button" onClick={() => void request('communityCancel').catch(report)}>
      <Square size={14}/>{t('community.stop')}</button> : <>
      {inView && issue ? <small role="alert">{t('community.invalidField', issue)}</small> :
        inView && !preview && (stale || dirty) && <small role="status">
          {t(stale ? 'community.staleCodex' : 'community.unsaved')}</small>}
      {preview ? <small>{t(canPreview ? 'community.tryHint' : 'community.preview')}</small> :
        <button className="button" disabled={busy} onClick={close}>{t('common.close')}</button>}
      {inAction && presets && !preview && <button className="button" onClick={() => submit(true)} disabled={busy || invalidSets || saved}>
        {t(saved ? 'community.saved' : 'community.saveSets')}</button>}
      {section !== 'plans' && <button className="button primary" disabled={busy || locked || (preview && !canPreview) || (inView ? Boolean(issue) || savedPanel === state : invalid)}
        onClick={() => submit()}>{inView ? t(busy ? 'community.saving' : savedPanel === state ? 'community.panelSaved' :
          applyLayers ? 'community.saveApply' : 'community.save') :
        <><Play size={14}/>{t(offersTask ? 'community.prepare' : readsTask ? 'community.reviewTask' : readsScene ? 'community.run' : 'community.calculate')}</>}</button>}</>}
  </>}>
    {(Object.keys(actions).length + Number(Boolean(view)) + Number(plans.length > 0) > 1) && <div className="community-options">
      {view && <button aria-pressed={inView} disabled={busy} onClick={() => { confirmPlan(undefined); switchTo('view') }}>{t('community.panel')}</button>}
      {plans.length > 0 && <button aria-pressed={section === 'plans'} disabled={busy}
        onClick={() => switchTo('plans')}>{t('community.plans')}</button>}
      {Object.entries(actions).map(([id, a]) =>
        <button key={id} aria-pressed={inAction && id === entry} disabled={busy} onClick={() => {
          confirmPlan(undefined)
          switchTo('action')
          if (entry !== id) { choose(id); select(0); show(undefined) }
        }}>{a.label ?? id}</button>)}
    </div>}
    {section === 'plans' && <div className="stack">
      <h3>{t('community.plans')}</h3>
      <small>{t(preview ? 'community.planPreview' : 'community.planHint')}</small>
      {plans.map(plan => {
        const kind = plan.op.slice('task.'.length)
        const unavailable = disabled.includes(kind)
        return <section className="community-scenes" key={plan.id}>
          <strong>{plan.label}</strong>
          <PlanDetails plan={plan}/>
          {!preview && unavailable && <small>{t('community.rewardDisabled', { name: t(plan.op) })}</small>}
          {!preview && !unavailable && workflow && (confirming === plan.id ? <>
            <small>{t('community.planConfirm', { name: workflow.name })}</small>
            <div>
              <button className="button" disabled={busy} onClick={() => confirmPlan(undefined)}>{t('common.cancel')}</button>
              <button className="button primary" disabled={busy || locked} onClick={() => void appendPlan(plan)}>
                <ShieldCheck size={14}/>{t('community.planAdd')}</button>
            </div>
          </> : <button className="button" disabled={busy || locked}
            onClick={() => confirmPlan(plan.id)}>{t('community.planReview')}</button>)}
        </section>
      })}
    </div>}
    {inAction && <div className="stack">
      {!view && Object.keys(actions).length === 1 && action.label && <h3>{action.label}</h3>}
      {presets && <div className="community-options">
        {profiles.map((_, i) => <button key={i} aria-pressed={selected === i} disabled={busy}
          onClick={() => { select(i); show(undefined) }}>{t('community.set', { n: i + 1 })}</button>)}
        <button disabled={busy || profiles.length >= 8 || invalid} onClick={() => update([...profiles, { ...args }], profiles.length)}>
          <Copy size={14}/>{t('community.duplicate')}</button>
        <button disabled={busy || profiles.length === 1} onClick={() => update(profiles.filter((_, i) => i !== selected), 0)}>
          {t('common.remove')}</button>
        <button disabled={busy} onClick={() => update(profiles.map((v, i) => i === selected ? defaults(action) : v))}>
          {t('community.reset')}</button>
      </div>}
      <div className="community-form">{Object.entries(action.parameters).map(([name, p]) =>
        <label key={name}><span>{p.label}{p.type === 'integer' && <small>{p.min} – {p.max}</small>}</span>
          {p.type === 'integer' ? <input type="number" min={p.min} max={p.max} required disabled={busy}
            value={Number.isNaN(args[name]) ? '' : Number(args[name])} onChange={e => setArg(name, e.target.valueAsNumber)}/> :
            <input type="checkbox" checked={Boolean(args[name])} disabled={busy} onChange={e => setArg(name, e.target.checked)}/>}
        </label>)}</div>
      {invalidSets && <small role="alert">{t('community.invalidSets')}</small>}
      {readsTask && <section className="community-scenes">
        <strong>{t('community.task.read')}</strong>
        {plan.results.map(({ action, node, maxAgeSec }, i) => <small key={i}>{t('community.resultSource',
          { action: actions[action].label ?? action, node, seconds: maxAgeSec })}</small>)}
        <small>{t('community.sameArgs')}</small>
      </section>}
      {readsScene && <section className="community-scenes">
        <header><strong>{t('community.plan')}</strong>
          {!invalid && <small>{t('community.budget', { seconds: plan.budget / 1000 })}</small>}</header>
        {!invalid && plan.steps.map(([id, step]) => <div key={id}>
          <span>{step.pages.map(page => t('community.' + page)).join(' / ')}
            {step.nav && <small>{t('community.atlas', { map: mapName(step.nav.mapId), version: step.nav.mapVersion })}</small>}
            {step.nav?.target && <small>{t('community.target', step.nav.target)}</small>}
            {step.where && Object.entries(step.where).map(([name, value]) =>
              <small key={name}>{t(value ? 'community.seen' : 'community.unseen', { signal: t('community.signal.' + name) })}</small>)}
            {step.where?.enemyBar && <small>{t('community.enemyHint')}</small>}
          </span>
          <small>{t('community.confirmFrames', { frames: step.frames, seconds: step.ms / 1000, attempts: step.attempts })}</small>
        </div>)}
        <small>{t('community.passive')}</small>
      </section>}
      {offersTask && <section className="community-scenes">
        {plan.destinations.length > 0 && <strong>{t('community.nav.goto')}</strong>}
        {!invalid && plan.destinations.map(({ mapId, mapVersion, target }, i) => <small key={i}>
          {mapName(mapId)} v{mapVersion}{t('community.target', target)}</small>)}
        {plan.chests.map((c, i) => <strong key={i}>{mapName(c.mapId)} · {t('community.chestPlan', c)}</strong>)}
        {plan.patrols.length > 0 && <strong>{t('community.task.patrol')}</strong>}
        {plan.patrols.map(({ mapId, routeId }, i) => <small key={i}>{mapName(mapId)} · {routeId}</small>)}
        {plan.rewards.map((category, i) => <strong key={i}>{t('community.task.' + category)}</strong>)}
        {(plan.patrols.length > 0 || plan.destinations.length > 0) && disabled.includes('patrol') &&
          <small>{t('community.patrolDisabled')}</small>}
        {plan.rewards.filter(category => disabled.includes(category)).map((category, i) =>
          <small key={i}>{t('community.rewardDisabled', { name: t('task.' + category) })}</small>)}
        <small>{t('community.beforePatrol')}</small>
      </section>}
      {busy && observing.current && <output>{t('community.observing')}</output>}
      {result && <output className="community-output" data-status={result.status}>
        <strong>{t(offersTask && result.status === 'success' ? 'community.skipped' : 'community.' + result.status)}</strong>
        {result.observations?.length ? <ol className="community-trace">
          {result.observations.map((observation, i) => {
            if ('sourceNode' in observation) {
              const { action, sourceNode, task } = observation
              return <li key={i}>{actions[action].label ?? action} · {sourceNode} · {t('community.result.' + (task?.status ?? 'missing'))}
                {task && t('community.resultTime', { seconds: Math.ceil(task.durationMs / 1000), retry: task.retry })}
                {task?.received != null && <> · {t(task.received ? 'reward.received' : 'reward.none')}</>}
                {task?.skipped != null && t('community.skippedPoints', { count: task.skipped })}
              </li>
            }
            const { node, attempt, page, matched, location } = observation
            return <li key={i}>
            {t('community.trace', { node, attempt, result: location
              ? [mapName(location.mapId), t('community.xy', { x: location.x.toFixed(2), y: location.y.toFixed(2) }),
                  location.distanceM == null ? '' : t(matched ? 'community.inside' : 'community.outside',
                    { distance: location.distanceM.toFixed(2) })].filter(Boolean).join(' · ')
              : matched == null
              ? t(page ? 'community.' + page : 'community.timedOut') : t(matched ? 'community.match' : 'community.mismatch') })}
            </li>
          })}
        </ol> : null}
        <div>{Object.entries(result.values).map(([name, value]) => <span key={name}>
          {action.outputLabels?.[name] ?? name}
          <b>{typeof value === 'boolean' ? t(value ? 'community.yes' : 'community.no') : value}</b>
        </span>)}</div>
      </output>}
      {chests && !preview && <section className="community-scenes">
        <strong>{mapName(chests.mapId)} · {t('community.chestPlan', { limit: chests.limit, distanceCm: chests.distanceCm, fanDeg: chests.fanDeg })}</strong>
        <p>{t('community.chestNotice')}</p>
        <button type="button" className="button primary" disabled={!start || blocked || busy || locked}
          onClick={() => void confirmTask()}>{t(blocked ? 'community.chestDisabled' : 'community.confirmChests')}</button>
      </section>}
      {reward && !preview && <section className="community-scenes">
        <strong>{t('task.' + reward.category)}</strong>
        <p>{t('community.rewardNotice', { name: t('task.' + reward.category) })}</p>
        <button type="button" className="button primary" disabled={!start || blocked || busy || locked}
          onClick={() => void confirmTask()}>{t('community.confirmReward', { name: t('task.' + reward.category) })}</button>
      </section>}
      {offer && !preview && <section className="community-scenes">
        {offer.target ? <strong>{mapName(offer.mapId)} v{offer.mapVersion}{t('community.target', offer.target)}</strong> : <>
          <strong>{mapName(offer.mapId)} · {offer.name}</strong>
          <small>{offer.routeId} · {t('community.patrolPoints', { points: offer.points })} ·
            {t(offer.flight ? 'community.flight' : 'community.ground')} ·
            {t(offer.teleport ? 'community.teleport' : 'community.manualStart')}</small>
        </>}
        <p>{t(offer.target ? 'community.gotoNotice' : 'community.patrolNotice')}</p>
        <button type="button" className="button primary" disabled={!start || blocked || busy || locked}
          onClick={() => void confirmTask()}>{t(offer.target ? 'community.confirmGoto' : 'community.confirmPatrol')}</button>
      </section>}
    </div>}
    {view && <div hidden={!inView}>
      {view.source === 'dashboard' ? <Dashboard view={view} state={board} edit={edit}
        entries={panel.entries} preview={preview}/> :
      <div className="stack">{view.source === 'codex' ?
        <CodexBlock entries={panel.entries} preview={preview} watched={state as string[]} change={edit}
          options={view.filters} sort={view.sort}/> : <>
        <p>{t('community.draftHint')}</p>
        <div className="community-options">{drafts.map((_, i) => <button key={i} aria-pressed={draft === i}
          onClick={() => pick(i)}>{t('community.draft', { n: i + 1 })}</button>)}
          <button disabled={drafts.length >= 8} onClick={() => { edit(copyDraft(drafts, draft)); pick(drafts.length) }}>
            <Copy size={14}/>{t('community.copy')}</button>
          <button disabled={drafts.length === 1} onClick={() => { edit(drafts.filter((_, i) => i !== draft)); pick(0) }}>{t('common.remove')}</button>
        </div>
        <div className="community-cards">{view.groups.map((group, i) => <fieldset className="plugin-options" key={group}><legend>{group}</legend>
          {Array.from({ length: view.slots }, (_, j) => {
            const pos = i * view.slots + j
            return <label key={j}>{t('community.slot', { n: j + 1 })}
              <select value={drafts[draft][pos]} onChange={e => edit(drafts.map((d, n) => n !== draft ? d :
                d.map((v, k) => k === pos ? Number(e.target.value) : v)))}>
                <option value={0}>{t('community.empty')}</option>
                {view.choices.map((label, k) => <option key={label} value={k + 1}>{label}</option>)}
              </select></label>
          })}
        </fieldset>)}
        </div>
      </>}</div>}
    </div>}
  </Dialog>
}

export default function Community({ locked, start, disabled: disabledPlugins, workshop = false, focus }: TaskProps & { locked: boolean; workshop?: boolean; focus?: string }) {
  const { enqueue, openBoard, refreshBoards, browsePlugins, workflowLibrary: { data } } = useWorkspace()
  const active = data.plans.find(plan => plan.id === data.selected)
  const [term, search] = useState('')
  const [target, selectTarget] = useState('')
  const [checking, check] = useState(false)
  const [online, markOnline] = useState<boolean>()
  const [list, set] = useState<CommunityList>({ available: [], installed: [] })
  const [busy, wait] = useState(true)
  const [confirm, ask] = useState<{ row: CommunityRow; action: 'enable' | 'remove'; staged?: boolean }>()
  function cancel() {
    if (confirm?.staged) notify(t('community.staged'))
    ask(undefined)
  }
  const [open, display] = useState<{ row: CommunityRow; panel: CommunityPanel }>()
  useEffect(() => {
    let current = true
    async function load() {
      const local = await request('community', { action: 'list' })
      if (!current || !('installed' in local)) return
      set(local)
      if (locked || (!workshop && !local.installed.length)) return
      check(true)
      try {
        const latest = await request('community', { action: 'refresh' })
        if (!current || !('installed' in latest)) return
        accept(latest)
        if (focus) {
          // The public page can only select a verified catalog entry for display.
          const item = latest.available.find(p => p.digest === focus)
          if (item) selectTarget(item.id)
          else notify(t('community.catalogChanged'))
        }
      } catch (error) {
        if (current) {
          markOnline(false)
          if (!(error instanceof Error && error.message === 'community.offline')) report(error)
        }
      }
    }
    void load().catch(e => { if (current) report(e) }).finally(() => {
      if (current) { check(false); wait(false) }
    })
    return () => { current = false }
  }, [workshop, focus])
  function accept(data: CommunityList) {
    markOnline(true)
    set(data)
    refreshBoards(data.installed)
  }
  async function update(action: 'enable' | 'disable' | 'remove' | 'open' | 'download' | 'refresh' | 'import', row?: CommunityRow, from?: CommunityRow) {
    if (busy || locked) return
    wait(true)
    try {
      if (action === 'refresh' || action === 'download') {
        check(true)
        const latest = await request('community', { action: 'refresh' })
        if (!('installed' in latest)) return
        accept(latest)
        if (action === 'refresh') {
          notify(t('community.checked', { count: updateCount(latest) }))
          return
        }
        if (!latest.available.some(p => p.digest === row!.item.digest)) {
          notify(t('community.catalogChanged'))
          selectTarget('')
          return
        }
        check(false)
      }
      const data = from && row ? await request('community', { action: 'applyLayerUpdate', ...key(from), targetDigest: row.item.digest }) :
        action === 'import' ? await request('importCommunity') :
        await request('community', { action, ...key(row!) })
      if (data && 'program' in data) {
        if (row?.item.workspace && data.routes) await openBoard(row, data)
        else display({ row: row!, panel: data })
      } else if (data && 'installed' in data) {
        set(data)
        refreshBoards(data.installed)
        if (action === 'import' || action === 'download') {
          const added = data.installed.find(i => i.source === data.imported?.source && i.item.digest === data.imported.digest)
          if (action === 'import') { search(''); selectTarget('') }
          if (added && !added.enabled && !added.blocked) { ask({ row: added, action: 'enable', staged: true }); return }
          if (added?.enabled) notify(t('community.alreadyEnabled'))
        } else if (action === 'enable') {
          notify(t('community.activated', { title: row!.item.title, version: row!.item.version }))
        } else if (action === 'disable') notify(t('community.deactivated', { title: row!.item.title }))
        else if (action === 'remove') notify(t('community.removed', { version: row!.item.version }))
      }
      ask(undefined)
    } catch (error) {
      if (error instanceof Error && error.message === 'community.offline') {
        markOnline(false)
        if (!workshop) { browsePlugins(row?.item.digest); return }
      }
      report(error)
    } finally { check(false); wait(false) }
  }
  const disabled = busy || locked
  const previous = confirm?.action === 'enable' && list.installed.find(i =>
    i.enabled && i.item.id === confirm.row.item.id &&
    (i.source !== confirm.row.source || i.item.digest !== confirm.row.item.digest))
  const added = previous && confirm ? confirm.row.item.capabilities.filter(c => !previous.item.capabilities.includes(c)) : []
  const layers = previous && confirm && previous.source === confirm.row.source && !added.length && confirm.row.item.capabilities.includes('map.layer') &&
    previous.item.capabilities.length === confirm.row.item.capabilities.length &&
    previous.item.capabilities.every(c => ['map.layer', 'state.write', 'codex.read'].includes(c))
  const cards = communityCards(list).filter(card => workshop || card.current)
  const shown = cards.filter(card => {
    const item = card.current?.item ?? card.offer!
    return (!target || target === card.id) && [card.id, item.title, item.author, card.offer?.title, card.offer?.author]
      .join(' ').toLowerCase().includes(term.trim().toLowerCase())
  })
  function controls(row: CommunityRow) {
    return <div className="caption">
      <button className="button" disabled={disabled} onClick={() => ask({ row, action: 'remove' })}>{t('common.remove')}</button>
      {!row.blocked && <div className="h-stack">
        <button className="button" disabled={disabled} onClick={() => row.enabled ? update('disable', row) :
          ask({ row, action: 'enable' })}>{t(row.enabled ? 'community.disable' : 'community.enable')}</button>
        {row.enabled && <button className="button primary" disabled={disabled} onClick={() => update('open', row)}>{t('community.open')}</button>}
      </div>}
    </div>
  }
  return <section className="plugin-section stack community">
    <div className="caption"><h2>{t('community.title')}</h2>
      <div className="h-stack">
        {!workshop && <button className="button" disabled={busy} onClick={() => browsePlugins()}>{t('community.browse')}</button>}
        <button className="button" disabled={disabled} onClick={() => update('refresh')}>
          <RefreshCw size={14} className={checking ? 'spin' : ''}/>{t(checking ? 'community.checking' : workshop ? 'community.refresh' : 'community.check')}</button>
        <button className="button" disabled={disabled} onClick={() => update('import')}><FileArchive size={14}/>{t('community.import')}</button>
      </div></div>
    <p>{t('community.hint')}</p>
    {online === false && <p className="warning" role="alert">{t('community.notCurrent')}</p>}
    {(cards.length > 1 || term || target) && <div className="catalog-tools">
      <input type="search" aria-label={t('hub.pluginSearch')} placeholder={t('hub.pluginSearch')} value={term}
        onChange={e => { search(e.target.value); selectTarget('') }}/>
      {(target || term) && <button className="link" onClick={() => { selectTarget(''); search('') }}>{t('community.showAll')}</button>}
    </div>}
    <div className="plugin-grid">
      {!shown.length && <small role="status">{t(busy ? 'community.loading' : term || target ? 'hub.pluginNoMatch' :
        workshop ? 'community.noItems' : 'community.noInstalled')}</small>}
      {shown.map(({ id, current, history, download, newer, offer }) =>
        <section className="panel panel-section stack" key={id}>
          <div className="caption">
            <small>{t('community.' + (current?.source ?? 'hub'))}</small>
            {current && <small>{t(current.blocked ? 'workshop.blocked' : current.enabled ? 'plugins.on' : 'plugins.off')}</small>}
          </div>
          <Info item={current?.item ?? download!}/>
          {current && offer && online && !current.blocked && <small className="tag">
            {t(current.item.digest === offer.digest ? 'community.latest' : 'community.offered', { version: offer.version })}</small>}
          {current && controls(current)}
          {download && <button className="button primary" disabled={disabled} onClick={() =>
            update('download', { item: download, source: 'hub', enabled: false, blocked: false })}>
            {!current || current.blocked ? t('community.install', { version: download.version }) :
              t(download.version === current.item.version ? 'community.sameVersion' : 'community.update',
                { version: download.version })}</button>}
          {newer && !download && <button className="button" disabled={disabled} onClick={() => ask({ row: newer, action: 'enable' })}>
            {t('community.useVersion', { version: newer.item.version })}</button>}
          {history.length > 0 && <details className="community-versions">
            <summary>{t('community.history', { count: history.length, digest: current!.item.digest.slice(0, 8) })}</summary>
            {history.map(row => <div className="stack" key={row.source + row.item.digest}>
              <small>{row.item.title} · v{row.item.version} · {row.item.digest.slice(0, 8)}</small>
              <small>{t('community.' + row.source)} · {t(row.blocked ? 'workshop.blocked' : row.enabled ? 'plugins.on' : 'plugins.off')}</small>
              {controls(row)}
            </div>)}
          </details>}
        </section>)}
    </div>
    {confirm && <Dialog title={t('community.' + confirm.action)} close={cancel} busy={busy} footer={<>
      <button className="button" disabled={busy} onClick={cancel}>{t('common.cancel')}</button>
      {layers && previous && <button className="button" disabled={disabled} onClick={() => update('enable', confirm.row, previous)}>
        {t('community.applyLayerUpdate')}</button>}
      <button className="button primary" disabled={disabled} onClick={() => update(confirm.action, confirm.row)}>
        {confirm.action === 'enable' && <ShieldCheck size={15}/>}{t(previous ? 'board.update' : 'community.' + confirm.action)}</button></>}>
      <div className="stack"><strong>{t('community.' + confirm.row.source)}</strong><Info item={confirm.row.item}/>
        {previous && <p>{t('community.switch', { old: previous.item.version, next: confirm.row.item.version })}</p>}
        {previous && previous.source !== confirm.row.source &&
          <strong className="danger">{t('community.sourceChange', { old: t('community.' + previous.source) })}</strong>}
        {previous && compareVersion(previous.item.version, confirm.row.item.version) > 0 &&
          <strong className="danger">{t('community.rollback')}</strong>}
        {layers && <p>{t('community.applyLayerUpdateHint')}</p>}
        {added.length > 0 && <strong className="danger">{t('community.additional', {
          permissions: added.map(c => permission(confirm.row.item, c)).join('、'),
        })}</strong>}
        <small className="community-hash">{confirm.row.item.digest}</small><p>{t('community.' + confirm.action + 'Hint')}</p></div>
    </Dialog>}
    {open && <Panel key={open.row.source + open.row.item.digest} {...open}
      workflow={active && { name: active.name, enqueue }} locked={locked} start={start} disabled={disabledPlugins} close={() => display(undefined)}/>}
  </section>
}
