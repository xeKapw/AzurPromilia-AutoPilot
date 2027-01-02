import { PluginScreen } from './PluginScreen'
import { useState } from 'react'
import { ArrowDown, ArrowUp, ArrowUpDown, Star } from 'lucide-react'
import { mapName, t } from './text'
import { codexCards, toggleFilter, type Filter } from './communityModel'
import { invalidField, layerFrame, layerGroups, moveItem, tableRows, toggleItem,
  type Block, type DashboardState, type DashboardView, type Layer, type Sort } from './communityDashboardModel'
import type { CodexEntry } from './model'

type Context = { entries?: CodexEntry[]; preview: boolean }
const allFilters: Filter[] = ['unowned', 'owned', 'unreached', 'needStarBond', 'variant', 'normal', 'watched']

export function CodexBlock({ entries = [], preview, watched, change, options = allFilters, sort }: Context & {
  watched: string[]; change: (ids: string[]) => void; options?: Filter[]; sort?: string
}) {
  const [query, search] = useState('')
  const [filters, filter] = useState<Filter[]>([])
  const [order, orderBy] = useState('id')
  const cards = codexCards(entries, watched, query, filters, sort ?? order)
  return <>
    <div className="community-options">
      <input type="search" value={query} aria-label={t('community.search')}
        placeholder={t('community.search')} onChange={e => search(e.target.value)}/>
      {!sort && <select aria-label={t('community.order')} value={order} onChange={e => orderBy(e.target.value)}>
        {['id', 'name', 'missing'].map(id => <option key={id} value={id}>{t('community.order.' + id)}</option>)}
      </select>}
      <small>{t('community.stats', { count: cards.length, total: entries.length, watched: watched.length })}</small>
    </div>
    <div className="community-options">{options.map(f => <button key={f} aria-pressed={filters.includes(f)}
      onClick={() => filter(toggleFilter(filters, f))}>{t('community.' + f)}</button>)}</div>
    {!entries.some(r => r.owned || r.skillCount) && <p>{t('community.emptyCodex')}</p>}
    {!cards.length && <p>{t('community.noResults')}</p>}
    <div className="community-cards">{cards.map(r => <button key={r.id} aria-pressed={watched.includes(r.id)}
      onClick={() => change(toggleItem(watched, r.id))}>
      <img loading="lazy" src={preview ? r.image : 'https://atlas.next.invalid/codex/' + encodeURIComponent(r.image)} alt=""/>
      <span>{r.name}<small>{r.id} · {r.element}</small>
        <small>{t('community.progress', { skill: r.skillCount, goal: r.skillGoal, left: r.starBondRemaining })}</small></span>
      <Star size={16} fill={watched.includes(r.id) ? 'currentColor' : 'none'}/>
    </button>)}</div>
  </>
}

function TableBlock({ columns, rows, label }: Pick<Extract<Block, { kind: 'table' }>, 'label' | 'columns' | 'rows'>) {
  const [query, search] = useState('')
  const [sort, order] = useState<Sort>()
  const visible = tableRows(rows, query, sort)
  return <>
    <div className="community-options">
      <input type="search" value={query} aria-label={t('community.findRows')}
        placeholder={t('community.findRows')} onChange={e => search(e.target.value)}/>
      <small>{t('community.rows', { count: visible.length, total: rows.length })}</small>
    </div>
    <div className="cd-scroll"><table aria-label={label}>
      <thead><tr>{columns.map((name, column) => {
        const active = sort?.column === column
        const Icon = !active ? ArrowUpDown : sort.descending ? ArrowDown : ArrowUp
        return <th key={column} scope="col" aria-sort={!active ? 'none' : sort.descending ? 'descending' : 'ascending'}>
          <button onClick={() => order(active && sort.descending ? undefined : { column, descending: active })}>
            {name}<Icon size={14}/></button>
        </th>
      })}</tr></thead>
      <tbody>{visible.map((row, i) => <tr key={i}>{row.map((cell, j) => <td key={j}>{cell}</td>)}</tr>)}</tbody>
    </table></div>
    {!visible.length && <p>{t('community.noResults')}</p>}
  </>
}

function Atlas({ layers, ids, change }: { layers: Layer[]; ids: string[]; change: (ids: string[]) => void }) {
  const { unit, viewBox } = layerFrame(layers)
  const title = mapName(layers[0].mapId) + ' · v' + layers[0].mapVersion
  return <div className="cd-atlas">
    <strong>{title}</strong>
    <svg role="img" aria-label={title} viewBox={viewBox} strokeLinejoin="round" strokeLinecap="round">
      {[false, true].map(active => layers.filter(l => ids.includes(l.id) === active).map(layer => {
        const points = layer.points.join(' ')
        return <g key={layer.id} fill={layer.color} stroke={layer.color} strokeWidth={unit} opacity={active ? 1 : .35}>
          <title>{layer.label}</title>
          {layer.kind === 'pins' ? layer.points.map(([x, y], i) =>
            <circle key={i} cx={x} cy={y} r={unit * 1.6} stroke="white" strokeWidth={unit * .35}/>) :
            layer.kind === 'area' ? <polygon points={points} fillOpacity=".25"/> :
              <polyline points={points} fill="none"/>}
        </g>
      }))}
    </svg>
    <div className="cd-scroll">{layers.map(layer => <label key={layer.id} className="cd-row">
      <input type="checkbox" checked={ids.includes(layer.id)} onChange={() => change(toggleItem(ids, layer.id))}/>
      <i style={{ backgroundColor: layer.color }}/><span>{layer.label}</span>
      <small>{t('community.layerPoints', { kind: t('community.layer.' + layer.kind), count: layer.points.length })}</small>
    </label>)}</div>
  </div>
}

type Props = Context & { view: DashboardView; state: DashboardState; edit: (state: DashboardState) => void }

function Content({ block, view, state, edit, entries, preview }: Props & { block: Block }) {
  const { key, label } = block
  const value = state[key]
  const change = (next: DashboardState[string]) => edit({ ...state, [key]: next })
  const invalid = invalidField(block, value)
  switch (block.kind) {
    case 'note': return <p>{block.text}</p>
    case 'table': return <TableBlock label={label} columns={block.columns} rows={block.rows}/>
    case 'toggle': return <input type="checkbox" role="switch" checked={Boolean(value)}
      aria-label={label} onChange={e => change(e.target.checked)}/>
    case 'number': return <>
      <input type="number" min={block.min} max={block.max} required aria-label={label} aria-invalid={invalid}
        value={Number.isNaN(value) ? '' : Number(value)} onChange={e => change(e.target.valueAsNumber)}/>
      <small>{t('community.integerRange', { min: block.min, max: block.max })}</small>
    </>
    case 'text': return <>
      <input type="text" value={String(value)} aria-label={label} aria-invalid={invalid} onChange={e => change(e.target.value)}/>
      <small>{[...String(value)].length} / 80 {invalid && t('community.textLimit')}</small>
    </>
    case 'select': return <select aria-label={label} value={Number(value)} onChange={e => change(Number(e.target.value))}>
      {block.choices.map((choice, i) => <option key={i} value={i}>{choice}</option>)}</select>
    case 'codex': return <CodexBlock entries={entries} preview={preview} watched={value as string[]} change={change}/>
    case 'map': {
      const ids = value as string[]
      return <>
        <strong>{t('community.segments', { count: ids.length, total: view.layers.length })}</strong>
        <small>{t(preview ? 'community.layerPreview' : 'community.layerHint')}</small>
        {layerGroups(view.layers).map(group => <Atlas key={group[0].id} layers={group} ids={ids} change={change}/>)}
      </>
    }
    case 'checklist': {
      const checked = value as number[]
      return <>
        <small>{t('community.checklistProgress', { count: checked.length, total: block.choices.length })}</small>
        <progress aria-label={label} value={checked.length} max={block.choices.length}/>
        <div className="cd-scroll">{block.choices.map((choice, i) => <label key={i} className="cd-row">
          <input type="checkbox" checked={checked.includes(i)} onChange={() => change(toggleItem(checked, i))}/>
          <span>{choice}</span></label>)}</div>
      </>
    }
    case 'queue': {
      const queue = value as number[]
      return <div className="cd-scroll">{queue.map((id, i) => {
        const name = block.choices[id]
        return <div className="cd-row" key={id}>
          <small>{i + 1}</small><span>{name}</span>
          <button className="icon-button" aria-label={t('community.up', { name })} disabled={!i}
            onClick={() => change(moveItem(queue, i, i - 1))}><ArrowUp size={15}/></button>
          <button className="icon-button" aria-label={t('community.down', { name })} disabled={i === queue.length - 1}
            onClick={() => change(moveItem(queue, i, i + 1))}><ArrowDown size={15}/></button>
        </div>
      })}</div>
    }
  }
}

export function Dashboard(props: Props) {
  const [tab, select] = useState(0)
  const { tabs } = props.view
  const { blocks, screen } = tabs[tab]
  const fields = blocks.map(block => <section key={block.key} className={'cd-block cd-' + block.kind}>
    <h3>{block.label}</h3><Content {...props} block={block}/>
  </section>)
  const values = Object.fromEntries(blocks.map(block => {
    const value = props.state[block.key]
    return [block.key, Array.isArray(value) ? value.length :
      block.kind === 'select' ? block.choices[Number(value)] :
      block.kind === 'note' ? block.text : block.kind === 'table' ? block.rows.length :
      typeof value === 'boolean' ? (value ? '✓' : '–') : Number.isNaN(value) ? '' : value]
  }))
  return <div className="community-dashboard stack">
    <style>{styles}</style>
    <div className="community-options">{tabs.map(({ label, blocks }, i) =>
      <button key={i} aria-pressed={i === tab} onClick={() => select(i)}>{label}
        {blocks.some(b => invalidField(b, props.state[b.key])) && <b className="danger">!</b>}</button>)}</div>
    {screen ? <PluginScreen key={tab} rows={screen} visible={new Set()} data={values}
      widgets={Object.fromEntries(blocks.map((block, i) => ['field:' + block.key, fields[i]]))}/> : fields}
  </div>
}

// The offline esbuild entry bundles JS only. Keep these scoped rules with the component.
const styles = `
.community-dashboard { overflow-wrap:anywhere }
.community-dashboard .community-options { align-items:center }
.community-dashboard small { color:var(--sub); font-size:12px }
.community-dashboard .community-options button[aria-pressed=true] { background:var(--active) }
.cd-block { display:grid; grid-template-columns:minmax(0,1fr); gap:10px; border:1px solid var(--stroke);
  border-radius:var(--control); padding:14px; min-width:0 }
.cd-block h3, .cd-block p { font-size:14px; margin:0; line-height:1.55 }
.cd-block :is(input,select,progress) { max-width:100% }
.cd-block progress { width:100%; height:8px; accent-color:var(--accent) }
.cd-block input[aria-invalid=true] { border-color:var(--red) }
.cd-toggle, .cd-text, .cd-number, .cd-select { grid-template-columns:minmax(0,1fr) minmax(0,1fr); align-items:center }
.cd-toggle input { justify-self:end }
.cd-block > input[aria-invalid] + small { grid-column:1/-1; text-align:right }
.cd-block > input[aria-invalid=true] + small { color:var(--red) }
.cd-scroll, .cd-codex .community-cards { overflow:auto; max-height:42vh }
.cd-scroll table { width:100%; border-collapse:collapse; text-align:left; font-size:13px }
.cd-scroll th { position:sticky; top:0; background:var(--muted) }
.cd-scroll th button { display:flex; align-items:center; gap:6px; width:100%; text-align:left }
.cd-scroll th svg { flex:none }
.cd-scroll th:not([aria-sort=none]) { color:var(--green-text) }
.cd-scroll td, .cd-scroll th { min-width:8em; max-width:22em; padding:9px; border-bottom:1px solid var(--stroke) }
.cd-row { display:flex; gap:10px; align-items:center; padding:7px; border-bottom:1px solid var(--stroke) }
.cd-row:hover, .cd-scroll tbody tr:hover { background:var(--wash) }
.cd-row span { flex:1 }
.cd-row small { max-width:34% }
.cd-row i { width:12px; height:12px; border-radius:3px; border:1px solid var(--edge) }
.cd-atlas { display:grid; gap:10px; grid-template-columns:minmax(0,1fr) minmax(0,1fr); align-items:start }
.cd-atlas strong { grid-column:1/-1; font-size:13px }
.cd-atlas svg { width:100%; height:clamp(155px,32vh,290px); background:#243343; border-radius:var(--control) }
.cd-atlas .cd-scroll { max-height:clamp(155px,32vh,290px) }
@media (max-width:620px) {
  .cd-atlas, .cd-text, .cd-number, .cd-select { grid-template-columns:minmax(0,1fr) }
}
`
