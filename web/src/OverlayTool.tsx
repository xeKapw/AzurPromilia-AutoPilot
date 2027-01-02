import { useEffect, useRef, useState } from 'react'
import { MapPinned, Radar, RotateCcw, Layers } from 'lucide-react'
import { desktop, receive, request, updateWikiResources, useSnapshot, useWikiUpdate } from './bridge'
import type { Commands, OverlayOptions } from './model'
import { mapName, message, t } from './text'
import { Dialog, notify, useAction } from './ui'
import { KeyCapture } from './Preferences'
import { useWorkspace } from './workspace'
import SusuRoutes from './SusuRoutes'

const groups = {
  collect: ['chest', 'daily_chest', 'astraxiom', 'wumi', 'viewpoint', 'reading'],
  play: ['challenge', 'kibo_puzzle', 'repair', 'altar_part', 'other_play'],
  creature: ['kibo', 'refresh_egg', 'fixed_egg'],
}
const columns = ['miniLayers', 'largeLayers'] as const

const wikiLayers = Object.values(groups).flat()
const targetIds = ['discovery.special', 'discovery.egg', ...wikiLayers]

function targetLabel(id: string) {
  if (id.startsWith('kibo:')) return id.slice(5)
  return t(id.startsWith('discovery.') ? 'hud.' + id : 'hud.layer.' + id)
}

function TargetSlots({ draft, set, updated, custom = false }: {
  draft: OverlayOptions; set: (o: OverlayOptions) => void; updated?: string; custom?: boolean
}) {
  const [names, setNames] = useState<string[]>()
  const [active, select] = useState<number>()
  const [query, search] = useState('')
  const input = useRef<HTMLInputElement>(null)
  useEffect(() => {
    if (!updated) return
    let live = true
    void request('wikiSpecies').then(list => { if (live) setNames(list) }, () => { if (live) setNames([]) })
    return () => { live = false }
  }, [updated])
  useEffect(() => { if (active !== undefined) input.current?.focus() }, [active])
  const slots = custom ? Array.from({ length: 10 }, (_, i) => draft.customTargets?.[i] ?? '')
    : draft.speciesSlots ?? Array<string>(8).fill('')
  const speciesId = (name: string) => custom ? 'kibo:' + name : name
  const term = query.trim().toLowerCase()
  const rank = (s: string) => s.toLowerCase() === term ? 0 : s.toLowerCase().startsWith(term) ? 1 : 2
  const choices = active === undefined ? [] : names?.filter(n => !slots.includes(speciesId(n)) && n.toLowerCase().includes(term))
    .sort((a, b) => rank(a) - rank(b)) ?? []
  function choose(id: string) {
    const next = slots.map((s, i) => i === active ? id : s)
    set(custom ? { ...draft, customTargets: next } : { ...draft, speciesSlots: next, showAllSpecies: !id && draft.showAllSpecies })
    select(undefined)
  }
  const hint = custom ? 'customHint' : !columns.some(k => draft[k]?.includes('kibo')) ? 'layerHint'
    : !draft.showAllSpecies && !slots.some(Boolean) ? 'emptySlots' : 'slotHint'
  return <section className={custom ? 'hud-slots hud-custom' : 'hud-slots'}>
    {!custom && <div className="h-stack"><b className="fill">{t('hud.species')}</b>
      <label className="h-stack"><input type="checkbox" checked={draft.showAllSpecies}
        onChange={e => set({ ...draft, showAllSpecies: e.target.checked })}/>{t('hud.showAll')}</label></div>}
    <small role="status">{t('hud.' + hint)}</small>
    <div className="hud-slot-grid">{slots.map((name, i) => <button type="button" className="button" key={i}
      aria-pressed={i === active} onClick={() => { search(''); select(i === active ? undefined : i) }}>
      <span>{i + 1}</span><b>{!name ? '+' : custom ? targetLabel(name) : name}</b></button>)}</div>
    {active !== undefined && <>
      {custom && <div className="hud-choices hud-target-types">{targetIds.map(id => <button type="button" className="button" key={id}
        disabled={slots.includes(id)} onClick={() => choose(id)}>{targetLabel(id)}</button>)}</div>}
      <div className="h-stack hud-search"><input ref={input} className="fill" type="search" disabled={!updated} maxLength={48} aria-label={t('hud.search')}
        placeholder={t('hud.search')} value={query} onChange={e => search(e.target.value)} onKeyDown={e => {
          if (e.nativeEvent.isComposing) return
          if (e.key === 'Enter' && choices.length) { e.preventDefault(); choose(speciesId(choices[0])) }
          if (e.key === 'Escape') { e.stopPropagation(); select(undefined) }
        }}/>
        {slots[active] && <button className="link" type="button" onClick={() => choose('')}>{t('hud.removeSlot')}</button>}</div>
      <div className="hud-choices" key={term}>{choices.map(n => <button type="button" className="button" key={n} onClick={() => choose(speciesId(n))}>{n}</button>)}</div>
      {names && !choices.length && <small>{t(names.length ? 'hud.noMatches' : 'hud.noCatalog')}</small>}
    </>}
  </section>
}

function Resources({ options, close, custom }: { options: OverlayOptions; close: () => void; custom: boolean }) {
  const wiki = useSnapshot()?.wiki
  const wikiUpdate = useWikiUpdate()
  const [initial] = useState(options)
  const [draft, set] = useState(initial)
  const { run, busy } = useAction()
  async function apply() {
    const fields = custom ? ['customTargets', 'customMini', 'customLarge'] as const
      : [...columns, 'speciesSlots', 'showAllSpecies', 'hideCollected'] as const
    const changed = Object.fromEntries(fields.filter(key => JSON.stringify(draft[key]) !== JSON.stringify(initial[key]))
      .map(key => [key, draft[key]]))
    const mode = custom && initial.targetMode !== 'custom' ? { targetMode: 'custom' as const } : {}
    if (Object.keys(changed).length || mode.targetMode) {
      receive(await request('mapOverlay', { isSusuProfile: initial.isSusuProfile, ...changed, ...mode }))
    }
    close()
  }
  function boxes(ids: string[], label: string) {
    return columns.map(key => {
      const list = draft[key] ?? []
      const all = ids.every(id => list.includes(id))
      return <input key={key} type="checkbox" checked={all} aria-label={label + ' · ' + t('hud.' + key)}
        ref={el => { if (el) el.indeterminate = !all && ids.some(id => list.includes(id)) }}
        onChange={() => set({ ...draft, [key]: all ? list.filter(id => !ids.includes(id)) : [...new Set([...list, ...ids])] })}/>
    })
  }
  return <div className="hud-resources"><Dialog title={t(custom ? 'hud.customTargets' : 'hud.resources')} close={close} busy={busy} footer={<>
    <button className="button" disabled={busy} onClick={close}>{t('common.cancel')}</button>
    <button className="button primary" disabled={busy || (!custom && !wiki)} onClick={() => void run(apply)}>{t('common.apply')}</button>
  </>}>
    {custom ? <>
      <fieldset disabled={busy}>
        <TargetSlots custom draft={draft} set={set} updated={wiki?.updated}/>
        <div className="hud-mark-counts">
          {(['customMini', 'customLarge'] as const).map(key => <label className="check" key={key}>
            <input type="checkbox" checked={draft[key] ?? false} onChange={e => set({ ...draft, [key]: e.target.checked })}/>
            {t('hud.' + key)}
          </label>)}
        </div>
      </fieldset>
      {!wiki && <small>{t('hud.customOffline')}</small>}
      <small>{t('hud.customShortcut')}</small>
    </> : <>
    <div className="h-stack"><div className="fill"><b>{t('hud.extended')}</b>
      <small className="hud-attribution">{t('hud.attribution')}</small>
      <small>{t('hud.source')}</small>
      <small role="status">{wiki ? `${wiki.version} · ${new Date(wiki.updated).toLocaleString()} · ${t('hud.count', { n: wiki.count, done: wiki.done })}` : t('hud.offline')}</small>
    </div><button className="button" disabled={busy || wikiUpdate.pending} onClick={() => void updateWikiResources()}>
      {t(wikiUpdate.pending ? 'susu.loadingResources' : wikiUpdate.error ? 'common.retry' : wiki ? 'hud.update' : 'hud.download')}</button></div>
    {!!wikiUpdate.error && <small role="alert" className="danger">{message(wikiUpdate.error)}</small>}
    <small>{t('hud.explain')}</small>
    <fieldset disabled={busy || !wiki}>
      <div className="hud-row hud-head"><b>{t('hud.layer')}</b>{columns.map(k => <span key={k}>{t('hud.' + k)}</span>)}</div>
      {Object.entries(groups).map(([group, ids]) => <section key={group}>
        <div className={'hud-row hud-group ' + group}><b>{t('hud.' + group)}</b>{boxes(ids, t('hud.' + group))}</div>
        {ids.map(id => <div className="hud-row" key={id}><span>{t('hud.layer.' + id)}</span>{boxes([id], t('hud.layer.' + id))}</div>)}
      </section>)}
      {wiki && <TargetSlots draft={draft} set={set} updated={wiki.updated}/>}
      <label className="switch-field">{t('hud.hide')}<input type="checkbox" role="switch" checked={draft.hideCollected ?? true}
        onChange={e => set({ ...draft, hideCollected: e.target.checked })}/></label>
      <small>{t('hud.restore')}</small>
    </fieldset>
    <small className="hud-credit">{t('hud.credit')}</small>
    </>}
  </Dialog></div>
}

function WikiMarks({ options, close }: { options: OverlayOptions; close: () => void }) {
  const [filter, setFilter] = useState<Commands['wikiRestorePreview'][0]>({ current: false, mode: 'all', layers: [] })
  const [preview, setPreview] = useState<Commands['wikiRestorePreview'][1]>()
  const [error, setError] = useState('')
  const [confirm, setConfirm] = useState(false)
  const { busy, run } = useAction()
  const { current, mode, layers } = filter
  const saved = options.customTargets?.filter(Boolean).map(targetLabel).join('、')
  function change(patch: Partial<typeof filter>) {
    setPreview(undefined)
    setError('')
    setConfirm(false)
    setFilter({ ...filter, ...patch })
  }
  useEffect(() => {
    let live = true
    void request('wikiRestorePreview', filter).then(result => {
      if (live) setPreview(result)
    }, reason => { if (live) setError(message(reason)) })
    return () => { live = false }
  }, [filter])
  const summary = preview && t('hud.markPreview', { n: preview.count, scope: current
    ? `${t('hud.currentMap')} · ${mapName(preview.mapId)} (${preview.mapId})` : t('hud.allMaps') })
  function restore() {
    if (!preview) return
    void run(async () => {
      try {
        const n = await request('wikiRestore', { token: preview.token })
        notify(t('hud.restored', { n }))
        receive(await request('ping'))
      } finally { change({}) }
    })
  }
  return <div className="hud-resources hud-marks"><Dialog title={t('hud.manageMarks')} close={close} busy={busy} focusBody footer={<>
    <button className="button" disabled={busy} onClick={confirm ? () => setConfirm(false) : close}>
      {t(confirm ? 'hud.editScope' : 'common.close')}</button>
    {confirm && <button className="button primary" disabled={busy} onClick={restore}>{t('hud.confirmMarks')}</button>}
    {error ? <button className="button" onClick={() => change({})}>{t('common.retry')}</button>
      : !confirm && <button className="button primary" disabled={!preview?.count || (mode === 'layers' && !layers.length)}
        onClick={() => setConfirm(true)}>{t('hud.reviewMarks')}</button>}
  </>}>
    <small>{t('hud.wikiOnly')}</small>
    {confirm ? <div>{t('hud.restore.' + mode)}{mode === 'layers' && ` · ${layers.map(targetLabel).join('、')}`}</div> : <>
      <label className="h-stack">{t('hud.mapScope')}<span className="fill"/>
        <select value={current ? 'current' : 'all'} onChange={e => change({ current: e.target.value === 'current' })}>
          <option value="all">{t('hud.allMaps')}</option><option value="current">{t('hud.currentMap')}</option>
        </select></label>
      <label className="h-stack">{t('hud.restoreMode')}<span className="fill"/>
        <select value={mode} onChange={e => change({ mode: e.target.value as typeof mode, layers: [] })}>
          {['all', 'layers', 'custom'].map(id => <option key={id} value={id}>{t('hud.restore.' + id)}</option>)}
        </select></label>
    </>}
    {mode === 'custom' && <small>{t('hud.savedTargets', { names: saved || t('common.empty') })}</small>}
    <strong className={error ? 'danger' : ''} role="status">{error || summary || t('common.loading')}</strong>
    {!confirm && <>
      <small>{t('hud.scopeCounts')}</small>
      <div className="hud-mark-counts">{wikiLayers.map(id => <label className="h-stack" key={id}>
        {mode === 'layers' && <input type="checkbox" checked={layers.includes(id)} onChange={e => change({
          layers: e.target.checked ? [...layers, id] : layers.filter(layer => layer !== id),
        })}/>}
        <span className="fill">{targetLabel(id)}</span>{preview ? preview.counts[id] ?? 0 : t('common.empty')}
      </label>)}</div>
      <small>{t('hud.restore')}</small><small>{t('hud.oldMarks')}</small>
    </>}
  </Dialog></div>
}

export default function OverlayTool() {
  const snapshot = useSnapshot()
  const options = snapshot?.overlayOptions
  const { pluginFocus, setPluginFocus } = useWorkspace()
  const card = useRef<HTMLElement>(null)
  useEffect(() => {
    if (pluginFocus === 'overlay' && card.current) {
      card.current.scrollIntoView({ block: 'start' })
      setPluginFocus('')
    }
  }, [pluginFocus, setPluginFocus, !!options])
  const [open, setOpen] = useState<'resources' | 'custom' | 'marks' | 'susu'>()
  const { run, busy } = useAction()
  if (!options) return null
  const save = (patch: Partial<OverlayOptions> & { reset?: boolean }) => void run(async () => {
    receive(await request('mapOverlay', { isSusuProfile: options.isSusuProfile, ...patch }))
  })
  const toggle = (key: 'mini' | 'large' | 'locked' | 'enabled' | 'planned' | 'trail') =>
    <label className="switch-field">{t('hud.' + key)}
      <input role="switch" type="checkbox" checked={options[key]} disabled={!desktop || busy}
        onChange={e => save({ [key]: e.target.checked })}/>
    </label>
  const scale = (key: 'size' | 'range' | 'opacity' | 'icon', steps: number[], unit: string) =>
    <label className="h-stack">{t('hud.' + key)}<span className="fill"/>
      <select value={options[key]} onChange={e => save({ [key]: Number(e.target.value) })}>
        {steps.map(n => <option key={n} value={n}>{n}{unit}</option>)}
      </select>
    </label>
  return <section ref={card} className="panel tool-card hud-card" aria-label={t('hud.title')}>
    <header className="h-stack"><span className="tool-icon"><Radar size={21}/></span>
      <div className="fill"><h2>{t(options.isSusuProfile ? 'hud.susuTitle' : 'hud.title')}</h2>
        <p role="status">{t(options.enabled && snapshot.overlayStatus || 'wf.hint.overlay')}</p></div>
      {toggle('enabled')}
    </header>
    {open === 'susu' ? <SusuRoutes close={() => setOpen(undefined)}/>
      : open === 'marks' ? <WikiMarks options={options} close={() => setOpen(undefined)}/>
      : open && <Resources options={options} custom={open === 'custom'} close={() => setOpen(undefined)}/>}
    <div className="hud-panels">
    <fieldset className="plugin-options hud-options" disabled={busy || !desktop}>
      <div className="caption">{toggle('mini')}{toggle('large')}</div>
      <small>{t('hud.pass')}</small>
      <div className="hud-row hud-head"><b>{t('hud.builtin')}</b>{columns.map(k => <span key={k}>{t('hud.' + k)}</span>)}</div>
      {(['special', 'egg'] as const).map(key => {
        const large = key === 'special' ? 'largeSpecial' : 'largeEgg'
        const checked = options[large] ?? options[key]
        return <div key={key} className="hud-row"><span>{t('hud.' + key)}</span>
          <input type="checkbox" aria-label={t('hud.miniLayers') + t('hud.' + key)} checked={options[key]}
            onChange={() => save({ [key]: !options[key], [large]: checked })}/>
          <input type="checkbox" aria-label={t('hud.largeLayers') + t('hud.' + key)} checked={checked}
            onChange={() => save({ [large]: !checked })}/>
        </div>
      })}
      {options.large && scale('icon', [16, 20, 24, 28, 32, 36, 40, 48], ' px')}
    </fieldset>
    {options.mini && <fieldset className="plugin-options hud-options" disabled={busy || !desktop}>
        <label className="h-stack hud-target">{t('hud.nearestTarget')}<span className="fill"/>
          <select value={options.targetMode} onChange={e => {
            const targetMode = e.target.value as OverlayOptions['targetMode']
            if (targetMode === 'custom' && !options.customTargets?.some(Boolean)) setOpen('custom')
            else save({ targetMode })
          }}>
            {(['special', 'egg', 'both', 'custom', 'none'] as const).map(mode => <option key={mode} value={mode}>
              {t(mode === 'custom' ? 'hud.customTargets' : 'hud.target.' + mode)}</option>)}
          </select>
        </label>
        {options.targetMode === 'custom' && <button className="button" onClick={() => setOpen('custom')}>
          {t('hud.editTargets', { n: options.customTargets?.filter(Boolean).length ?? 0 })}</button>}
        {scale('size', [160, 240, 280, 320, 360, 400, 480, 560, 640], ' px')}
        {scale('range', [100, 150, 200, 300, 400, 500, 600, 800, 1000, 1200], ' m')}
        {scale('opacity', [30, 50, 65, 75, 85, 90, 95, 100], '%')}
        <div className="caption hud-lines">{toggle('planned')}{toggle('trail')}</div>
        <div className="caption">{toggle('locked')}
          <button className="link h-stack" onClick={() => save({ reset: true })}><RotateCcw size={14}/>{t('hud.reset')}</button>
        </div>
        {!options.locked && <small>{t('hud.drag')}</small>}
    </fieldset>}
    </div>
    <fieldset className="plugin-options hud-options hud-shortcuts" disabled={busy || !desktop}>
      {(['toggleKey', 'captureKey', 'cycleTargetKey'] as const).map(key => <label className="field" key={key}>
        <span>{t('hud.' + key)}</span>
        <KeyCapture combination value={options[key]} onChange={value => save({ [key]: value })}/>
      </label>)}
      <small>{t(options.targetMode === 'custom' ? 'hud.customShortcut' : 'hud.shortcutHelp')}</small>
    </fieldset>
    <div className="hud-management">
    <button className="button h-stack" disabled={busy || !desktop} onClick={() => setOpen('susu')}>
      <MapPinned size={16}/>{t('susu.title')}<span className="fill"/>
      <small>{snapshot.susuCount == null ? t('susu.download') : t('susu.chosen', { n: snapshot.susuCount })}</small>
    </button>
    <button className="button h-stack" disabled={busy || !desktop} onClick={() => setOpen('resources')}><Layers size={16}/>{t('hud.resources')}
      <span className="fill"/><small>{snapshot.wiki ? t('hud.selected', { m: options.miniLayers?.length ?? 0, l: options.largeLayers?.length ?? 0 }) : t('hud.download')}</small>
    </button>
    <button className="button h-stack" disabled={busy || !desktop || !snapshot.wiki} onClick={() => setOpen('marks')}>
      <RotateCcw size={16}/>{t('hud.manageMarks')}</button>
    </div>
  </section>
}
