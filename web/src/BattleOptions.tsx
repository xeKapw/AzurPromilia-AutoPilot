import { useState, type ReactNode } from 'react'
import type { FarmAxis } from './model'
import { EditorHelp } from './map/EditorHelp'
import { t } from './text'
import { Segments } from './ui'
import { battleKeys, skillRecovery } from './workflowPlan'
import './farm.css'

function tone(key: string) {
  return key.startsWith('wait:') ? 'wait' : key
}

function title(key: string) {
  if (/^[1-4]$/.test(key)) return t('farm.swapKey', { n: key })
  if (key === 'attack') return t('farm.basic')
  if (key === 'hold') return t('farm.hold')
  return key.startsWith('wait:') ? t('farm.pauseTime', { n: key.slice(5) }) : key
}

export function BattleAxis({ axis = ['attack'], onChange, combo = false, compact = false }: {
  axis?: string[]; onChange: (keys: string[]) => void; combo?: boolean; compact?: boolean
}) {
  const [seconds, change] = useState('0.5')
  const full = axis.length >= (combo ? 24 : 48)
  const wait = Number(seconds)
  return <>
    <b className="axis-caption">{t(combo ? 'farm.comboAxis' : 'farm.axis')} <span>{axis.length} / {combo ? 24 : 48}</span></b>
    <div className="farm-strip axis-sequence">{axis.map((key, i) => <button type="button" key={i} data-key={tone(key)} disabled={axis.length === 1}
      title={t('farm.remove')} onClick={() => onChange(axis.filter((_, n) => n !== i))}><span>{i + 1}</span> {title(key)} ×</button>)}</div>
    <div className="farm-strip">{(combo ? ['attack', 'hold'] : battleKeys).map(key =>
      <button type="button" key={key} data-key={tone(key)} disabled={full} onClick={() => onChange([...axis, key])}>+ {title(key)}</button>)}</div>
    <div className="farm-strip axis-wait">
      <label>{t('farm.axisWait')} <input type="number" min={.05} max={10} step={.05} value={seconds}
        onChange={e => change(e.target.value)}/></label>
      <button type="button" disabled={full || !(wait >= .05 && wait <= 10)}
        onClick={() => onChange([...axis, 'wait:' + Math.round(wait * 1000) / 1000])}>+ {t('farm.waitStep')}</button>
      <button type="button" onClick={() => onChange(['attack'])}>{t('farm.reset')}</button>
    </div>
    {!combo && !compact && <small>{t('farm.axisHelp')}</small>}
  </>
}

export function DeathRetry({ count, change }: { count: number; change: (count: number) => void }) {
  return <label>{t('farm.deathRetryCount')}
    <select value={count} onChange={e => change(Number(e.target.value))}>
      {[0, 1, 2].map(n => <option key={n} value={n}>{t('farm.deathOption.' + n)}</option>)}
    </select>
  </label>
}

const slots = [1, 2, 3]
function readCombo(raw: unknown) {
  if (!Array.isArray(raw)) return undefined
  const keys = raw.map(k => String(k).toLowerCase()).map(k =>
    k === 'lmb' ? 'attack' : k === 'lmb_hold' ? 'hold' : k === 'wait05' ? 'wait:0.5' : k === 'wait1' ? 'wait:1' : k)
    .filter(k => k === 'hold' || k === 'attack' || k.startsWith('wait:') && Number(k.slice(5)) >= .05 && Number(k.slice(5)) <= 10)
  return keys.length ? keys.slice(0, 24) : undefined
}

export function BattleFields({ preset, options, patch, option, target, children }: {
  preset: FarmAxis; options: Record<string, unknown>; patch: (change: Partial<FarmAxis>) => void
  option: (key: string, value: unknown) => void; target?: ReactNode; children: ReactNode
}) {
  const chosen = options.smart_mash_chars
  const selected = Array.isArray(chosen) ? [...new Set(chosen.map(Number).filter(n => slots.includes(n)))] : [1]
  const party = selected.length ? selected : [1]
  const recovery = skillRecovery(options.skill_cooldowns)
  const combo = Number(options.smart_mash_combo_char ?? 0)
  const comboKeys = readCombo(options.smart_mash_combo)
  function slotSelect(key: string, label: string) {
    const n = Number(options[key])
    return <label>{t(label)} <select value={slots.includes(n) ? n : 0} onChange={e => option(key, Number(e.target.value))}>
      <option value={0}>{t('farm.comboOff')}</option>
      {slots.map(i => <option key={i} value={i}>{t('farm.slotNumber', { n: i })}</option>)}
    </select></label>
  }
  function number(key: string, value: number, min: number, max: number, step = 1, slot?: number) {
    return <label key={key}>{slot ? key.toUpperCase() : t('farm.' + key)}
      <input type="number" key={String(value)} min={min} max={max} step={step} defaultValue={value}
        aria-label={slot ? t('farm.slotNumber', { n: slot }) + ' ' + key.toUpperCase() : undefined}
        onBlur={e => {
          const input = e.currentTarget
          const n = input.valueAsNumber
          if (!Number.isFinite(n)) { input.value = String(value); return }
          const next = Math.min(max, Math.max(min, step === 1 ? Math.round(n) : n))
          input.value = String(next)
          if (next === value) return
          if (slot) option('skill_cooldowns', { ...recovery, [slot]: { ...recovery[slot], [key]: next } })
          else if (key === 'delay') patch({ delay: next })
          else option(key, next)
        }}/>
    </label>
  }
  function toggle(key: string, on = true) {
    return <label key={key} className="axis-skill" data-key={key.slice(-1).toUpperCase()}><input type="checkbox" checked={Boolean(options[key] ?? on)}
      onChange={e => option(key, e.target.checked)}/>{t('farm.' + key)}</label>
  }
  return <div className="farm-options">
      <div className="axis-mode">
        {target}
        <Segments label={t('farm.axis')} value={preset.smart ? 'smart' : 'manual'}
          items={(['smart','manual'] as const).map(key => ({ key, title: t('farm.' + key) }))}
          onChange={key => patch({ smart: key === 'smart' })}/>
        <EditorHelp label={t('farm.axis')}>{t(preset.smart ? 'farm.simple' : 'farm.axisHelp')}</EditorHelp>
      </div>
      {!preset.smart && <BattleAxis compact axis={preset.axis} onChange={axis => patch({axis})}/>}
      {preset.smart && <section className="axis-section">
        <h3>{t('farm.rotation')}</h3>
        <div className="farm-options">
          <div className="farm-strip">{t('farm.slots')}{slots.map(i =>
            <label key={i}><input type="checkbox" checked={party.includes(i)} disabled={party.length === 1 && party[0] === i}
              onChange={e => option('smart_mash_chars', e.target.checked ? [...party, i] : party.filter(v => v !== i))}/>{i}</label>)}</div>
          <div className="farm-strip">
            <label>{t('farm.smart_mash_main_char')}
              <select value={Number(options.smart_mash_main_char ?? 1)}
                onChange={e => option('smart_mash_main_char', Number(e.target.value))}>
                {slots.map(i => <option key={i} value={i}>{i}</option>)}
              </select>
            </label>
            {number('smart_mash_main_s', Number(options.smart_mash_main_s ?? 18), 2, 600, .5)}
            {number('smart_mash_sub_s', Number(options.smart_mash_sub_s ?? 5), 1, 600, .5)}
          </div>
          {slotSelect('smart_mash_combo_char', 'farm.comboSlot')}
          {!!combo && <>
            <BattleAxis combo axis={comboKeys} onChange={keys => option('smart_mash_combo', keys)}/>
            <div className="farm-strip">
              {options.use_r !== false && number('smart_mash_r_after_s', Number(options.smart_mash_r_after_s ?? 4.5), 0, 10, .1)}
              {options.use_e !== false && number('smart_mash_e_after_s', Number(options.smart_mash_e_after_s ?? 2.5), 0, 10, .1)}
            </div>
          </>}
        </div>
      </section>}
      <section className="axis-section axis-recovery">
        <h3>{t('farm.slotTimes')} <EditorHelp label={t('farm.slotTimes')}>{t('farm.slotTimesHint')}</EditorHelp></h3>
        <div className="slot-grid">{slots.map(i =>
          <div key={i} className="farm-strip slot-times">
            <span>{t('farm.slotNumber', { n: i })}</span>
            {number('e', recovery[i].e, 0, 10, .1, i)}
            {number('r', recovery[i].r, 0, 10, .1, i)}
          </div>)}</div>
      </section>
      <section className="axis-section axis-common">
        <h3>{t('farm.axisCommon')}</h3>
        <div className="farm-strip">
          {number('delay', preset.delay, 40, 5000)}
          {number('lmb_hold_s', Number(options.lmb_hold_s ?? .65), .15, 2, .05)}
        </div>
        <div className="farm-strip axis-skills">{toggle('use_q')}{toggle('use_e')}{toggle('use_r')}</div>
        {children}
      </section>
    </div>
}
