import { useId, useRef } from 'react'
import { Check, ChevronRight, Monitor, Moon, Palette, Settings2, Sun } from 'lucide-react'
import { currentIcon, iconUrl, palettes, skinFor, type Appearance, type ColorMode } from './appearance'
import { desktop, request } from './bridge'
import { t } from './text'
import { IconButton, notify, Segments, Switch, useAction } from './ui'

export type AppearanceProps = {
  value: Appearance
  change: (next: Appearance) => void
  mode: ColorMode
  setMode: (mode: ColorMode) => void
}

const modes = [
  { key: 'system', title: t('appearance.system'), icon: Monitor },
  { key: 'dark', title: t('appearance.dark'), icon: Moon },
  { key: 'light', title: t('appearance.light'), icon: Sun },
] as const

function ColorModes({ mode, setMode }: Pick<AppearanceProps, 'mode' | 'setMode'>) {
  return <Segments label={t('appearance.mode')} value={mode} items={modes} onChange={setMode} />
}

export function QuickAppearance({ value, change, mode, setMode, settings }: AppearanceProps & { settings: () => void }) {
  const id = useId()
  const popup = useRef<HTMLDivElement>(null)
  return <>
    <IconButton icon={Palette} label={t('settings.appearance')} className="appearance-trigger"
      popoverTarget={id} aria-haspopup="dialog" />
    <div id={id} ref={popup} className="appearance-popup" popover="auto" role="dialog" aria-label={t('settings.appearance')}>
      <header>
        <h3>{t('palette.title')}</h3>
        <button className="appearance-link" onClick={() => { popup.current?.hidePopover(); settings() }}>
          <Settings2 size={14} />{t('appearance.settings')}<ChevronRight size={13} />
        </button>
      </header>
      <div className="quick-palettes" role="group" aria-label={t('palette.title')}>
        {palettes.map(key => <button key={key} aria-pressed={key === value.palette}
          onClick={() => change({ ...value, palette: key })}>
          <img src={iconUrl(key)} alt="" width="36" height="36" />{t('palette.' + key)}
          {key === value.palette && <span className="skin-check"><Check size={10} strokeWidth={3} /></span>}
        </button>)}
      </div>
      <ColorModes mode={mode} setMode={setMode} />
    </div>
  </>
}

export default function AppearancePanel({ value, change, mode, setMode }: AppearanceProps) {
  const { busy, run } = useAction()
  const { palette, icon } = value
  const current = currentIcon(value)
  return <div className="page-scroll fill appearance">
    <section className="panel panel-section">
      <header>
        <div><h2>{t('palette.title')}</h2><small>{t('appearance.autoSave')}</small></div>
        <ColorModes mode={mode} setMode={setMode} />
      </header>
      <div className="skin-options" role="group" aria-label={t('palette.title')}>
        {palettes.map(key => <button key={key} className={'skin-option skin-' + skinFor(key)}
          aria-pressed={palette === key} onClick={() => change({ palette: key, icon })}>
          <span className="skin-art"><img alt="" src={iconUrl(key)} /></span>
          <span className="skin-name">{t('palette.' + key)}
            <span className="skin-colors" aria-hidden="true"><i /><i /><i /></span>
          </span>
          {key === palette && <span className="skin-check"><Check size={15} strokeWidth={3} /></span>}
        </button>)}
      </div>
    </section>
    <section className="panel panel-section">
      <header>
        <h2>{t('appearance.icon')}</h2>
        <Switch label={t('appearance.follow')} checked={icon == null}
          onChange={follow => change({ palette, icon: follow ? null : current })} />
      </header>
      <div className="icon-options" role="group" aria-label={t('appearance.icon')}>
        {palettes.map(key => <button key={key} aria-pressed={current === key}
          onClick={() => { if (key !== current) change({ palette, icon: key }) }}>
          <img src={iconUrl(key)} width="40" height="40" alt="" />{t('palette.' + key)}
          {key === current && <Check size={16} strokeWidth={2.5} />}
        </button>)}
      </div>
      <div className="shortcut-line">
        <div><strong>{t('appearance.shortcut')}</strong><small>{t('appearance.sync')}</small></div>
        <button className="button" disabled={!desktop || busy} title={desktop ? undefined : t('shell.desktopOnly')}
          onClick={() => run(async () => {
            await request('desktopShortcut')
            notify(t('appearance.created'))
          })}><Monitor size={16} />{t('appearance.create')}</button>
      </div>
    </section>
  </div>
}
