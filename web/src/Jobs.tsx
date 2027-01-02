import { useRelief } from './map/TerrainMap'
import { Activity, ChevronRight, FileInput, Scan } from 'lucide-react'
import { desktop, request, useSnapshot } from './bridge'
import type { Snapshot } from './model'
import { elapsed, pointLabel, pointXY, t } from './text'
import { Caption, Fact, notify, useAction } from './ui'
import { useWorkspace } from './workspace'
import './jobs.css'

export function ImportRoute({ onImported, short = false }: {
  onImported?: (id: string) => void; short?: boolean
}) {
  const { refreshRoutes } = useWorkspace()
  const { busy, run } = useAction()
  const click = () => run(async () => {
    const next = await request('importRoute', {})
    if (!next) return
    await refreshRoutes(next.id)
    onImported?.(next.id)
    notify(t('editor.imported'))
  })
  return <button className="button" disabled={!desktop || busy} onClick={click} title={t('editor.import')}>
    <FileInput size={15} />{t(short ? 'editor.importShort' : 'editor.import')}</button>
}

function NestTimes({ data }: { data?: Snapshot }) {
  const local = (date: string) => new Date(date).toLocaleString(undefined, { month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit' })
  return <>{data?.nests?.map(p => <small key={p.number}>{t('home.nestTime', {
    n: p.number, total: p.ends ? elapsed(p.seconds.reduce((a, b) => a + b, 0) * 1000) : t('home.unknownTime'),
    ends: p.ends ? local(p.ends) : t('home.unknownTime'), visit: local(p.visit),
  })}<br />{t('home.slotTimes', { slots: p.seconds.map(s => s > 0 ? elapsed(s * 1000) : t('home.unknownTime')).join(' / ') || '—' })}</small>)}</>
}

export function StateTag({ snapshot }: { snapshot?: Snapshot }) {
  if (!snapshot) return <span className="tag">{t('shell.preview')}</span>
  const state = snapshot.state
  if (state === 'done' && snapshot.status === 'task.partial') {
    return <span className="tag warning"><i className="dot paused" />{t(snapshot.status)}</span>
  }
  return <span className={'tag' + (state === 'running' || state === 'done' ? ' good' : '')}>
    <i className={'dot ' + state} />{t('task.' + state)}
  </span>
}

function RejoinNotice({ data }: { data: Snapshot }) {
  const manual = data.status.startsWith('nav.returnManual')
  const anchor = data.rejoin?.at(-1)
  if (!manual && data.status !== 'nav.returnPoint' && data.rejoinHeight == null) return null
  return <section className={manual ? 'warning' : undefined}>
    {manual && <div role="status">{t(data.status)}</div>}
    {!!data.rejoinAreas?.length && <div>{t('nav.returnAreas')}</div>}
    {anchor && <div>{t('nav.returnPoint')} · {pointXY(anchor)}</div>}
    {data.rejoinHeight != null && <strong>{t('height.rejoin')} {t('unit.m', { n: data.rejoinHeight.toFixed(1) })}</strong>}
  </section>
}

export function HeightReadout({ data }: { data: Snapshot }) {
  const h = data.heightObservation
  const chest = h ? h.model === 'chest' : data.plugin === 'daily-chests'
  if (!['patrol', 'daily-chests', 'farm', 'farm_shiny'].includes(data.plugin)) return <RejoinNotice data={data}/>
  const empty = t('common.empty')
  const measure = (value?: number | null, unit = 'unit.m') =>
    value == null ? empty : t(unit, { n: value.toFixed(1) })
  const reading = (label: string, value: string) =>
    <small><span>{t(label)}</span><strong>{value}</strong></small>
  return <>
    <RejoinNotice data={data}/>
    <section className="height-observation">
      <header><b>{t('height.title')}</b><small>{h ? t('patrol.' + h.model) : empty}</small></header>
      <div className="height-values">
        {reading('patrol.estimatedZ', measure(h?.z))}
        {reading('height.target', measure(h?.targetZ))}
        {reading('kibo.altitude', measure(h?.groundZ))}
        {reading('patrol.estimatedAgl', measure(h?.agl))}
        {chest && <>
          {reading('height.actionStart', measure(h?.actionStartZ))}
          {reading('height.actionEnd', measure(h?.actionEndZ))}
        </>}
        {reading(chest ? 'height.actionDelta' : 'patrol.deltaZ', measure(h?.deltaZ))}
        {reading('height.remaining', measure(h?.remaining))}
        {chest ? reading('height.actionDuration', h && h.actionMs > 0 ? elapsed(h.actionMs) : empty)
          : reading('patrol.verticalSpeed', measure(h?.verticalSpeed, 'unit.mps'))}
        {reading('height.panel', h?.effectivePanel?.toFixed(1) ?? empty)}
        {!chest && reading('height.measured', measure(h?.measuredZ))}
        {reading('height.source', h?.speedSource ? t('height.' + h.speedSource) : empty)}
      </div>
    </section>
  </>
}

function DuelReadout({ data }: { data: Snapshot }) {
  const observed = data.pageCurrent ? data.duelObservation : null
  const read = (value: number) => value < 0 ? t('common.unknown') : value
  return <div className="run-progress">
    <b>{t('duel.observe.title')}</b>
    <small>{t(data.status)} · {t(data.pageCurrent ? data.page : 'vision.pending')}</small>
    {observed && <>
      {data.page === 'ap.duelBattle' && <>
        <small>{t('duel.observe.field', { active: read(observed.active), energy: read(observed.energy), hand: read(observed.hand) })}</small>
        <small>{t('duel.observe.evidence', { bars: read(observed.bars), reserve: read(observed.reserve), rings: read(observed.rings) })}</small>
        <small>{t('duel.observe.health', {
          hp: observed.hp < 0 ? t('common.unknown') : observed.hp + '%',
          lead: t(observed.lead > 0 ? 'duel.observe.ahead' : observed.lead < 0 ? 'duel.observe.behind' : 'duel.observe.noLead'),
          weak: observed.weak > 0 ? observed.weak : t('common.empty'),
        })}</small>
      </>}
      <small>{t('duel.observe.decision', { reason: t(observed.reason) })}
        {observed.card && ' · ' + t('duel.observe.card.' + observed.card)}</small>
    </>}
  </div>
}

export function Progress({ data, preview = false, view = 'full' }: {
  data: Snapshot; preview?: boolean; view?: 'full' | 'home' | 'patrol'
}) {
  if (data.plugin === 'duel' && data.readOnly) return <DuelReadout data={data} />
  const current = Math.min(data.goalIndex, data.goalCount)
  const home = view === 'home'
  const remaining = data.remainingSeconds && ['farm.waiting', 'farm.routeWait', 'farm.respawn'].includes(data.status)
    ? t('farm.remaining', { sec: data.remainingSeconds }) : ''
  const height = data.heightObservation
  const panel = height?.speedSource === 'estimate' ? height.effectivePanel : null
  const target = data.target && current < data.goalCount
    ? t('task.pointNumber', { n: current + 1 }) + ' · ' + pointXY(data.target) : undefined
  const route = preview && (data.plugin === 'patrol' || data.plugin === 'farm') ? data.routeId : undefined
  return <div className="run-progress" data-preview-route={route} tabIndex={route ? 0 : undefined}>
    <div className="caption">
      <b className="line fill" title={data.routeName}>{data.routeName || t(data.plugin === 'daily-chests' ? 'task.dailyChests' : 'task.' + data.plugin)}</b>
      {view !== 'full' && panel != null && panel > 0 && <small className="mount-speed">
        {t('height.mountSpeed', { n: Math.round(panel) })}
      </small>}
      {data.rounds > 0 && <small>{t('task.roundInfo', { n: data.round, all: data.rounds })}</small>}
      {data.rounds === 0 && data.round > 0 && <small>{t('task.roundInfo', { n: data.round, all: '∞' })}</small>}
    </div>
    {data.plugin === 'home' && <small>{t('home.count', { n: data.completedActions ?? 0 })}{!home && ' · ' + t(data.status)}</small>}
    {data.plugin === 'home' && data.millProgress && <small>
      {data.millProgress.recipe != null && t('recipe.' + data.millProgress.recipe) + ' · '}
      {t('home.millProgress', { n: data.millProgress.completed, all: data.millProgress.total, slots: data.millProgress.occupied })}
    </small>}
    {data.plugin === 'farm' && <small>{t('farm.confirmedCount', { n:data.completedActions ?? 0 })}{!home && !data.status.startsWith('nav.returnManual') && ' · ' + t(data.status)}
      {remaining}
    </small>}
    {data.plugin === 'farm_shiny' && !data.status.startsWith('nav.returnManual') && (!home || remaining) &&
      <small>{!home && t(data.status)}{remaining}</small>}
    {data.plugin === 'egg' && <small>{t('egg.collected', { n: data.completedActions ?? 0 })}{!home && ' · ' + t(data.status)}</small>}
    {!home && data.plugin === 'worldLevel' && <small>{t(data.status)}</small>}
    {data.plugin === 'duel' && <small>{t('duel.played', { n: data.completedActions ?? 0 })}{!home && ' · ' + t(data.status)}</small>}
    {data.plugin === 'home' && !!data.nests?.length && <NestTimes data={data} />}
    {data.goalCount > 0 && <div className="h-stack" title={home ? target : undefined}>
      <progress aria-label={t('task.progress')} className="fill" value={current} max={data.goalCount} />
      <span>{t('unit.range', { current, total: data.goalCount })}</span>
    </div>}
    {!home && target && <small>{target}</small>}
    {view === 'full' ? <HeightReadout data={data}/> : <RejoinNotice data={data}/>}
  </div>
}
export function Frame({ snapshot }: { snapshot?: Snapshot }) {
  const { home } = useWorkspace()
  const source = snapshot?.preview?.startsWith('data:image/jpeg;base64,') ? snapshot.preview : ''
  const enabled = home?.settings.showPreview !== false
  return <div className={'frame' + (enabled && source ? ' loaded' : '')}>
    {enabled && source ? <>
      <img src={source} alt={t('task.currentFrame')} />
      {snapshot && snapshot.frameAgeMs >= 0 &&
        <span>{t('task.age', { duration: elapsed(snapshot.frameAgeMs) })}</span>}
    </> : <><Scan size={20} /><span>{t(enabled ? 'task.noFrame' : 'task.frameOff')}</span></>}
  </div>
}
export function RuntimePanel() {
  const relief = useRelief()
  const data = useSnapshot()
  const { go } = useWorkspace()
  return <section className="panel-section stack">
    <Caption side={<StateTag snapshot={data} />}>{t('task.live')}</Caption>
    {data && data.plugin && <Progress data={data} />}
    <div className="stat-grid">
      {!(data?.plugin && data.status.startsWith('nav.returnManual')) &&
        <Fact label={t('task.status')}>{data && t(data.status)}</Fact>}
      <Fact label={t('task.screen')}>{data && t(data.pageCurrent ? data.page : 'vision.pending')}</Fact>
      {data?.pageCurrent && data.overlay && <Fact label={t('task.overlay')}>{t(data.overlay)}</Fact>}
      <Fact label={t('task.pose')}>{pointLabel(data?.pose, relief)}</Fact>
    </div>
    <div className="stack compact-stack">
      <span className="label">{t('task.currentFrame')}</span>
      <Frame snapshot={data} />
    </div>
    <button className="link" onClick={() => go('diagnostics')}>
      <Activity size={15} />{t('nav.diagnostics')}<ChevronRight size={14} />
    </button>
  </section>
}
