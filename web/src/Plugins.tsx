import { useState } from 'react'
import { BookMarked, FileSymlink, Languages, Radar } from 'lucide-react'
import { useActive, useSnapshot, useTaskActive } from './bridge'
import { Dialog, report } from './ui'
import { useWorkspace } from './workspace'
import { icons } from './WorkflowRows'
import { utilityKinds } from './workflowPlan'
import { t } from './text'
import Community from './Community'
import './plugins.css'

const groups = [
  { title: 'plugins.tasks', kinds: ['patrol', 'farm_shiny', 'egg', 'dailyChests'] },
  { title: 'nav.tools', kinds: [...utilityKinds.filter(key => key !== 'egg' && key !== 'dailyChests'), 'convert'] },
  { title: 'plugins.extensions', kinds: ['overlay', 'codex', 'farm'] },
] as const

export default function Plugins() {
  const { disabledPlugins, togglePlugin, start, starting, japanese, switchJapanese, settingsEdits, savingSettings, resources } = useWorkspace()
  const [confirm, setConfirm] = useState(false)
  const [community, showCommunity] = useState(false)
  const busy = useActive() || starting || savingSettings || resources.installing
  const locked = useTaskActive() || starting
  const overlay = useSnapshot()?.overlayOptions?.enabled
  return <div className="page page-scroll plugins">
    <div className="segments plugin-tabs">
      <button aria-pressed={!community} onClick={() => showCommunity(false)}>{t('plugins.builtIn')}</button>
      <button aria-pressed={community} onClick={() => showCommunity(true)}>{t('community.title')}</button>
    </div>
    {community ? <Community key={String(japanese)} locked={busy || locked}
      start={start} disabled={disabledPlugins}/> : <>
    <p>{t('plugins.manage')}</p>
    {groups.map(group => <section className="plugin-section" key={group.title}>
    <h2>{t(group.title)}</h2>
    <div className="plugin-grid">
      {group.title === 'plugins.extensions' && <section className="panel panel-section stack">
        <div className="caption"><h2 className="h-stack"><Languages size={20}/>{t('jp.title')}</h2>
          <label className="switch-field">{t(japanese ? 'plugins.on' : 'plugins.off')}
            <input role="switch" type="checkbox" checked={japanese} aria-label={t('jp.title')} disabled={busy || !!settingsEdits}
              onChange={() => japanese ? void switchJapanese(false).catch(report) : setConfirm(true)}/></label></div>
        <p>{t(settingsEdits ? 'jp.saveFirst' : busy ? 'jp.busy' : 'jp.hint')}</p>
      </section>}
      {group.kinds.map(id => {
      const Icon = id === 'codex' ? BookMarked : id === 'overlay' ? Radar : id === 'convert' ? FileSymlink : icons[id]
      const on = !disabledPlugins.includes(id)
      return <section key={id} className="panel panel-section stack">
        <div className="caption"><h2 className="h-stack"><Icon size={20}/>{t(id === 'farm' ? 'plugins.legacy' : 'task.' + id)}</h2>
          <label className="switch-field">{t(on ? 'plugins.on' : 'plugins.off')}
            <input role="switch" type="checkbox" checked={on} disabled={locked || (id === 'overlay' && on && overlay)}
              aria-label={t(id === 'farm' ? 'plugins.legacy' : 'task.' + id)} onChange={() => togglePlugin(id)} /></label></div>
        {id === 'duel' ? <div className="duel-description">
          <p>{t('wf.hint.duel')}</p>
          <p>{t('duel.plugin.region')}</p>
          <p>{t('duel.plugin.order')}</p>
          <p>{t('duel.plugin.observe')}</p>
        </div> : <p>{t(id === 'farm' ? 'plugins.legacyHint' : 'wf.hint.' + id)}</p>}
      </section>
    })}</div></section>)}
    </>}
    {confirm && <Dialog title={t('jp.title')} close={() => setConfirm(false)} footer={<>
      <button className="button" onClick={() => setConfirm(false)}>{t('common.cancel')}</button>
      <button className="button primary" disabled={busy} onClick={() => { setConfirm(false); void switchJapanese(true).catch(report) }}>{t('jp.enable')}</button>
    </>}><p>{t('jp.warning')}</p></Dialog>}
    {locked && <p>{t('plugins.locked')}</p>}
  </div>
}
