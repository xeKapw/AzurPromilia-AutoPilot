import { useState } from 'react'
import { ArrowDown, ArrowUp, ArrowUpDown, BookMarked, ChevronRight, Eye, ListOrdered, Play, Plus, RotateCcw } from 'lucide-react'
import { desktop, useActive, useSnapshot, useTaskActive } from './bridge'
import { Progress, StateTag } from './Jobs'
import { icons, Settings } from './WorkflowRows'
import { compile, copy, insert, row, switchWorldMap, utilityKinds, valid, type Row } from './workflowPlan'
import { useWorkspace } from './workspace'
import { t } from './text'
import { replaceSlots } from './map/routeOrder'
import { DragHandle } from './DragHandle'
import { Dialog, IconButton, report, useAction } from './ui'
import './plugins.css'
import './tools.css'
import RouteConverter from './RouteConverter'
import OverlayTool from './OverlayTool'

type Tool = Exclude<typeof utilityKinds[number], 'dailyChests' | 'egg'>
const toolUtilityKinds = utilityKinds.filter((k): k is Tool => k !== 'dailyChests' && k !== 'egg')

const toolKinds = ['convert', 'overlay', ...toolUtilityKinds] as const
type ToolKind = typeof toolKinds[number]
const toolName = (kind: ToolKind) => t((kind === 'daily' || kind === 'mail' ? 'tools.' : 'task.') + kind)
const orderKey = 'apap.tools.order'
function loadOrder(): ToolKind[] {
  try {
    const ids = (localStorage.getItem(orderKey) ?? '').split(',')
    if (ids.join() === ['overlay', 'convert', ...toolUtilityKinds].join()) return [...toolKinds]
    const known = ids.filter((id): id is ToolKind => toolKinds.some(k => k === id))
    return [...new Set([...known, ...toolKinds])]
  } catch { return [...toolKinds] }
}

function ToolOrder({ order, close, save }: {
  order: ToolKind[]; close: () => void; save: (next: ToolKind[]) => void
}) {
  const { disabledPlugins } = useWorkspace()
  const [draft, setDraft] = useState(order)
  const visible = draft.filter(k => !disabledPlugins.includes(k))
  function move(from: number, to: number) {
    const next = [...visible]
    next.splice(to, 0, ...next.splice(from, 1))
    // 只替换启用中的工具，重新启用时仍在原来的位置。
    setDraft(replaceSlots(draft, next))
  }
  return <div className="tool-order">
    <Dialog title={t('tools.order')} close={close} footer={<>
      <button className="link h-stack" onClick={() => setDraft([...toolKinds])}><RotateCcw size={14}/>{t('tools.default')}</button>
      <span className="fill"/>
      <button className="button" onClick={close}>{t('common.cancel')}</button>
      <button className="button primary" onClick={() => save(draft)}>{t('tools.apply')}</button>
    </>}>
      <div data-sort-list className="tool-order-list">
        {visible.map((kind, i) => {
          const label = toolName(kind)
          return <div className="h-stack" key={kind} data-sort-row={i}>
            <DragHandle label={label} index={i} count={visible.length} onMove={move}/>
            <small>{i + 1}</small><b className="fill">{label}</b>
            <IconButton icon={ArrowUp} label={t('common.up') + ' · ' + label}
              disabled={!i} onClick={() => move(i, i - 1)}/>
            <IconButton icon={ArrowDown} label={t('common.down') + ' · ' + label}
              disabled={i === visible.length - 1} onClick={() => move(i, i + 1)}/>
          </div>
        })}
      </div>
    </Dialog>
  </div>
}

function ObserveDuel({ disabled, observe }: { disabled: boolean; observe: () => void }) {
  const active = useActive()
  return <button className="link h-stack duel-observe" disabled={!desktop || active || disabled} onClick={observe}
    title={t('duel.observe.hint')} aria-description={t('duel.observe.hint')}>
    <Eye size={15} />{t('duel.observe.start')}
  </button>
}

function ToolCard({ kind, locked }: { kind: Tool; locked: boolean }) {
  const { go, start, storePlans, workflowLibrary, setPluginFocus } = useWorkspace()
  const { run, busy } = useAction()
  const storage = 'apap.options.' + kind
  const name = toolName(kind)
  const Icon = icons[kind]
  const [{ levels, ...draft }, edit] = useState<Row & { levels?: Record<string, number> }>(() => {
    try {
      const saved = JSON.parse(localStorage.getItem(storage) || 'null')
      if (saved?.kind === kind && valid({ plans: [{ id: kind, name, rows: [saved] }], selected: kind })) return saved
    } catch { /* Use the default options. */ }
    return row(kind)
  })
  function patch(change: Partial<Row>) {
    const next = kind === 'worldLevel' && change.map ? switchWorldMap(draft, change.map, levels)
      : { ...draft, ...change, levels }
    edit(next)
    try { localStorage.setItem(storage, JSON.stringify(next)) } catch { /* Session only. */ }
  }
  function add() {
    const { plans, selected } = workflowLibrary.data
    const item = copy(draft)
    const issue = storePlans({ plans: plans.map(p => p.id === selected ? { ...p, rows: insert(p.rows, item) } : p), selected })
    if (issue) report(new Error(issue))
    setPluginFocus(item.id)
    go('workflow')
  }
  function startOne(item: Row, mode: 'normal' | 'immediate') {
    void run(async () => {
      const { jobs, workflow } = compile({ id: 'tools.' + kind, name: t('task.' + kind), rows: [item] }, [], '')
      if (kind === 'home' && mode === 'immediate') jobs[0].category = mode
      await start(jobs, workflow)
    })
  }
  return <section className={'panel tool-card task-card' + (kind === 'home' ? ' hud-card' : '')} aria-label={name}>
    <header className="h-stack">
      <span className="tool-icon"><Icon size={21} /></span>
      <div><h2>{name}</h2>{kind !== 'duel' && <p>{t('wf.hint.' + kind)}</p>}</div>
      {kind === 'duel' && <ObserveDuel disabled={locked || busy} observe={() => void run(() => start([
        { plugin: 'duel', category: 'observe', routeId: '', rounds: 1, resume: false, quantity: 1 },
      ]))} />}
    </header>
    <fieldset className="plugin-options" disabled={locked || busy} aria-label={name}>
      <Settings r={draft} patch={patch} compact startOne={item => startOne(item, 'immediate')} />
    </fieldset>
    {kind === 'home' && <div className="tool-actions">
      {['now','refresh'].map(action => <button className="button" key={action} disabled={!desktop || locked || busy}
        onClick={() => startOne({ ...row('home'), rescan: action === 'refresh', home: { ...draft.home!, modules: [], harvest: action === 'now', repeat: false } }, 'immediate')}>
        {t('hub.' + action)}</button>)}
    </div>}
    <div className="tool-actions">
      <button className="button" disabled={locked || busy} onClick={add}
        aria-label={t('tools.addNamed', { name })}><Plus size={15} />{t('farm.queue')}</button>
      <button className="button primary" disabled={!desktop || locked || busy} onClick={() => startOne(draft, 'normal')}
        aria-label={t('tools.runNamed', { name })}><Play size={14} fill="currentColor" />{t('tools.run')}</button>
    </div>
  </section>
}

function ToolProgress() {
  const data = useSnapshot()
  if (!data || !(data.workflow ? data.workflow.plan.startsWith('tools.') : data.plugin === 'rewards' || data.readOnly)) return null
  return <div className="panel tool-progress">
    <StateTag snapshot={data} />
    <Progress data={data} />
    {data.plugin === 'rewards' && <small>{t(data.status)}</small>}
  </div>
}

export default function Tools() {
  const { disabledPlugins, workflowLibrary, go, starting, setHistory } = useWorkspace()
  const [order, setOrder] = useState(loadOrder)
  const [sorting, setSorting] = useState(false)
  function saveOrder(next: ToolKind[]) {
    setOrder(next)
    setSorting(false)
    try { localStorage.setItem(orderKey, next.join(',')) }
    catch { report(new Error('tools.orderFailed')) }
  }
  const locked = useTaskActive() || starting
  const { plans, selected } = workflowLibrary.data
  const plan = plans.find(p => p.id === selected)!
  return <div className="page page-scroll tools-page">
    <div className="caption">
      <button className="tool-plan h-stack" onClick={() => go('workflow')}>
        <ListOrdered size={17} /><small>{t('tools.plan')}</small><b className="line">{plan.name}</b><ChevronRight size={15} />
      </button>
      <span className="fill"/>
      <button className="button compact" onClick={() => setSorting(true)}><ArrowUpDown size={15}/>{t('tools.order')}</button>
      <button className="button compact" onClick={() => setHistory('history', 'other')}><BookMarked size={15} />{t('farm.records')}</button>
    </div>
    {sorting && <ToolOrder order={order} close={() => setSorting(false)} save={saveOrder} />}
    <ToolProgress />
    {locked && <small role="status">{t('tools.locked')}</small>}
    <div className="tool-grid">
      {order.filter(k => !disabledPlugins.includes(k)).map(kind => kind === 'overlay' ? <OverlayTool key={kind}/> : kind === 'convert'
        ? <RouteConverter key={kind} locked={locked} />
        : <ToolCard key={kind} kind={kind} locked={locked} />)}
    </div>
  </div>
}
