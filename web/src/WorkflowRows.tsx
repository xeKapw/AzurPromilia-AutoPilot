import { HomeSettings } from './HomeSettings'
import { FarmOptions } from './FarmOptions'
import { useEffect, useState } from 'react'
import { request } from './bridge'
import type { DailyChestsPlan } from './model'
import { FarmShinyRecords, useFoundEvents } from './FarmShinyRecords'
import { GitBranch, Sparkles, Swords, ArrowDown, ArrowUp, ChevronDown, Hourglass, Compass, Copy, Egg, Factory, Gift, Mail, MapPinned, Package, Power, Repeat2, Sprout, Trash2 } from 'lucide-react'
import { Variables } from './Variables'
import { DragHandle } from './DragHandle'
import { mapName, t } from './text'
import { useWorkspace } from './workspace'
import { copy, insert, levelNames, packLabel, patrolSelection, revisitModules, utilityKinds, worldLevels, worldMaps, type Row } from './workflowPlan'

export const icons = { condition: GitBranch, farm: Swords, farm_shiny: Sparkles, patrol: Compass, loop: Repeat2, wait: Hourglass, daily: Gift, mail: Mail, home: Factory, harvest: Sprout, smelt: Factory, mill: Factory, hatch: Egg, egg: Egg, dailyChests: Package, worldLevel: MapPinned, shutdown: Power }
type Props = {
  list: Row[]; set: (list: Row[]) => void; open: string[]; toggle: (id: string) => void
  locked: boolean; current?: string; pick: (id: string) => void; out?: (item: Row, position?: number, nest?: number) => void
}
export function Settings({ r, patch, direct, compact, startOne }: {
  direct?: boolean; compact?: boolean; r: Row; patch: (edit: Partial<Row>) => void; startOne?: (item: Row) => void
}) {
  const { patrol, farmShiny, go, home, configure } = useWorkspace()
  const lines = r.kind === 'patrol' ? patrolSelection(r, patrol.routes, patrol.checked) : []
  const lineName = (id: string) => farmShiny.routes.find(s => s.id === id)?.name
  // Special kibo found on the lines of the farm batch. An open record holds its line until it is settled.
  const records = useFoundEvents()
  const loop = r.kind === 'loop'
  function number(field: 'repeats' | 'seconds' | 'gap' | 'rounds' | 'quantity' | 'intervalSec', min: number, max: number, key = 'wf.' + field) {
    return <label>{t(key)}<input type="number" min={min} max={max} defaultValue={r[field] ?? min}
      onBlur={e => {
        const value = Math.min(max, Math.max(min, Math.trunc(Number(e.target.value))))
        e.target.value = String(value)
        if (r[field] !== value) patch({ [field]: value })
      }} /></label>
  }
  function check(field: 'skip' | 'confirm' | 'resume' | 'high' | 'rescan' | 'autoVisit', key: string) {
    return <label><input type="checkbox" checked={!!r[field]} onChange={() => patch({ [field]: !r[field] })} />{t(key)}</label>
  }
  if (r.kind === 'shutdown') return <>{number('seconds', 15, 300, 'wf.powerDelay')}<small>{t('wf.powerHint')}</small></>
  const schedule = <>
    {number('repeats', 1, loop ? 999 : 99, loop ? 'wf.loopRounds' : 'wf.repeats')}
    {number('gap', 0, 3600, loop ? 'wf.loopGap' : 'wf.gap')}
    {!loop && check('skip', 'wf.skip')}
  </>
  return <>
    {r.kind === 'patrol' && <>
      <select aria-label={t('wf.map')} value={r.map || ''} onChange={e => patch({ map: e.target.value, route: '' })}>
        <option value="">{t('wf.anyMap')}</option>
        {home?.atlases.map(a => <option key={a.id} value={a.id}>{mapName(a.id)}</option>)}
      </select>
      <select aria-label={t('task.route')} value={r.route} onChange={e => patch({ route: e.target.value })}>
        <option value="">{t('wf.fromMap')}</option>
        {r.route && !lines.length && <option disabled value={r.route}>{t('queue.missing')}</option>}
        {r.route && lines[0]?.previewOnly && <option disabled value={r.route}>{lines[0].name} · {t(lines[0].previewReason ?? 'route.previewOnly')}</option>}
        {patrol.routes.filter(s => !s.previewOnly && (!r.map || r.map === s.mapId)).map(s => <option key={s.id} value={s.id}>{mapName(s.mapId)} · {s.name}</option>)}
      </select>
      <button onClick={() => go('map')}>{t('wf.configure')}</button>
      <button onClick={() => configure('map')}>{t('wf.settings')}</button>{number('rounds', 0, 999)}
      {r.route && check('resume', 'task.resume')}{check('confirm', 'wf.confirmPatrol')}
      {r.route && r.resume && <small className="wf-hint">{t('patrol.resumeHint')}</small>}
      {!r.route && <small className="wf-hint">{t('wf.patrolHint')} {t(r.skip ? 'wf.skipRange' : 'wf.stopRange',
        { n: lines.length })}</small>}
    </>}
    {r.kind === 'farm' && <>
      {!direct && <label><input type="checkbox" checked={!!r.sharedFarm}
        onChange={e => patch({ sharedFarm: e.target.checked })}/>{t('farm.sharedFarm')}</label>}
      <FarmOptions direct={direct} r={r} patch={patch} />
      {number('seconds', 1, 600, 'farm.limit')}{number('rounds', 1, 999, 'task.rounds')}
      <small>{t('farm.help')}</small>
    </>}
    {r.kind === 'home' && r.home && <HomeSettings r={r} patch={patch} startOne={startOne} />}
    {r.kind === 'farm_shiny' && (r.lines ? <>
      <small className="wf-hint">{r.lines.map(id => lineName(id) || t('queue.missing')).join(' → ')}</small>
      {number('rounds', 1, 999, 'task.rounds')}{number('intervalSec', 0, 86400, 'wf.loopGap')}
      <small className="wf-hint">{t('farmShiny.cooldownHint')}</small>
    </> : r.sourcePack ? <small>{t('pack.routeUnavailable')}</small> : <>
      <select aria-label={t('wf.map')} value={r.map || ''} onChange={e => patch({ map: e.target.value })}>
        <option value="">{t('wf.anyFarmShinyMap')}</option>
        {home?.atlases.map(a => <option key={a.id} value={a.id}>{mapName(a.id)}</option>)}
      </select>
      <select aria-label={t('wf.loopSource')} value={r.loopSource ?? 'task'}
        onChange={e => patch({ loopSource: e.target.value as 'task' | 'workflow' })}>
        <option value="task">{t('wf.loopOwn')}</option>
        <option value="workflow">{t('wf.loopWorkflow')}</option>
      </select>
      <small className="wf-hint">{(r.loopSource ?? 'task') === 'task' ? t('wf.loopOwnHint') : t('wf.loopWorkflowHint')}</small>
    </>)}
    {r.kind === 'farm_shiny' && <>
      <button onClick={() => go('farm_shiny')}>{t('wf.configureFarmShiny')}</button>
      <FarmShinyRecords records={records} limit={4} lineName={lineName} />
    </>}
    {r.kind === 'egg' && <>
      <label>{t('atlas.title')}<select value={r.map || 'sprout-valley'}
        onChange={e => patch({ map: e.target.value, targets: undefined })}>
        {home?.atlases.map(a => <option key={a.id} value={a.id}>{mapName(a.id)}</option>)}
      </select></label>
      {check('rescan', 'egg.suspect')}
      {r.targets ? <button className="link" onClick={() => patch({ targets: undefined })}>
        {t('egg.dynamic', { n: r.targets.length })}</button> : <small>{t('egg.auto')}</small>}
    </>}
    {r.kind === 'dailyChests' && check('resume', 'dailyChests.resume')}
    {r.kind === 'worldLevel' && <>
      <label>{t('wf.map')}<select value={r.map} onChange={e => {
        const map = e.target.value
        patch({ map, quantity: worldLevels(map).includes(r.quantity) ? r.quantity : 1 })
      }}>
        {worldMaps.map(id => <option key={id} value={id}>{mapName(id)}</option>)}
      </select></label>
      <label>{t('worldLevel.target')}<select value={r.quantity} onChange={e => patch({ quantity: Number(e.target.value) })}>
        {worldLevels(r.map).map(n => <option key={n} value={n}>{levelNames[n - 1]}</option>)}
      </select></label>
    </>}
    {r.kind !== 'egg' && r.kind !== 'worldLevel' && !r.millUntilEmpty && utilityKinds.some(kind => kind === r.kind) && number('rounds', 1, 999, 'task.rounds')}
    {r.kind === 'wait' && number('seconds', 1, 86400)}
    {direct ? null : compact ? <details>
      <summary>{r.repeats === 1 && !r.gap && !r.skip ? t('tools.advanced') :
        [t('wf.times', { n: r.repeats }), r.gap ? t('wf.interval', { n: r.gap }) : '', r.skip ? t('wf.skip') : ''].filter(Boolean).join(' · ')}</summary>
      {schedule}
    </details> : schedule}
  </>
}
export function WorkflowRows(props: Props) {
  const { list, set, open, toggle, locked, current, pick, out } = props
  const { home, patrol, farmShiny } = useWorkspace()
  const [chests, setChests] = useState<DailyChestsPlan[]>([])
  const mapsKey = JSON.stringify([...new Set(list.filter(r => r.kind === 'dailyChests' && r.route)
    .map(r => r.map || home?.atlas.id || ''))])
  useEffect(() => {
    let live = true
    const ids: string[] = JSON.parse(mapsKey)
    if (ids.length) void Promise.all(ids.map(mapId => request('dailyChestsPlan', { mapId })))
      .then(plans => { if (live) setChests(plans) }, () => { if (live) setChests([]) })
    return () => { live = false }
  }, [mapsKey])
  const count = list.filter(s => s.kind !== 'shutdown').length
  function move(from: number, to: number) {
    const next = list.slice()
    next.splice(to, 0, ...next.splice(from, 1))
    set(next)
  }
  function summary(r: Row) {
    const chestMap = r.map || home?.atlas.id
    const route = patrol.routes.find(s => s.id === r.route)
    const routes = patrol.checked.filter(s => !r.map || r.map === s.mapId)
    const maps = [...new Set(routes.map(s => mapName(s.mapId)))].join('、') || mapName(r.map || home?.atlas.id)
    const detail = r.kind === 'loop' ? t('wf.children', { n: r.body.filter(s => s.enabled).length, total: r.body.length, rounds: r.repeats })
      : r.kind === 'wait' || r.kind === 'shutdown' ? t('wf.duration', { n: r.seconds })
      : r.kind === 'patrol' ? [r.route ? route?.name || t('queue.missing') : t('wf.fromMap'), r.route ? mapName(route?.mapId) : maps,
        !r.route && t('wf.routes', { n: routes.length }), t('task.roundCount', { n: r.rounds || (r.route ? 1 : patrol.rounds) }),
        r.confirm && t('wf.confirmPatrol')].filter(Boolean).join(' · ')
      : r.kind === 'egg' ? mapName(r.map || 'sprout-valley') + ' · ' + (r.targets ? t('egg.fixed', { n: r.targets.length }) : t('egg.auto'))
      : r.kind === 'worldLevel' ? mapName(r.map) + ' · ' + levelNames[r.quantity - 1]
      : r.kind === 'dailyChests' && (r.route || r.map) ? [mapName(chestMap),
        chests.find(p => p.mapId === chestMap)?.segments.find(s => s.id === r.route)?.title || r.route || t('dailyChests.all')].join(' · ')
      : r.kind === 'farm_shiny' && r.lines ? t('wf.routes', { n: r.lines.length })
      : r.kind === 'farm_shiny' && r.sourcePack ? t('pack.routeUnavailable')
      : r.kind === 'farm_shiny' ? [r.map ? mapName(r.map) : t('wf.anyFarmShinyMap'),
        t('wf.farmShinyLines', { n: farmShiny.checked.filter(s => !r.map || r.map === s.mapId).length }),
        t((r.loopSource ?? 'task') === 'task' ? 'wf.loopOwnShort' : 'wf.loopWorkflowShort')].join(' · ')
      : r.kind === 'home' ? [r.rescan && t('hub.scan'), r.home?.harvest && t('hub.harvest'),
        ...r.home?.modules.map(m => t('hub.' + m) + (revisitModules(r.home!).includes(m) ? ` (${t('hub.repeat')})` : '')) ?? []].filter(Boolean).join(' · ') : ''
    return [detail, r.kind !== 'patrol' && r.rounds > 1 && t('task.roundCount', { n: r.rounds }), r.kind !== 'loop' && r.repeats > 1 && t('wf.times', { n: r.repeats }),
      r.gap > 0 && t('wf.interval', { n: r.gap }), r.skip && t('wf.skip'), packLabel(r.sourcePack)].filter(Boolean).join(' · ')
  }
  return <div data-sort-list="" className="wf-list">{list.map((r, i) => {
    const Glyph = icons[r.kind]
    const branch = r.kind === 'condition', loop = r.kind === 'loop', power = r.kind === 'shutdown', shown = open.includes(r.id)
    const title = t('task.' + r.kind)
    const text = summary(r)
    function patch(changes: Partial<Row>) { set(list.map(s => s === r ? { ...s, ...changes } : s)) }
    return <article key={r.id} data-preview-route={r.route || undefined} data-sort-row={power ? undefined : i} id={'wf-' + r.id}
      className={'wf-row' + (loop || branch ? ' wf-loop' : '') + (current === r.id ? ' wf-current' : '')}>
      <div className="wf-line">
        {power ? <span className="wf-pin" title={t('wf.fixed')} /> :
          <DragHandle index={i} count={count} label={title} disabled={locked} onMove={move}
            onExit={out && ((position, nest) => out(r, position, nest))}
            onNest={loop || out ? undefined : target => set(insert(list.filter(s => s !== r), r, list[target].id))} />}
        <input type="checkbox" checked={r.enabled} disabled={locked} aria-label={t('wf.enable', { n: i + 1 })} onChange={() => patch({ enabled: !r.enabled })} />
        <button className="wf-summary" aria-expanded={shown} style={{ opacity: r.enabled ? 1 : .5 }} onClick={() => toggle(r.id)}>
          <Glyph /><b>{title}</b><small title={text}>{text}</small><ChevronDown />
        </button>
      </div>
      {shown && <fieldset disabled={locked}>
        {!branch && <Settings r={r} patch={patch} />}
        {!loop && !power && <Variables r={r} patch={patch} />}
        <div className="wf-actions">
          {out ? <button onClick={() => out(r)}>{t('wf.out')}</button>
            : !loop && !power && list.some(s => s.kind === 'loop') && <select value="" aria-label={t('wf.in')}
              onChange={e => set(insert(list.filter(s => s !== r), r, e.target.value))}>
              <option disabled value="">{t('wf.in')}</option>
              {list.map((s, j) => s.kind === 'loop' && <option key={s.id} value={s.id}>{j + 1} · {summary(s)}</option>)}
            </select>}
          {!power && <>
            <button disabled={!i} title={t('wf.previous')} onClick={() => move(i, i - 1)}><ArrowUp /></button>
            <button disabled={i === count - 1} title={t('wf.next')} onClick={() => move(i, i + 1)}><ArrowDown /></button>
            <button title={t('wf.duplicate')} onClick={() => set([...list.slice(0, i + 1), copy(r), ...list.slice(i + 1)])}><Copy /></button>
          </>}
          <button title={t(loop ? 'wf.dissolve' : 'common.delete')} onClick={() => set(list.flatMap(s => s === r ? branch ? [] : r.body : [s]))}>
            <Trash2 />{loop && t('wf.dissolve')}</button>
        </div>
      </fieldset>}
      {branch && (['body','alternate'] as const).map(side => <div key={side} className="wf-body">
        <b>{t(side === 'body' ? 'var.then' : 'var.other')}</b>
        <WorkflowRows {...props} list={r[side] ?? []} set={items => patch({ [side]: items })}
          out={item => {
            const next = list.map(s => s === r ? { ...s, [side]: r[side]?.filter(c => c !== item) } : s)
            next.splice(i+1,0,item)
            set(next)
          }} />
        <button disabled={locked} onClick={() => pick(side === 'body' ? r.id : 'else:'+r.id)}>↳ {t('var.addStep')}</button>
      </div>)}
      {loop && <div data-sort-inside="" className="wf-body"><WorkflowRows {...props} list={r.body} set={body => patch({ body })}
        out={(item, position = i + 1, nest = -1) => {
          const next = list.map(s => s === r ? { ...r, body: r.body.filter(c => c !== item) } : s)
          if (nest >= 0) set(insert(next, item, next[nest].id))
          else {
            next.splice(position, 0, item)
            set(next)
          }
        }} />
        <button disabled={locked} onClick={() => pick(r.id)}>↳ {t('wf.inside')}</button></div>}
    </article>
  })}</div>
}
