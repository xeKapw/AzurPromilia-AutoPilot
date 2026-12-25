import { useEffect, useRef, useState } from 'react'
import type { Map as LeafletMap } from 'leaflet'
import { Crosshair, MapPin, Plus, Search, Waypoints, X } from 'lucide-react'
import { pointLabel, t } from '../text'
import { IconButton, Segments, Switch } from '../ui'
import { pin, useGroup } from './Drawing'
import type { Editor } from './useEditor'
import { localImage, type KiboSite } from '../kibo'
import { siteGlyph } from './KiboCatalog'
import { usePointAnchor } from './PointCard'
import './spawnPicker.css'

type Picker = NonNullable<Editor['picker']>
function label(site: KiboSite) {
  if (site.kind === 'boss') return site.label + ' · ' + site.category
  return [...new Set(site.species.map(item => item.name))].join('、') || site.label
}

function speciesAt(site: KiboSite) {
  return [...new Map(site.species.map(item => [item.name, item])).values()]
}

function SpawnPortrait({ src }: { src?: string }) {
  const [failed, setFailed] = useState('')
  return <span className="spawn-portrait">{src && src !== failed &&
    <img src={src} alt="" onError={() => setFailed(src)}/>}</span>
}

function SpawnTip({ map, site, close }: { map: LeafletMap; site: KiboSite; close: () => void }) {
  const box = usePointAnchor(map, site, false, close)
  const species = speciesAt(site)
  return <aside className="point-card spawn-tip" role="tooltip" ref={box}>
    <section className="point-content">
      {(!species.length || site.kind === 'boss') && <strong>{label(site)}</strong>}
      {species.map(item => <div key={item.name} className="spawn-species">
        {item.portrait && <SpawnPortrait src={localImage(item.portrait)}/>}{item.name}
      </div>)}
    </section>
  </aside>
}

function SpawnPortraits({ site }: { site: KiboSite }) {
  const species = speciesAt(site)
  return <span className="spawn-portraits" aria-hidden="true">
    {species.length ? species.map(item => <SpawnPortrait key={item.name} src={localImage(item.portrait)}/>) : <SpawnPortrait/>}
  </span>
}

export function SpawnSites({ map, picker, visited }: { map: LeafletMap; picker: Picker; visited: ReadonlySet<string> }) {
  const [hover, setHover] = useState<KiboSite>()
  const group = useGroup(map)
  const selected = useGroup(map)
  const origins = useGroup(map)
  const dots = useRef(new Map<string, HTMLElement>())
  const start = picker.starts.find(s => s.id === picker.start)
  const toggle = useRef(picker.toggleSpawn)
  toggle.current = picker.toggleSpawn
  useEffect(() => {
    if (!start) return
    const dot = document.createElement('i')
    dot.className = 'spawn-landing'
    pin(origins, start.landing, dot, '', { zIndexOffset: 1200 }, 16)
      .bindTooltip(t('editor.spawnLanding'), { permanent: true, direction: 'top', offset: [0, -6] })
    return () => { origins.clearLayers() }
  }, [origins, start])
  useEffect(() => {
    for (const site of picker.spawns) {
      const boss = site.kind === 'boss'
      const dot = siteGlyph(boss && !site.tier ? { ...site, tier: site.teleportable ? 'elite' : 'minor' } : site)
      dots.current.set(site.id, dot)
      const title = label(site) + ' · ' + pointLabel(site)
      const marker = pin(group, site, dot, '', { interactive: true, zIndexOffset: boss ? 1100 : 0,
        bubblingMouseEvents: false }, boss ? 20 : 16)
      marker.getElement()?.setAttribute('aria-label', title)
      marker.on('click', () => toggle.current(site))
      marker.on('mouseover', () => setHover(site))
        .on('mouseout', () => setHover(current => current === site ? undefined : current))
    }
    return () => { dots.current.clear(); group.clearLayers() }
  }, [group, picker.spawns])
  useEffect(() => {
    for (const [id, dot] of dots.current) dot.classList.toggle('visited', visited.has(id))
  }, [group, picker.spawns, visited])
  // Keep selected sites visible across filter changes. The number is the selection order.
  useEffect(() => {
    picker.picks.forEach((site, i) => {
      const badge = document.createElement('b')
      badge.className = 'spawn-index ' + site.kind
      badge.textContent = String(i + 1)
      badge.setAttribute('aria-label', label(site))
      pin(selected, site, badge, '', { interactive: true, zIndexOffset: 2000, bubblingMouseEvents: false })
        .on('mouseover', () => setHover(site))
        .on('mouseout', () => setHover(current => current === site ? undefined : current))
        .on('click', () => toggle.current(site))
    })
    return () => { selected.clearLayers() }
  }, [selected, picker.picks])
  useEffect(() => { setHover(undefined) }, [picker.spawns, picker.picks])
  return hover ? <SpawnTip map={map} site={hover} close={() => setHover(undefined)}/> : null
}

export function SpawnPicker({ picker: p, busy, features }: { picker: Picker; busy: boolean; features: boolean }) {
  const selected = new Set(p.picks.map(site => site.id))
  const matches = p.filter.trim() ? p.spawns.filter(site => !selected.has(site.id)).slice(0, 20) : []
  return <aside className="inspector editor spawn-picker">
    <div className="editor-head"><MapPin size={17}/><b className="fill">{t('editor.pickSpawns')}</b>
      <IconButton icon={X} label={t('common.cancel')} disabled={busy} onClick={p.cancel}/>
    </div>
    <div className="panel-section stack">
      <label className="spawn-search"><Search size={15}/>
        <input type="search" placeholder={t('editor.spawnSearch')} aria-label={t('editor.spawnSearch')}
          value={p.filter} onChange={e => p.setFilter(e.target.value)} />
      </label>
      {p.failure ? <button className="link" onClick={p.retry}>{p.failure} · {t('common.retry')}</button> :
        <small>{t(!p.ready ? 'common.loading' : !p.spawns.length ? 'kibo.noSites' : 'editor.spawnHelp', { n: p.spawns.length })}</small>}
      <div className="caption"><b>{t('editor.spawnCount', { n: p.picks.length })}</b>
        <button className="link" disabled={busy || !p.picks.length} onClick={p.clear}>{t('common.clear')}</button>
      </div>
    </div>
    <div className="panel-scroll">
      {p.picks.map((site, i) => <div className="spawn-row" key={site.id}>
        <b className={'spawn-index ' + site.kind}>{i+1}</b>
        <SpawnPortraits site={site}/>
        <button className="fill" onClick={() => p.locate(site)} title={label(site)}>
          <span className="line">{label(site)}</span><small>{pointLabel(site)}</small>
        </button>
        <IconButton icon={Crosshair} label={t('kibo.pick')} onClick={() => p.locate(site)}/>
        <IconButton icon={X} label={t('common.delete')} disabled={busy} onClick={() => p.toggleSpawn(site)}/>
      </div>)}
      {!!matches.length && <div className="spawn-matches">
        <small>{t('editor.spawnMatches')}</small>
        {matches.map(site => <div className="spawn-row" key={site.id}>
          <button className="fill" onClick={() => p.locate(site)} title={pointLabel(site)}>
            <span className="line">{label(site)}</span>
          </button>
          <IconButton icon={Plus} label={t('editor.spawnAdd', { name: label(site) })} disabled={busy} onClick={() => p.toggleSpawn(site)}/>
        </div>)}
      </div>}
    </div>
    <div className="panel-footer stack">
      <label className="spawn-origin">{t('editor.origin')}
        <select value={p.start} disabled={busy} onChange={e => {
          p.setStart(e.target.value)
          const origin = p.starts.find(s => s.id === e.target.value)
          if (origin) p.locate(origin.landing)
        }}>
          <option value="">{t('editor.spawnAuto')}</option>
          {(['boss','tp'] as const).map(kind => <optgroup key={kind} label={t('kibo.' + kind)}>
            {p.starts.filter(s => s.kind === kind).map(s => <option key={s.id} value={s.id}>{s.label}</option>)}
          </optgroup>)}
        </select>
      </label>
      <Segments label={t('editor.spawnOrder')} value={p.nearest ? 'near' : 'click'}
        items={[{ key: 'near', title: t('editor.spawnNear') }, { key: 'click', title: t('editor.spawnClick') }]}
        onChange={order => { if (!busy) p.setNearest(order === 'near') }}/>
      <Segments label={t('editor.spawnTravel')} value={p.travel} onChange={mode => { if (!busy) p.setTravel(mode) }}
        items={(['auto','air','ground'] as const).map(key => ({ key, title: t('editor.spawn.' + key) }))}/>
      <div className="spawn-options">
        <Switch label={t('editor.spawnMerge')} disabled={busy} checked={p.merge} onChange={p.setMerge}/>
        <Switch label={t('editor.spawnPatrol')} disabled={busy} checked={p.patrol} onChange={p.setPatrol}/>
      </div>
      <small>{p.merge && t(p.nearest ? 'editor.mergeNear' : 'editor.mergeOrdered')}{t('editor.spawnStart')}{features && t('editor.spawnFeatures')}</small>
      <div className="h-stack">
        <button className="button" disabled={busy} onClick={p.cancel}>{t('common.cancel')}</button>
        <button className="button primary fill" disabled={busy || !p.picks.length} onClick={p.generate}>
          <Waypoints size={16}/>{t(busy ? 'editor.previewing' : 'editor.generateSpawns')}</button>
      </div>
    </div>
  </aside>
}
