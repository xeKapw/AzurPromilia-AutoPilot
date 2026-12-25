import { useRelief } from './TerrainMap'
import { heightAt } from './relief'
import { useEffect, useMemo, useRef, useState } from 'react'
import type { Map as LeafletMap } from 'leaflet'
import { Crosshair, Search } from 'lucide-react'
import { desktop, request, useTakenNests, useRetentionRevision, useRunningMap, useRunningPlugin } from '../bridge'
import { useWorkspace } from '../workspace'
import { scanStart } from './patrolTime'
import { localImage, type KiboCatalog, type KiboSite, type KiboSpecies } from '../kibo'
import { message, pointLabel, t } from '../text'
import { IconButton } from '../ui'
import { mapPanes, pin, useGroup } from './Drawing'
import { bindPoint, type PointEvents } from './pointEvents'
import { isTeleport, siteVisible, type Layers } from './mapLayers'
import './kibo.css'

export function Portrait({ item }: { item: KiboSpecies }) {
  const url = localImage(item.portrait)
  const [bad, setBad] = useState<string>()
  return <span className="kibo-portrait">{url && url !== bad
    ? <img src={url} alt={item.name} loading="lazy" onError={() => setBad(url)}/>
    : item.name?.slice(0, 1) || '?'}</span>
}

const none: KiboSite[] = []
const emptyVisits: ReadonlySet<string> = new Set()

function useSiteVisits(mapId?: string) {
  const { japanese } = useWorkspace()
  const retention = useRetentionRevision()
  const plugin = useRunningPlugin()
  const running = useRunningMap() === mapId && ['patrol', 'farm', 'farm_shiny', 'explore'].includes(plugin)
  const [saved, setSaved] = useState<{ mapId: string; japanese: boolean; ids: Set<string> }>()
  useEffect(() => {
    if (!desktop || !mapId) return
    let live = true, reading = false, timer = 0
    async function refresh() {
      if (!live || reading || !mapId || document.hidden) return
      reading = true
      const day = scanStart()
      let delay = running ? 2000 : Infinity
      try {
        const ids = await request('visitedSites', { mapId })
        if (!live) return
        setSaved(old => old?.mapId === mapId && old.japanese === japanese &&
          old.ids.size === ids.length && ids.every(id => old.ids.has(id)) ? old : { mapId, japanese, ids: new Set(ids) })
      } catch { delay = 5000 }
      finally { reading = false }
      if (live && !document.hidden) timer = window.setTimeout(refresh, Math.max(50, Math.min(delay, day + 86400050 - Date.now())))
    }
    function resume() {
      window.clearTimeout(timer)
      if (!document.hidden) void refresh()
    }
    // Let the final sparse measurement reach the journal when a task ends.
    timer = window.setTimeout(refresh, running ? 0 : 200)
    document.addEventListener('visibilitychange', resume)
    return () => { live = false; window.clearTimeout(timer); document.removeEventListener('visibilitychange', resume) }
  }, [mapId, japanese, running, retention])
  return saved?.mapId === mapId && saved?.japanese === japanese ? saved.ids : emptyVisits
}

export function useKibo(mapId?: string, field?: ReturnType<typeof useRelief>) {
  const visited = useSiteVisits(mapId)
  const terrain = useRelief()
  const relief = field ?? terrain
  const [catalog, setCatalog] = useState<KiboCatalog>()
  const [failure, setFailure] = useState('')
  const [version, setVersion] = useState(0)
  const taken = useTakenNests(mapId)
  useEffect(() => {
    if (!desktop || !mapId) return
    let live = true
    setFailure('')
    request('kiboCatalog', { mapId }).then(data => {
      if (live && data.mapId === mapId) setCatalog(data)
    }, reason => { if (live) setFailure(message(reason)) })
    return () => { live = false }
  }, [mapId, version])

  const sites = useMemo(() => {
    const raw = catalog?.mapId === mapId ? catalog?.sites ?? none : none
    const ids = new Set(taken?.split('\n'))
    const base = ids.size ? raw.map(site => site.kind === 'egg' && ids.has(site.id) ? { ...site, taken: true } : site) : raw
    if (!relief || !mapId) return base
    return [...base.map(site => ({ ...site, z: heightAt(site, relief), tier: relief.tiers[site.id] })), ...relief.teleports]
  }, [catalog, mapId, relief, taken])
  const species = useMemo(() => {
    const byId = new Map<string, KiboSpecies>()
    for (const site of sites) for (const item of site.species) byId.set(item.id, item)
    return [...byId.values()].sort((a, b) => (a.number ?? Infinity) - (b.number ?? Infinity)
      || a.name.localeCompare(b.name, 'zh-CN'))
  }, [sites])
  return { sites, visited, species, failure, ready: !!catalog && catalog.mapId === mapId, retry: () => setVersion(n => n + 1) }
}

export function useCatalog(data: ReturnType<typeof useKibo>, settings: Layers, page: string) {
  const [selected, setSelected] = useState<string[]>([])
  const [only, isolate] = useState(false)
  useEffect(() => { setSelected([]); isolate(false) }, [page])
  const chosen = useMemo(() => new Set(selected), [selected])
  const { specialSites, eggSites, tpSites, bossSites } = settings
  const visible = useMemo(() => data.sites.filter(site => {
    const match = chosen.size > 0 && site.species.some(item => chosen.has(item.id))
    return match || (!(only && chosen.size) && siteVisible(site, settings))
  }), [data.sites, specialSites, eggSites, tpSites, bossSites, chosen, only])
  function pick(ids: string[], on: boolean) {
    setSelected(prev => on ? [...new Set([...prev, ...ids])] : prev.filter(id => !ids.includes(id)))
  }
  return { ...data, chosen, visible, only, isolate, pick }
}
export type CatalogState = ReturnType<typeof useCatalog>

export function KiboLayers({ data, locate }: { data: CatalogState; locate: (site: KiboSite) => void }) {
  const [search, setSearch] = useState('')
  const { sites, species, chosen, only, isolate, pick } = data
  const query = search.trim().toLowerCase()
  const matches = species.filter(s =>
    [s.name, s.number?.toString().padStart(3, '0'), s.id].some(key => key?.toLowerCase().includes(query)))
  const all = matches.length > 0 && matches.every(item => chosen.has(item.id))
  function find(item: KiboSpecies) {
    const site = sites.find(s => s.species.some(other => other.id === item.id))
    if (!site) return
    pick([item.id], true)
    locate(site)
  }
  return <div className="kibo-layers">

    {data.failure ? <button className="link" onClick={data.retry}>{data.failure} · {t('common.retry')}</button>
      : !sites.length ? <small>{t(data.ready ? 'kibo.noSites' : 'common.loading')}</small> : <>
          <label className="kibo-search"><Search size={15}/>
            <input value={search} placeholder={t('kibo.search')} aria-label={t('kibo.search')}
              onChange={e => setSearch(e.target.value)}/>
          </label>
          {(query || chosen.size > 0) && <>
          <div className="caption">
            <label className="check"><input type="checkbox" checked={only} onChange={e => isolate(e.target.checked)}/>
              {t('kibo.only')}</label>
            <button className="link" disabled={!matches.length} onClick={() => pick(matches.map(s => s.id), !all)}>
              {t(all ? 'common.clear' : 'common.selectAll')}</button>
          </div>
          <div className="kibo-choices">{matches.length ? matches.map(item =>
            <div className="kibo-choice" key={item.id}>
              <label className="check fill">
                <input type="checkbox" checked={chosen.has(item.id)} onChange={e => pick([item.id], e.target.checked)}/>
                <Portrait item={item}/><span className="line">{item.name}</span>
                {item.number != null && <small>#{item.number}</small>}
              </label>
              <IconButton icon={Crosshair} label={t('kibo.pick') + ' · ' + item.name} onClick={() => find(item)}/>
            </div>) : <small>{t('kibo.noSpecies')}</small>}</div>
          {!!chosen.size && <button className="link" onClick={() => pick([...chosen], false)}>{t('kibo.clear')}</button>}

          </>}
      </>}
  </div>
}

export function siteClass(site: KiboSite) {
  return 'site-symbol ' + site.kind + (site.tier ? ' ' + site.tier : '') + (site.kind === 'boss' && isTeleport(site) ? ' teleport' : '')
}

export function siteGlyph(site: KiboSite, chosen?: Set<string>) {
  const species = site.species.find(item => chosen?.has(item.id))
  const node = document.createElement('i')
  node.className = siteClass(site)
  if (site.taken) node.classList.add('collected')
  if (species) {
    node.classList.add('with-portrait')
    node.textContent = species.name.slice(0, 1)
    const url = localImage(species.portrait)
    if (url) {
      const img = document.createElement('img')
      img.alt = species.name
      img.onload = () => node.replaceChildren(img)
      img.src = url
    }
  }
  return node
}

export function TeleportSites({ map, events, selected }: { map: LeafletMap; events: PointEvents; selected?: string }) {
  const relief = useRelief()
  const data = useMemo(() => ({
    visible: relief?.starts.filter(isTeleport).map(site => ({ ...site, tier: relief.tiers[site.id] })) ?? none,
    chosen: new Set<string>(), visited: emptyVisits,
  }), [relief])
  return <KiboSites map={map} data={data} events={events} selected={selected} pane={mapPanes.features}/>
}

export function KiboSites({ map, data, events, selected, passive = false, pane = 'markerPane' }: {
  map: LeafletMap; data: Pick<CatalogState, 'visible' | 'chosen' | 'visited'>; events: PointEvents; selected?: string; passive?: boolean; pane?: string
}) {
  const group = useGroup(map)
  const action = useRef(events)
  action.current = events
  const nodes = useRef(new Map<string, HTMLElement>())
  useEffect(() => {
    for (const site of data.visible) {
      const node = siteGlyph(site, data.chosen)
      const names = [...new Set(site.species.map(s => s.name))]
      const label = [site.category, names.length ? names.join('、') : site.label, pointLabel(site)].filter(Boolean).join(' · ')
      const marker = pin(group, site, node, '', {
        pane,
        zIndexOffset: site.kind === 'tp' ? -800 : site.kind === 'boss' ? -950 : -1200, interactive: !passive, keyboard: false, bubblingMouseEvents: false, riseOnHover: !passive,
      }, node.classList.contains('with-portrait') ? 26 : site.kind === 'tp' ? 16 : site.kind === 'boss' ? site.tier === 'minor' ? 12 : 15 : 10)
      nodes.current.set(site.id, node)
      if (!passive) bindPoint(marker, site, label, action)
    }
    return () => { nodes.current.clear(); group.clearLayers() }
  }, [group, data.visible, data.chosen, passive, pane])
  useEffect(() => {
    for (const [id, node] of nodes.current) node.classList.toggle('visited', data.visited.has(id))
  }, [group, data.visible, data.chosen, passive, pane, data.visited])
  useEffect(() => {
    const node = selected ? nodes.current.get(selected) : undefined
    node?.classList.add('picked-site')
    return () => node?.classList.remove('picked-site')
  }, [data.visible, selected, passive])
  return null
}
