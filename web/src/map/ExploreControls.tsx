import { useRelief } from './TerrainMap'
import { Bot, ChevronRight, Map as MapIcon, X } from 'lucide-react'
import { desktop, receive, request, useSnapshot, useTaskActive } from '../bridge'
import type { Atlas, ExploreOptions } from '../model'
import { pointLabel, t } from '../text'
import { IconButton, Segments, Switch, useAction } from '../ui'
import { useWorkspace } from '../workspace'
import { CursorPicker } from './CursorPicker'
import { PreviewCursor, savePlayer, usePlayer, type Range } from './PlayerCursor'
import './explore.css'

const idle: ExploreOptions = { locate: false, scan: false, rotate: false }
const ranges = (['off', '60', '90'] as const).map(key =>
  ({ key, title: key === 'off' ? t('explore.off') : t('unit.m', { n: key }) }))

export function ExploreStatus() {
  const relief = useRelief()
  const data = useSnapshot()
  if (!data?.explore) return null
  const { scan, rotate } = data.explore
  const waiting = rotate && !data.device.foreground
  const label = data.status !== 'task.explore' ? data.status
    : data.pose ? scan ? 'explore.scanning' : 'explore.located' : 'explore.rotating'
  return <span className="explore-status">
    {t(label)}{data.pose && ' · ' + pointLabel(data.pose, relief)}
    {waiting && data.pose && ' · ' + t('explore.background')}
  </span>
}

export type ExploreMenu = 'cursor' | 'explore' | 'overlay'

export function ExploreControls({ menu, change, atlas, reveal }: {
  menu?: string; change: (key?: ExploreMenu) => void; atlas?: Atlas; reveal: () => void
}) {
  const { home, starting, switchingMap, resources, page, disabledPlugins, go, setPluginFocus } = useWorkspace()
  const { cursor, item, range } = usePlayer()
  const task = useTaskActive()
  const data = useSnapshot()
  const mode = data?.explore ?? idle
  const action = useAction()
  const locked = task || starting || switchingMap || action.busy || !desktop || !atlas
  const settings = home?.settings
  function update(nextMode: ExploreOptions, nextRange: Range, showPlayer = false) {
    if (!atlas || locked) return
    void action.run(async () => {
      const next = await request('explore', { mapId: atlas.id, mode: { ...nextMode, radius: nextRange === '90' ? 90 : 60 } }).catch(resources.handleStartError)
      if (!next) return
      receive(next)
      if (showPlayer && next.explore) reveal()
    })
  }
  function toggle(key: 'locate' | 'scan' | 'rotate', enabled: boolean) {
    update({ ...mode, [key]: enabled }, range, enabled && key !== 'rotate')
  }
  const assistant = [t('explore.title'), t('explore.locate'), t('explore.scan'), t('explore.rotate')].join(' · ')
  const reason = !desktop ? 'shell.desktopOnly' : task ? 'explore.busy' : !atlas ? 'explore.switchMap'
    : !atlas.hasImage ? 'explore.map' : undefined
  const count = [mode.locate, mode.scan, mode.rotate].filter(Boolean).length
  const overlay = page === 'map' && !home?.sessionChild && !disabledPlugins.includes('overlay') ? data?.overlayOptions : undefined
  function option(key: 'enabled' | 'mini' | 'large' | 'planned' | 'trail' | 'hideCollected') {
    if (!overlay) return null
    return <Switch label={t(key === 'hideCollected' ? 'hud.hide' : 'hud.' + key)} checked={overlay[key] ?? true}
      disabled={!desktop || action.busy} onChange={value => void action.run(async () => {
        receive(await request('mapOverlay', { isSusuProfile: overlay.isSusuProfile, [key]: value }))
      })} />
  }
  return <>
    <span className="map-divider"/>
    <button className="icon-button explore-toggle" aria-expanded={menu === 'explore'} aria-pressed={count > 0}
      aria-label={t('explore.title')} title={assistant}
      onClick={() => change(menu === 'explore' ? undefined : 'explore')}>
      <Bot size={17}/>{count > 0 && <b>{count}</b>}
    </button>
    {overlay && <>
      <span className="map-divider"/>
      <button className="icon-button overlay-toggle" aria-expanded={menu === 'overlay'} aria-pressed={overlay.enabled}
        aria-label={t('hud.title')} title={t('hud.title')} onClick={() => change(menu === 'overlay' ? undefined : 'overlay')}>
        <MapIcon size={17}/>
      </button>
      {menu === 'overlay' && <section className="explore-pop overlay-pop float" aria-label={t('hud.title')}>
        <div className="caption"><h3>{t('hud.title')}</h3>
          <IconButton icon={X} label={t('common.close')} onClick={() => change()} />
        </div>
        {option('enabled')}
        <div className="overlay-group">{option('mini')}{option('large')}
          {overlay.enabled && data?.overlayStatus === 'hud.suspended' && <small>{t('hud.suspended')}</small>}
        </div>
        <div className="overlay-group">{option('planned')}{option('trail')}{option('hideCollected')}</div>
        <button className="h-stack overlay-details" disabled={action.busy} onClick={() => {
          change()
          setPluginFocus('overlay')
          go('tools')
        }}>{t('hud.details')}<ChevronRight size={16}/></button>
      </section>}
    </>}
    <span className="map-divider"/>
    <button className="icon-button cursor-toggle" aria-expanded={menu === 'cursor'} aria-pressed={!!item}
      aria-label={t('map.cursor')} title={[t('map.cursor'), item?.name].filter(Boolean).join(' · ')}
      onClick={() => change(menu === 'cursor' ? undefined : 'cursor')}>
      <PreviewCursor id={cursor} item={item}/>
    </button>
    {menu === 'cursor' && <CursorPicker/>}
    {menu === 'explore' && <section className="explore-pop float" aria-label={t('explore.title')}>
      <div className="caption"><h3>{t('explore.title')}</h3>
        <IconButton icon={X} label={t('common.close')} onClick={() => change()} />
      </div>
      <Switch label={t('explore.locate')} help={t(mode.scan ? 'explore.scanLocation' : 'explore.locateHelp')}
        checked={mode.locate || mode.scan} disabled={locked || !atlas?.hasImage || mode.scan} onChange={v => toggle('locate', v)} />
      <Switch label={t('explore.scan')} help={t('explore.scanHelp')} checked={mode.scan}
        disabled={locked || !atlas?.hasImage} onChange={v => toggle('scan', v)} />
      <Switch label={t('explore.rotate')} checked={mode.rotate} disabled={locked}
        help={settings ? t('explore.rotateHelp', { s: settings.switchSeconds, keys: settings.partyKeys }) : t('explore.rotatePreview')}
        onChange={v => toggle('rotate', v)} />
      <div className="explore-range" title={t('explore.rangeHint')}><small>{t('explore.coverage')}</small>
        <Segments<Range> items={ranges} value={range} label={t('explore.coverage')} onChange={value => {
          if (mode.scan && locked) return
          savePlayer({ range: value })
          if (mode.scan) update(mode, value)
        }}/>
      </div>
      <small className="explore-note">{reason ? t(reason) : t('explore.hint', { key: settings?.device.stopKey ?? '' })}</small>
    </section>}
  </>
}
