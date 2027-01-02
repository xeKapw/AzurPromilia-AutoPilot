import { HomeSettings } from './HomeSettings'
import { DuelSettings, duelSummary } from './DuelSettings'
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
import { Dialog } from './ui'
import { farmLoopSummary, WorkflowLoop, WorkflowRoutes } from './WorkflowRoutes'
import { copy, defaultKiboWhitelist, flatten, fixedRoutes, insert, levelNames, packLabel, revisitModules, routeIssue, utilityKinds, workflowSelection, worldLevels, worldMaps, type Row } from './workflowPlan'

export const icons = { condition: GitBranch, farm: Swords, farm_shiny: Sparkles, patrol: Compass, loop: Repeat2, wait: Hourglass, daily: Gift, mail: Mail, home: Factory, harvest: Sprout, smelt: Factory, mill: Factory, hatch: Egg, egg: Egg, dailyChests: Package, worldLevel: MapPinned, duel: Swords, kiboRelease: Sparkles, shutdown: Power }
type Props = {
  list: Row[]; set: (list: Row[]) => void; open: string[]; toggle: (id: string) => void
  editTask: (item: Row) => void
  locked: boolean; current?: string; pick: (id: string) => void; out?: (item: Row, position?: number, nest?: number) => void
}
// Share the current catalogue among expanded rows on the same map. Keep only the segment ID in the plan.
function useChestPlans(maps: string[]) {
  const key = JSON.stringify([...new Set(maps)])
  const [plans, setPlans] = useState<Record<string, DailyChestsPlan | null>>({})
  useEffect(() => {
    let live = true
    const ids: string[] = JSON.parse(key)
    for (const mapId of ids) void request('dailyChestsPlan', { mapId }).catch(() => null).then(plan => {
      if (live) setPlans(old => ({ ...old, [mapId]: plan }))
    })
    return () => { live = false }
  }, [key])
  return plans
}
export function WorkflowTaskDialog({ item, adding, close, save }: {
  item: Row; adding: boolean; close: () => void; save: (r: Row) => void
}) {
  const { farmShiny, patrol, home } = useWorkspace()
  const [draft, setDraft] = useState<Row>(() => {
    if (item.kind !== 'patrol' && item.kind !== 'farm_shiny') return item
    if (adding) return { ...item, routeIds: [], rounds: 1, ...(item.kind === 'farm_shiny' && { loopSource: 'custom' }) }
    if (item.lines) return { ...item, lines: undefined, routeIds: item.lines, loopSource: 'custom', map: undefined }
    if (item.route) return { ...item, route: '', routeIds: [item.route], map: undefined, rounds: item.rounds || 1 }
    return item
  })
  const map = draft.map || home?.atlas.id
  const chests = useChestPlans(draft.kind === 'dailyChests' && map ? [map] : [])
  const shiny = draft.kind === 'farm_shiny'
  const issue = (shiny || draft.kind === 'patrol') && (routeIssue(draft, shiny ? farmShiny.catalog : patrol.catalog)
    || shiny && draft.loopSource === 'custom' && !draft.rounds && 'wf.specifyRounds')
  return <Dialog title={t(adding ? 'wf.addTitle' : 'wf.editTitle', { name: t('task.' + draft.kind) })}
    className="wf-task-dialog" focusBody close={close} footer={<>
      {issue && <small role="status">{t(issue)}</small>}
      <button className="button" onClick={close}>{t('common.cancel')}</button>
      <button className="button primary" disabled={!!issue} onClick={() => save(draft)}>{t(adding ? 'wf.add' : 'common.apply')}</button>
    </>}>
    <fieldset><Settings r={draft} patch={edit => setDraft(old => ({ ...old, ...edit }))} configuring
      chest={map ? chests[map] : undefined} /></fieldset>
  </Dialog>
}

function millSummary(r: Row) {
  return r.community && r.home?.modules.includes('mill') ? t('recipe.' + r.recipes[0]) + ' × ' + r.quantity : ''
}

export function Settings({ r, patch, direct, compact, startOne, configuring, editTask, chest }: {
  direct?: boolean; compact?: boolean; r: Row; patch: (edit: Partial<Row>) => void; startOne?: (item: Row) => void
  configuring?: boolean; editTask?: (item: Row) => void; chest?: DailyChestsPlan | null
}) {
  const { patrol, farmShiny, go, home, configure } = useWorkspace()
  const routeTask = r.kind === 'patrol' || r.kind === 'farm_shiny'
  const page = r.kind === 'patrol' ? patrol : farmShiny
  const lineName = (id: string) => farmShiny.catalog.find(s => s.id === id)?.name
  // Special kibo found on the lines of the farm batch. An open record holds its line until it is settled.
  const records = useFoundEvents(r.kind === 'farm_shiny' && !configuring)
  const loop = r.kind === 'loop'
  function number(field: 'repeats' | 'seconds' | 'gap' | 'rounds' | 'quantity' | 'intervalSec', min: number, max: number, key = 'wf.' + field) {
    return <label key={key}>{t(key)}<input type="number" min={min} max={max} defaultValue={r[field] ?? min}
      onBlur={e => {
        const value = Math.min(max, Math.max(min, Math.trunc(Number(e.target.value))))
        e.target.value = String(value)
        if (r[field] !== value) patch({ [field]: value })
      }} /></label>
  }
  function check(field: 'skip' | 'confirm' | 'resume' | 'high' | 'rescan' | 'autoVisit', key: string) {
    return <label><input type="checkbox" checked={!!r[field]} onChange={() => patch({ [field]: !r[field] })} />{t(key)}</label>
  }
  if (r.community) return <>
    <small>{[t('community.flowReadonly'), r.community.id, r.community.version, r.community.plan, millSummary(r)].filter(Boolean).join(' · ')}</small>
    {check('skip', 'wf.skip')}
  </>
  if (r.kind === 'shutdown') return <>{number('seconds', 15, 300, 'wf.powerDelay')}<small>{t('wf.powerHint')}</small></>
  if (routeTask && !r.sourcePack && !configuring) {
    const lines = workflowSelection(r, page.catalog, page.checked)
    const selected = new Set(lines.map(s => s.id))
    const issue = routeIssue(r, page.catalog)
    return <>
      <button className="wf-configure" onClick={() => editTask?.(r)}>{t('wf.configureTask')}</button>
      {r.kind === 'patrol' ? <>
        <button onClick={() => go('map')}>{t('wf.configure')}</button>
        <button onClick={() => configure('map')}>{t('wf.settings')}</button>
      </> : <button onClick={() => go('farm_shiny')}>{t('wf.configureFarmShiny')}</button>}
      {issue && <span className="warning">{t(issue)}</span>}
      <small className="wf-hint wf-linked-lines">{lines.map(s => s.name).join(' · ') || t('wf.none')}</small>
      {r.kind === 'farm_shiny' && <FarmShinyRecords records={{ ...records, events: records.events.filter(e => selected.has(e.line)) }}
        limit={4} lineName={lineName} />}
    </>
  }
  const schedule = <>
    {number('repeats', 1, loop ? 999 : 99, loop ? 'wf.loopRounds' : 'wf.repeats')}
    {number('gap', 0, 3600, loop ? 'wf.loopGap' : 'wf.gap')}
    {!loop && check('skip', 'wf.skip')}
    {r.kind === 'duel' && <small className="duel-schedule">{t('duel.schedule')}{t(r.skip ? 'duel.schedule.skip' : 'duel.schedule.stop')}</small>}
  </>
  return <>
    {routeTask && !r.sourcePack && <><WorkflowRoutes r={r} patch={patch} /><WorkflowLoop r={r} patch={patch} number={number} /></>}
    {r.kind === 'patrol' && r.sourcePack && <>{number('rounds', 0, 999)}
      {check('resume', 'task.resume')}{check('confirm', 'wf.confirmPatrol')}</>}
    {r.kind === 'farm' && <>
      {!direct && <label><input type="checkbox" checked={!!r.sharedFarm}
        onChange={e => patch({ sharedFarm: e.target.checked })}/>{t('farm.sharedFarm')}</label>}
      <FarmOptions direct={direct} r={r} patch={patch} />
      {number('seconds', 1, 600, 'farm.limit')}{number('rounds', 1, 999, 'task.rounds')}
      <small>{t('farm.help')}</small>
    </>}
    {r.kind === 'home' && r.home && <HomeSettings r={r} patch={patch} startOne={startOne} />}
    {r.kind === 'farm_shiny' && r.sourcePack && (r.lines ? <>
      <small className="wf-hint">{r.lines.map(id => lineName(id) || t('queue.missing')).join(' → ')}</small>
      {number('rounds', 1, 999, 'task.rounds')}{number('intervalSec', 0, 86400, 'wf.loopGap')}
      <small className="wf-hint">{t('farmShiny.cooldownHint')}</small>
    </> : <small>{t('pack.routeUnavailable')}</small>)}
    {r.kind === 'farm_shiny' && r.sourcePack && <>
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
    {r.kind === 'dailyChests' && <>
      {!r.sourcePack && <>
        <label>{t('wf.map')}<select value={r.map ?? ''} onChange={e => patch({ map: e.target.value || undefined, route: '' })}>
          <option value="">{t('wf.activeMap')}</option>
          {home?.atlases.map(a => <option key={a.id} value={a.id}>{mapName(a.id)}</option>)}
        </select></label>
        <label>{t('wf.chestSegment')}<select value={r.route} disabled={!chest && !r.route} onChange={e => patch({ route: e.target.value,
          map: e.target.value ? chest?.mapId : r.map })}>
          <option value="">{t('dailyChests.all')}</option>
          {r.route && !chest?.segments.some(s => s.id === r.route) && <option disabled value={r.route}>{r.route}</option>}
          {chest?.segments.map(s => <option key={s.id} value={s.id}>{s.title}</option>)}
        </select></label>
        {!chest ? <small>{t(chest === null ? 'wf.chestLoadFailed' : 'common.loading')}</small> :
          !chest.segments.length && <small>{t('dailyChests.empty')}</small>}
      </>}
      {check('resume', 'dailyChests.resume')}
    </>}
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
    {r.kind === 'duel' && <DuelSettings r={r} patch={patch} number={number} compact={compact} />}
    {r.kind !== 'egg' && r.kind !== 'worldLevel' && r.kind !== 'duel' && !r.millUntilEmpty && utilityKinds.some(kind => kind === r.kind) && number('rounds', 1, 999, 'task.rounds')}
    {r.kind === 'kiboRelease' && (
      <div className="field-wide" style={{ display: 'flex', flexDirection: 'column', gap: 6, width: '100%' }}>
        <label style={{ display: 'flex', gap: 6, alignItems: 'center', flexWrap: 'wrap' }}>
          <span>{t('kiboRelease.whitelist')}</span>
          <input
            type="text"
            placeholder={t('kiboRelease.whitelistPlaceholder')}
            style={{ flex: 1, minWidth: 180 }}
            onKeyDown={e => {
              if (e.key !== 'Enter') return
              e.preventDefault()
              const raw = e.currentTarget.value
              const added = raw.split(/[,，]/).map(s => s.trim()).filter(Boolean)
              if (!added.length) return
              const next = [...new Set([...(r.targets ?? []), ...added])].slice(0, 128)
              patch({ targets: next.length ? next : undefined })
              e.currentTarget.value = ''
            }}
          />
          <button
            type="button"
            onClick={e => {
              const input = e.currentTarget.previousElementSibling as HTMLInputElement | null
              if (!input) return
              const added = input.value.split(/[,，]/).map(s => s.trim()).filter(Boolean)
              if (!added.length) return
              const next = [...new Set([...(r.targets ?? []), ...added])].slice(0, 128)
              patch({ targets: next.length ? next : undefined })
              input.value = ''
            }}
          >{t('kiboRelease.add')}</button>
          <button
            type="button"
            onClick={() => {
              const next = [...new Set([...defaultKiboWhitelist, ...(r.targets ?? [])])].slice(0, 128)
              patch({ targets: next })
            }}
          >{t('kiboRelease.restoreDefault')}</button>
        </label>
        {!!r.targets?.length && (
          <div style={{ display: 'flex', flexWrap: 'wrap', gap: 6 }}>
            {r.targets.map(name => (
              <span key={name} style={{ display: 'inline-flex', alignItems: 'center', gap: 4, padding: '2px 8px', borderRadius: 999, border: '1px solid currentColor', fontSize: 12 }}>
                {name}
                <button
                  type="button"
                  aria-label={t('kiboRelease.remove') + ' ' + name}
                  style={{ padding: '0 2px', border: 0, background: 'transparent', cursor: 'pointer' }}
                  onClick={() => {
                    const next = (r.targets ?? []).filter(x => x !== name)
                    patch({ targets: next.length ? next : undefined })
                  }}
                >×</button>
              </span>
            ))}
          </div>
        )}
      </div>
    )}
    {r.kind === 'wait' && number('seconds', 1, 86400)}
    {direct ? null : compact || configuring && r.kind !== 'wait' && r.loopSource !== 'workflow' ? <details className="wf-schedule">
      <summary>{r.repeats === 1 && !r.gap && !r.skip ? t(configuring ? 'wf.repeatStep' : 'tools.advanced') :
        [t('wf.times', { n: r.repeats }), r.gap ? t('wf.interval', { n: r.gap }) : '', r.skip ? t('wf.skip') : ''].filter(Boolean).join(' · ')}</summary>
      {schedule}
    </details> : schedule}
  </>
}
export function WorkflowRows(props: Props) {
  const { list, set, open, toggle, locked, current, pick, out } = props
  const { home, patrol, farmShiny } = useWorkspace()
  const chests = useChestPlans(list.filter(r => r.kind === 'dailyChests' && (r.route || open.includes(r.id)))
    .map(r => r.map || home?.atlas.id || ''))
  const count = list.filter(s => s.kind !== 'shutdown').length
  function move(from: number, to: number) {
    const next = list.slice()
    next.splice(to, 0, ...next.splice(from, 1))
    set(next)
  }
  function summary(r: Row) {
    const chestMap = r.map || home?.atlas.id
    function routeSummary() {
      const shiny = r.kind === 'farm_shiny'
      const page = shiny ? farmShiny : patrol
      if (shiny && r.sourcePack && !r.lines) return t('pack.routeUnavailable')
      const fixed = fixedRoutes(r)
      const routes = workflowSelection(r, r.sourcePack && home ? home.routes : page.catalog, page.checked)
      const maps = [...new Set(routes.map(s => mapName(s.mapId)))].join('、') || (r.map ? mapName(r.map) : t('wf.anyFarmShinyMap'))
      const names = fixed ? routes.slice(0, 2).map(s => s.name).join('、') + (routes.length > 2 ? '…' : '') : ''
      const loop = shiny ? farmLoopSummary(r, farmShiny.loop) : t('task.roundCount', { n: r.rounds || (fixed ? 1 : patrol.rounds) })
      return [fixed ? t('wf.pickOwn') : t(shiny ? 'wf.followFarm' : 'wf.followPatrol'),
        fixed && fixed.length !== routes.length && t('wf.unavailableRoute'), maps,
        t('wf.routes', { n: routes.length }), loop, r.confirm && t('wf.confirmPatrol'), names].filter(Boolean).join(' · ')
    }
    const detail = r.kind === 'loop' ? t('wf.children', { n: r.body.filter(s => s.enabled).length, total: r.body.length, rounds: r.repeats })
      : r.kind === 'wait' || r.kind === 'shutdown' ? t('wf.duration', { n: r.seconds })
      : r.kind === 'patrol' || r.kind === 'farm_shiny' ? routeSummary()
      : r.kind === 'egg' ? mapName(r.map || 'sprout-valley') + ' · ' + (r.targets ? t('egg.fixed', { n: r.targets.length }) : t('egg.auto'))
      : r.kind === 'worldLevel' ? mapName(r.map) + ' · ' + levelNames[r.quantity - 1]
      : r.kind === 'kiboRelease' ? (r.targets?.length ? t('kiboRelease.whitelistSummary', { n: r.targets.length }) : '')
      : r.kind === 'duel' ? duelSummary(r)
      : r.kind === 'dailyChests' ? [r.map ? mapName(chestMap) : t('wf.activeMap'),
        chests[chestMap ?? '']?.segments.find(s => s.id === r.route)?.title || r.route || t('dailyChests.all')].join(' · ')
      : r.kind === 'home' ? [r.rescan && t('hub.scan'), r.home?.harvest && t('hub.harvest'),
        ...r.home?.modules.map(m => t('hub.' + m) + (revisitModules(r.home!).includes(m) ? ` (${t('hub.repeat')})` : '')) ?? []].filter(Boolean).join(' · ') : ''
    return [detail, millSummary(r), r.kind !== 'patrol' && r.kind !== 'farm_shiny' && r.rounds > 1 && t('task.roundCount', { n: r.rounds }), r.kind !== 'loop' && r.repeats > 1 && t('wf.times', { n: r.repeats }),
      r.gap > 0 && t('wf.interval', { n: r.gap }), r.skip && t('wf.skip'), packLabel(r.sourcePack)].filter(Boolean).join(' · ')
  }
  return <div data-sort-list="" className="wf-list">{list.map((r, i) => {
    const Glyph = icons[r.kind]
    const branch = r.kind === 'condition', loop = r.kind === 'loop', power = r.kind === 'shutdown', shown = open.includes(r.id)
    const title = t('task.' + r.kind)
    const text = summary(r)
    function patch(changes: Partial<Row>) { set(list.map(s => s === r ? { ...s, ...changes } : s)) }
    return <article key={r.id} data-preview-route={r.route || (r.routeIds?.length === 1 ? r.routeIds[0] : undefined)} data-sort-row={power ? undefined : i} id={'wf-' + r.id}
      className={'wf-row' + (loop || branch ? ' wf-loop' : '') + (current === r.id ? ' wf-current' : '')}>
      <div className="wf-line">
        {power ? <span className="wf-pin" title={t('wf.fixed')} /> :
          <DragHandle index={i} count={count} label={title} disabled={locked} onMove={move}
            onExit={out && ((position, nest) => out(r, position, nest))}
            onNest={loop || out ? undefined : target => set(insert(list.filter(s => s !== r), r, list[target].id))} />}
        <input type="checkbox" checked={r.enabled} disabled={locked} aria-label={t('wf.enable', { n: i + 1 })} onChange={() => patch({ enabled: !r.enabled })} />
        <button className="wf-summary" aria-expanded={shown} style={{ opacity: r.enabled ? 1 : .5 }} onClick={() => toggle(r.id)}>
          <Glyph /><b>{title}</b><small className={r.kind === 'duel' ? 'duel-summary' : undefined} title={text}>{text}</small><ChevronDown />
        </button>
      </div>
      {shown && <fieldset disabled={locked}>
        {!branch && <Settings r={r} patch={patch} editTask={props.editTask}
          chest={chests[r.map || home?.atlas.id || '']} />}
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
            <button disabled={flatten([r]).some(item => item.community)} title={t('wf.duplicate')} onClick={() => set([...list.slice(0, i + 1), copy(r), ...list.slice(i + 1)])}><Copy /></button>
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
