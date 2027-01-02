import { useState } from 'react'
import type { FarmOverrides } from '../model'
import { t } from '../text'
import { Dialog, Field, Numeric, Segments, Switch, validNumber } from '../ui'
import { farmPreferences, farmLoopLimits, readFarmSettings, row, valid, type FarmLoop, type Row } from '../workflowPlan'
import { useWorkspace } from '../workspace'
import { Settings } from '../WorkflowRows'

import { EditorHelp } from './EditorHelp'

export const groundKey = 'apap.options.farm'
type Ground = Row & { overrideRounds?: boolean }
export function readGround(): Ground {
  try {
    const saved = JSON.parse(localStorage.getItem(groundKey) || 'null')
    if (saved?.kind === 'farm' && valid({ plans: [{ id: 'draft', name: 'farm', rows: [saved] }], selected: 'draft' }))
      return saved as Row
  } catch { /* Use the default settings. */ }
  return row('farm')
}

type Flags = 'patrolLanding' | 'requireWorld' | 'fullSearch' | 'verifyTeam' | 'ignoreErrors'
const findActions = ['off', 'skip', 'pause'] as const
type Props = { ground: Ground; close: () => void; saveGround: (r: Ground) => void; locked: boolean }

export function FarmSettings({ ground, close, saveGround, locked }: Props) {
  const { farmShiny, page } = useWorkspace()
  const [draft, set] = useState<FarmLoop>(farmShiny.loop)
  const [local, change] = useState(ground)
  const [revision, reset] = useState(0)
  const dirty = draft !== farmShiny.loop || local !== ground
  const batch = page === 'farm_shiny'
  const settings = draft.settings ?? {}
  const findAction = settings.findAction ?? 'skip'
  const [specified, specify] = useState(draft.rounds > 1)
  const [count, setCount] = useState(draft.rounds > 1 ? draft.rounds : 2)
  const scores = { standard: 0, strict: .8, strictest: .9 }
  const score = settings.minimapScore ?? 0
  const [custom, setCustom] = useState(!Object.values(scores).includes(score))
  function help(label: string, hint: string) {
    return <EditorHelp label={t(label)}>{t(hint)}</EditorHelp>
  }
  function choices(label: string, keys: string[], value: string, choose: (key: string) => void, hint?: string) {
    return <div className="farm-setting"><span>{t(label)}{hint && help(label, hint)}</span>
      <Segments label={t(label)} value={value} items={keys.map(key => ({key, title: t('farm.' + key)}))} onChange={choose}/>
    </div>
  }
  const patch = (edit: FarmOverrides) => set(prev => ({ ...prev, settings: { ...prev.settings, ...edit } }))
  function flag(key: Flags, label: string, hint?: string) {
    return <div className="farm-toggle"><Switch label={t(label)} checked={!!settings[key]}
      onChange={value => patch({ [key]: value })}/>{hint && help(label, hint)}</div>
  }
  function restore() {
    set(farmPreferences(draft, 'general'))
    change({ ...row('farm'), smart: local.smart, axis: local.axis, delay: local.delay, cooldown: local.cooldown })
    setCustom(false)
    specify(false)
    setCount(2)
    reset(n => n + 1)
  }
  const invalid = !validNumber(draft.rounds, { ...farmLoopLimits.rounds, min: specified ? 2 : 0, step: 1 }) ||
    draft.multi && !validNumber(draft.cooldownMin, farmLoopLimits.cooldownMin) ||
    !validNumber((settings.stationSeconds ?? 600) / 60, farmLoopLimits.cooldownMin) ||
    findAction !== 'off' && !validNumber(settings.minimapScore ?? 0, { min: 0, max: 1 })
  function apply() {
    farmShiny.setLoop({ ...draft, settings: readFarmSettings(settings) })
    if (!batch) saveGround(local)
    close()
  }
  return <Dialog title={t('farm.general')} close={close} footer={<>
    <button className="link" disabled={locked} onClick={restore}>{t('farm.sharedReset')}</button>
    <small className="fill" role="status">{dirty && t('settings.unsaved')}</small>
    <button className="button" onClick={close}>{t('common.cancel')}</button>
    <button className="button primary" disabled={locked || invalid} onClick={apply}>{t('common.apply')}</button>
  </>}>
    <fieldset className="farm-settings" key={revision} disabled={locked}>
      {batch ? <>
        <h3>{t('farm.batchOnly')}</h3>
        {choices('farmShiny.rounds', ['once','forever','count'], specified ? 'count' : draft.rounds ? 'once' : 'forever', key => {
          specify(key === 'count')
          set({ ...draft, rounds: key === 'count' ? count : key === 'once' ? 1 : 0 })
        }, 'farmShiny.roundsHint')}
        {specified && <Field label={t('farm.count')}>
          <Numeric value={draft.rounds} min={2} max={farmLoopLimits.rounds.max} step={1} onChange={rounds => {
            if (validNumber(rounds, { min: 2, max: farmLoopLimits.rounds.max, step: 1 })) setCount(rounds)
            set({ ...draft, rounds })
          }}/>
        </Field>}
        {flag('ignoreErrors', 'farm.ignoreErrors', 'farm.ignoreErrorsHint')}
        {choices('farm.bossVisit', ['routeVisit','oneVisit','dailyVisit'], settings.bossVisit ?? 'routeVisit',
          bossVisit => patch({ bossVisit }), 'farm.bossVisitHint')}
        <Field label={t('farm.stationMinutes')}>
          <Numeric value={settings.stationSeconds == null ? draft.multi ? draft.cooldownMin : 10 : settings.stationSeconds / 60}
            {...farmLoopLimits.cooldownMin} onChange={minutes => patch({ stationSeconds: Math.round(minutes * 60) })}/>
        </Field>
        <div className="farm-pair">
          <div className="farm-toggle"><Switch label={t('farmShiny.multi')} checked={draft.multi}
            onChange={multi => set({ ...draft, multi })}/>{help('farmShiny.multi','farmShiny.multiHint')}</div>
          {draft.multi && <Field label={t('farmShiny.cooldown')}>
            <Numeric value={draft.cooldownMin} {...farmLoopLimits.cooldownMin} onChange={cooldownMin => set({ ...draft, cooldownMin })}/>
          </Field>}
        </div>
      </> : <>
        <h3>{t('farm.groundOnly')}</h3>
        <div className="plugin-options"><Settings r={local} patch={edit => change({ ...local, ...edit,
          ...(edit.rounds != null && { overrideRounds: true }) })} direct /></div>
        <Switch label={t('farm.overrideRounds')} checked={!!local.overrideRounds}
          onChange={overrideRounds => change({ ...local, overrideRounds })}/>
      </>}
      <h3>{t('farm.walkAndRecover')}</h3>
      {choices('farm.revive', ['dead1','dead2','deadAll'], ['deadAll','dead1','dead2'][settings.deathRetryCount ?? 0],
        key => patch({ deathRetryCount: ['deadAll','dead1','dead2'].indexOf(key) }), 'farm.reviveHint')}
      {batch && flag('patrolLanding', 'farm.patrolLanding', 'farm.patrolLandingHint')}
      {batch && flag('fullSearch', 'farm.fullSearch', 'farm.fullSearchHint')}
      {batch && flag('verifyTeam', 'farmRecord.probe', 'farmRecord.probeHelp')}
      {batch && <>
        <h3>{t('farm.encounter')}</h3>
        <div className="farm-setting farm-encounter">
          <span>{t('farm.findAction')}</span>
          <Segments label={t('farm.findAction')} value={findAction} onChange={findAction => patch({ findAction })}
            items={findActions.map(key => ({ key, title: t('farm.' + key) }))}/>
          <small aria-live="polite">{t('farm.findHint.' + findAction)}</small>
        </div>
        {findAction !== 'off' && <>
          {flag('requireWorld', 'farm.requireWorld', 'farm.requireWorldHint')}
          {choices('farm.minimapScore', [...Object.keys(scores),'custom'],
            custom ? 'custom' : Object.keys(scores).find(k => scores[k as keyof typeof scores] === score) ?? 'standard', key => {
              setCustom(key === 'custom')
              if (key !== 'custom') patch({ minimapScore: scores[key as keyof typeof scores] })
            }, 'farm.minimapScoreHint')}
          {custom && <Field label={t('farm.percent')}>
            <Numeric value={score * 100} min={0} max={100} step={.1} onChange={n => patch({ minimapScore: n / 100 })}/>
          </Field>}
        </>}
      </>}
    </fieldset>
  </Dialog>
}
