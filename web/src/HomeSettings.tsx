import { useState } from 'react'
import { desktop, useSnapshot } from './bridge'
import type { HomeModule, HomeOptions, ProductionOrder } from './model'
import { defaultSeed, facilities, homeModules, revisitModules, seedAction, type Row } from './workflowPlan'
import { t } from './text'
import './home.css'

export function HomeSettings({ r, patch, startOne }: {
  r: Row; patch: (change: Partial<Row>) => void; startOne?: (item: Row) => void
}) {
  const [tab, select] = useState<HomeModule>('seed')
  const h = r.home!
  const data = useSnapshot()
  const buildings = data?.homeBuildings ?? []
  const visits = data?.homeVisits ?? []
  const seed = h.seed ?? defaultSeed
  const seedVisit = visits.find(v => v.module === 'seed')
  const buildingVisits = visits.filter(v => v.module !== 'seed')
  function visitTime(visit?: typeof visits[number]) {
    return visit ? t(visit.estimated ? 'hub.estimated' : 'hub.visitAt') + ' ' + new Date(visit.at).toLocaleString() : t('hub.idle')
  }
  const repeats = revisitModules(h)
  const active = h.modules.filter(m => repeats.includes(m) && (m !== 'seed' || seed.add))
  function change(update: Partial<HomeOptions>) { patch({ home: { ...h, seed, repeat: false, repeatModules: repeats, ...update } }) }
  function queues(key: keyof typeof facilities) {
    const facility = facilities[key]
    return <div key={key} className="hub-queues">
      {[0, 1, 2].map(unit => {
        const kind = facility[unit === 2 ? 1 : 0]
        const number = buildings.filter(b => b.kind === kind).map(b => b.number).sort((a,b) => a - b)[unit % 2]
        const group = h[key].slice(unit * 4, unit * 4 + 4)
        const name = t('hub.' + kind) + (unit === 2 ? '' : ' ' + (unit + 1)) + (number ? ` · NO.${number}` : '')
        return <details key={unit} open={unit === 0}>
          <summary>{name} · {group.filter(o => o.recipe >= 0).length}/4</summary>
          {group.map(({ recipe, quantity, high }, i) => {
            function update(value: Partial<ProductionOrder>) {
              change({ [key]: h[key].map((o, j) => j === unit * 4 + i ? { ...o, ...value } : o) })
            }
            const slot = `${name} · ${i + 1}`
            return <div className="hub-slot" key={i}>
              <span>{i + 1}</span>
              <select aria-label={slot} value={recipe} onChange={e => update({ recipe: Number(e.target.value) })}>
                <option value={-1}>{t('smelt.skip')}</option>
                {Array.from({ length: facility[unit === 2 ? 3 : 2] }, (_, n) =>
                  <option key={n} value={n}>{t((key === 'smelt' ? 'smelt.product.' : 'hub.' + key + '.') + n)}</option>)}
              </select>
              <input aria-label={slot + t('smelt.quantity')} type="number" min={0} max={500} disabled={recipe < 0}
                value={quantity || ''} placeholder="MAX" onChange={e => update({ quantity: Math.min(500, Math.max(0, Math.trunc(+e.target.value))) })}/>
              {key === 'cook' && <select disabled={recipe < 0} aria-label={slot + t('home.high')} value={high ? 'high' : 'low'}
                onChange={e => update({ high: e.target.value === 'high' })}>
                <option value="low">{t('hub.low')}</option><option value="high">{t('hub.high')}</option>
              </select>}
            </div>
          })}
        </details>
      })}
      <small>{t('hub.quantity')}</small>
    </div>
  }
  return <div className="home-hub">
    <div className="hub-flags">
      <label><input type="checkbox" checked={r.rescan} onChange={() => patch({ rescan: !r.rescan })}/>{t('hub.scan')}</label>
      <label><input type="checkbox" checked={h.harvest} onChange={() => change({ harvest: !h.harvest })}/>{t('hub.harvest')}</label>
    </div>
    <div className="hub-tabs">
      {homeModules.map(m => <div key={m} className={tab === m ? 'chosen' : ''}>
        <input type="checkbox" aria-label={t('hub.' + m)} checked={h.modules.includes(m)} onChange={e =>
          change({ modules: e.target.checked ? [...h.modules, m] : h.modules.filter(v => v !== m) })}/>
        <button type="button" aria-pressed={tab === m} onClick={() => select(m)}>{t('hub.' + m)}</button>
      </div>)}
    </div>
    <label><input type="checkbox" disabled={tab === 'seed' && !seed.add} checked={repeats.includes(tab) && (tab !== 'seed' || seed.add)} onChange={e =>
      change({ repeatModules: e.target.checked ? [...repeats, tab] : repeats.filter(m => m !== tab) })}/>
      {t('hub.' + tab)} · {t(tab === 'seed' ? 'hub.seedRepeat' : 'hub.repeat')}</label>
    {tab === 'seed' ? <>
      <div className="hub-flags">
        {(['buy', 'add', 'high'] as const).map(key => <label key={key}>
          <input type="checkbox" checked={seed[key]} onChange={e => change({ seed: { ...seed, [key]: e.target.checked } })}/>
          {t('hub.seed.' + key)}</label>)}
        <label>{t('hub.seed.interval')}<input type="number" min={1} max={1440} value={seed.intervalMinutes}
          onChange={e => change({ seed: { ...seed, intervalMinutes: Math.min(1440, Math.max(1, Math.trunc(+e.target.value))) } })}/></label>
      </div>
      {startOne && <div className="tool-actions">
        {(['buy', 'add'] as const).map(action => <button type="button" className="button" key={action} disabled={!desktop}
          onClick={() => startOne(seedAction(h, action))}>{t('hub.seedNow.' + action)}</button>)}
      </div>}
      <small className="hub-flags">
        <span>{t('hub.seed.today')} {data?.seedBought == null ? '—' : t(data.seedBought ? 'hub.seed.bought' : data.seedPartial ? 'hub.seed.partial' : 'hub.seed.pending')}</span>
        <span>{t('hub.seed.last')} {data?.seedAdded ? new Date(data.seedAdded).toLocaleString() : '—'}</span>
        <span>{visitTime(seedVisit)}</span>
      </small>
    </> : tab === 'mill' ? <div className="hub-flags">
      {Array.from({ length: 7 }, (_, i) => {
        const has = r.recipes.includes(i)
        return <label key={i}><input type="checkbox" checked={has} disabled={has && r.recipes.length === 1}
          onChange={() => patch({ recipes: has ? r.recipes.filter(n => n !== i) : [...r.recipes, i] })}/>
          {has && `${r.recipes.indexOf(i) + 1}. `}{t('recipe.' + i)}</label>
      })}
      <label>{t('home.quantity')}<input type="number" min={0} max={99} value={r.quantity || ''} placeholder="MAX"
        onChange={e => patch({ quantity: Math.min(99, Math.max(0, Math.trunc(+e.target.value))) })}/></label>
      <label><input type="checkbox" checked={r.high} onChange={() => patch({ high: !r.high })}/>{t('home.high')}</label>
    </div> : tab === 'hatch' ? <small>{t('hub.hatchHint')}</small> : queues(tab)}
    {tab !== 'seed' && <small>{t('hub.repeatHint')}</small>}
    <details>
      <summary>{t('hub.manage')} · {t('hub.summary', { n: buildings.length, count: visits.length })}</summary>
      <div className="h-stack">{t('hub.activeVisits')} {active.map(m => t('hub.' + m)).join('、') || t('hub.idle')}</div>
      {seedVisit && <div className="h-stack"><b className="fill">{t('hub.seed')}</b>{visitTime(seedVisit)}</div>}
      {[...new Set([...buildings, ...buildingVisits].map(v => v.number))].sort((a,b) => a-b).map(n => {
        const visit = buildingVisits.find(v => v.number === n)
        return <div key={n} className="h-stack"><b>NO.{n}</b><span className="fill">{t('hub.' + (buildings.find(b => b.number === n)?.kind ?? visit?.module))}</span>
          {visitTime(visit)}</div>
      })}
    </details>
  </div>
}
