import type { ReactNode } from 'react'
import { t } from './text'
import { defaultDuel, duelModes, type Row } from './workflowPlan'
import './duel.css'

const options = ['fill', 'replace', 'claim'] as const

function quantityKey(mode?: string) {
  return mode === 'win' || mode === 'map' ? 'limit' : 'target'
}

export function duelSummary(r: Row) {
  const duel = r.duel ?? defaultDuel
  return [t('duel.mode.' + r.duelMode), t('duel.summary.' + quantityKey(r.duelMode), { n: r.quantity }),
    r.duelMode === 'map' && t(duel.lossLimit === 1 ? 'duel.summary.each' : 'duel.summary.loss', { n: duel.lossLimit }),
    ...options.filter(key => duel[key]).map(key => t('duel.summary.' + key))].filter(Boolean).join(' · ')
}

export function DuelSettings({ r, patch, number, compact }: {
  r: Row; patch: (change: Partial<Row>) => void; compact?: boolean
  number: (field: 'quantity', min: number, max: number, key: string) => ReactNode
}) {
  const duel = r.duel ?? defaultDuel
  const region = r.duelMode === 'map'
  const goal = region && duel.lossLimit === 1 ? 'duel.goal.each' : 'duel.goal.' + r.duelMode
  const flags = options.filter(key => key !== 'claim' || region)
  const guide = <dl className="duel-guide">
    <dt>{t('duel.guide.start')}</dt><dd>{t(region ? 'duel.guide.map' : 'duel.guide.lobby')}</dd>
    {region && <><dt>{t('duel.guide.travel')}</dt><dd>{t('duel.guide.approach')}</dd></>}
    <dt>{t('duel.guide.result')}</dt><dd>{t(goal, { n: r.quantity, loss: duel.lossLimit })}</dd>
    <dt>{t('duel.guide.order')}</dt><dd>{t('duel.guide.opening')}</dd>
    {region && <><dt>{t('duel.guide.loss')}</dt><dd>
      {t(duel.lossLimit === 1 ? 'duel.guide.oneLoss' : 'duel.guide.partial', { loss: duel.lossLimit })}
      {t(r.skip ? 'duel.guide.continue' : 'duel.guide.enableSkip')}
    </dd></>}
  </dl>
  const switches = <div className="duel-options">
    {flags.map(key => <label key={key}>
      <input type="checkbox" checked={duel[key]} onChange={e => patch({ duel: { ...duel, [key]: e.target.checked } })}/>
      <span>{t('duel.option.' + key)}<small>{t('duel.help.' + key)}</small></span>
    </label>)}
  </div>
  return <div className="duel-settings">
    <div className="duel-target">
      <label>{t('duel.option.mode')}<select value={r.duelMode} onChange={e => patch({
        duelMode: e.target.value, duel: { ...duel, claim: false, lossLimit: defaultDuel.lossLimit },
      })}>
        {duelModes.map(mode => <option key={mode} value={mode}>{t('duel.mode.' + mode)}</option>)}
      </select></label>
      {number('quantity', 1, 99, 'duel.option.' + quantityKey(r.duelMode))}
      {region && <label>{t('duel.option.lossLimit')}<select value={duel.lossLimit}
        onChange={e => patch({ duel: { ...duel, lossLimit: Number(e.target.value) } })}>
        {Array.from({ length: 9 }, (_, i) => <option key={i} value={i+1}>{t('duel.option.games', { n: i+1 })}</option>)}
      </select></label>}
    </div>
    {compact ? <details>
      <summary>{t('duel.guide.details', { n: flags.filter(key => duel[key]).length, total: flags.length })}</summary>
      {switches}{guide}
    </details> : <>{guide}{switches}</>}
  </div>
}
