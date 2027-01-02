import { useState } from 'react'
import { Copy, Pencil, Plus, Trash2 } from 'lucide-react'
import { BattleFields } from '../BattleOptions'
import { newAxisPlan, replaceAxisPlan, separateBoss, type AxisPlans } from '../farmAxisPlans'
import type { FarmAxis } from '../model'
import { t } from '../text'
import { Dialog, Field, IconButton, Segments, Switch } from '../ui'
import { useWorkspace } from '../workspace'
import { EditorHelp } from './EditorHelp'

export function AxisSelector({ axes, change, locked }: {
  axes: AxisPlans; change: (next: AxisPlans) => void; locked: boolean
}) {
  return <label className="axis-selector">
    <span>{t('farm.axisPlan')}</span>
    <select disabled={locked} title={axes.plans[axes.selected].name} value={axes.selected}
      onChange={e => change({ ...axes, selected: Number(e.target.value) })}>
      {axes.plans.map((p, i) => <option key={i} value={i}>{p.name}</option>)}
    </select>
  </label>
}

type Edit = 'new' | 'copy' | 'rename' | 'remove'

export function FarmAxisSettings({ close, locked }: { close: () => void; locked: boolean }) {
  const { farmShiny, page } = useWorkspace()
  const [axes, set] = useState(farmShiny.axes)
  const [target, choose] = useState<'normal' | 'boss'>('normal')
  const [edit, setEdit] = useState<Edit>()
  const [name, rename] = useState('')
  const { plans, selected } = axes
  const plan = plans[selected]
  const boss = plan.separate && target === 'boss'
  const current = boss && plan.boss ? plan.boss : plan.normal
  const duplicate = plans.some((p, i) => p.name === name.trim() && !(edit === 'rename' && i === selected))
  const invalid = edit !== 'remove' && (!name.trim() || duplicate)
  function switchPlan(next: AxisPlans) {
    set(next)
    choose('normal')
  }
  function begin(action: Edit) {
    const base = action === 'copy' ? plan.name.slice(0, 32) + t('wf.suffix') : t('farm.axisPlan')
    let value = base
    for (let n = 2; plans.some(p => p.name === value); n++) value = base + ' ' + n
    rename(action === 'rename' ? plan.name : value)
    setEdit(action)
  }
  function confirm() {
    if (locked || invalid) return
    const title = name.trim()
    if (edit === 'remove') {
      if (plans.length < 2) return
      switchPlan({ plans: plans.filter((_, i) => i !== selected), selected: Math.min(selected, plans.length - 2) })
    } else if (edit === 'rename') set(replaceAxisPlan(axes, { ...plan, name: title }))
    else {
      const next = edit === 'copy' ? { ...structuredClone(plan), name: title } : newAxisPlan(title)
      switchPlan({ plans: [...plans, next], selected: plans.length })
    }
    setEdit(undefined)
  }
  function patch(change: Partial<FarmAxis>) {
    set(prev => {
      const active = prev.plans[prev.selected]
      const key = boss ? 'boss' : 'normal'
      return replaceAxisPlan(prev, { ...active, [key]: { ...active[key], ...change } })
    })
  }
  const rotation = current.rotation ?? {}
  const option = (key: string, value: unknown) => patch({ rotation: { ...rotation, [key]: value } })
  function slot(key: string, label: string, zero: string) {
    return <Field label={t(label)}><select value={Number(rotation[key] ?? 0)}
      onChange={e => option(key, Number(e.target.value))}>
      <option value={0}>{t(zero)}</option>
      {[1,2,3].map(n => <option key={n} value={n}>{t('farm.slotNumber', { n })}</option>)}
    </select></Field>
  }
  function flag(key: 'shinyAxis' | 'preferRouteAxis') {
    const label = t('farm.' + key)
    return <div className="farm-toggle">
      <Switch label={label} checked={plan[key]} onChange={value => set(replaceAxisPlan(axes, { ...plan, [key]: value }))}/>
      <EditorHelp label={label}>{t('farm.' + key + 'Hint')}</EditorHelp>
    </div>
  }
  return <Dialog title={t('farm.sharedAxis')} close={() => edit ? setEdit(undefined) : close()} focusBody footer={<>
    <button className="link" disabled={locked || !!edit}
      onClick={() => switchPlan(replaceAxisPlan(axes, newAxisPlan(plan.name)))}>{t('farm.resetPlan')}</button>
    <small className="fill" role="status">{axes !== farmShiny.axes && t('settings.unsaved')}</small>
    <button className="button" disabled={!!edit} onClick={close}>{t('common.cancel')}</button>
    <button className="button primary" disabled={locked || !!edit}
      onClick={() => { farmShiny.setAxes(axes); close() }}>{t('common.apply')}</button>
  </>}>
    <fieldset className="farm-settings" disabled={locked}>
      {edit ? <div className="axis-toolbar">
        {edit === 'remove' ? <strong className="fill">{t('farm.removePlan', { name: plan.name })}</strong> :
          <label className="axis-selector"><span>{t('wf.' + edit)}</span>
            <input autoFocus maxLength={40} value={name} onFocus={e => e.target.select()} aria-invalid={invalid}
              onChange={e => rename(e.target.value)} onKeyDown={e => {
                if (e.key === 'Enter' && !e.nativeEvent.isComposing) confirm()
              }}/>
          </label>}
        <button className="button" autoFocus={edit === 'remove'} onClick={() => setEdit(undefined)}>{t('common.cancel')}</button>
        <button className="button primary" disabled={invalid} onClick={confirm}>{t(edit === 'remove' ? 'common.delete' : 'wf.ok')}</button>
        {edit !== 'remove' && duplicate && <span role="alert" className="danger">{t('farm.planExists')}</span>}
      </div> : <div className="axis-toolbar">
        <AxisSelector axes={axes} change={switchPlan} locked={locked}/>
        <button className="button" onClick={() => begin('new')}><Plus size={15}/>{t('wf.new')}</button>
        <IconButton icon={Copy} label={t('wf.copy')} onClick={() => begin('copy')}/>
        <IconButton icon={Pencil} label={t('wf.rename')} onClick={() => begin('rename')}/>
        <IconButton icon={Trash2} label={t('wf.remove')} disabled={plans.length === 1} onClick={() => begin('remove')}/>
      </div>}
      <fieldset className="axis-content" disabled={!!edit}>
        <div className="axis-scope">
          <Switch label={t('farm.separateBoss')} checked={plan.separate} onChange={separate => {
            set(replaceAxisPlan(axes, separateBoss(plan, separate)))
            choose(separate ? 'boss' : 'normal')
          }}/>
          {flag('preferRouteAxis')}
          {page === 'farm_shiny' && flag('shinyAxis')}
        </div>
        <div className="route-battle normal-battle" key={plan.name + '-' + target}>
          <BattleFields preset={current} options={rotation} patch={patch} option={option}
            target={plan.separate && <div className="axis-target"><Segments label={t('farm.axisTarget')} value={target} onChange={choose}
              items={[{ key: 'normal', title: t('farm.normalMob') }, { key: 'boss', title: t('farm.bossTarget') }]}/></div>}>
            {!boss && <div className="farm-pair">
              {slot('ranged_pull_char', 'farm.pullSlot', 'farmShiny.noPull')}
              {slot('ranged_pull_next_char', 'farm.pullNext', 'farmShiny.keep')}
              <EditorHelp label={t('farm.pullOptions')}>{t('farm.pullHint')}</EditorHelp>
            </div>}
            <div className="farm-trio">
              {['low_hp_switch','auto_ult_switch','auto_f_break'].map(key =>
                <Switch key={key} label={t('farm.' + key)} checked={!!rotation[key]} onChange={value => option(key, value)}/>)}
            </div>
            {(!plan.separate || boss) && <div className="farm-trio">
              <span>{t('farm.ringAction')} <EditorHelp label={t('farm.ringAction')}>{t('farm.ringHint')}</EditorHelp></span>
              {['boss_gold','boss_red','boss_strip'].map(key =>
                <Switch key={key} label={t('farm.' + key)}
                  checked={Boolean(rotation[key] ?? (rotation.ring_action === 'guard' || rotation.ring_action === 'dodge' ||
                    (rotation.ring_action == null && rotation.dodge_ring === true)))}
                  onChange={value => option(key, value)}/>)}
            </div>}
          </BattleFields>
        </div>
      </fieldset>
    </fieldset>
  </Dialog>
}
