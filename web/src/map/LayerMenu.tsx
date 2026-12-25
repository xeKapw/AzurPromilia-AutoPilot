import { Layers } from 'lucide-react'
import { t } from '../text'
import type { KiboSite } from '../kibo'
import { colors } from './Drawing'
import { KiboLayers, type CatalogState } from './KiboCatalog'
import { available, isTeleport, sections, type Layer } from './mapLayers'
import type { LayerPreferences } from './useMapLayers'

export function LayerMenu({ prefs, open, toggle, catalog, choose, picking, source }: {
  prefs: LayerPreferences; open: boolean; toggle: () => void; catalog?: CatalogState
  choose?: (site: KiboSite) => void; picking?: boolean; source?: 'farm' | 'patrol'
}) {
  const { page, layers, set, reset } = prefs
  function show(key: Layer) {
    if (!available[page].includes(key)) return false
    if (picking && key !== 'image' && key !== 'player') return false
    if (source === 'patrol' && key === 'farmShiny' || source === 'farm' && (key === 'special' || key === 'manual')) return false
    return true
  }
  return <>
    <button className="float layer-toggle" aria-expanded={open} onClick={toggle}>
      <Layers size={18}/>{t('find.layers')}
    </button>
    {open && <div className="layer-menu grouped float">
      <div className="caption"><h3>{t('map.layers')}</h3><button className="link" onClick={() => {
        reset()
        if (catalog) { catalog.pick([...catalog.chosen], false); catalog.isolate(false) }
      }}>{t('layer.reset')}</button></div>
      {Object.entries(sections).map(([section, items]) => {
        const keys = items.filter(show)
        if (!keys.length) return null
        return <section key={section}><h4>{t('layer.group.' + section)}</h4>
          {keys.map(key => {
            const kind = key.endsWith('Sites') ? key.slice(0, -5) : ''
            const fixed = page.endsWith('Edit') && (key === 'path' || key === 'points')
            const label = key === 'tpSites' ? 'layer.tpSites' : kind ? 'kibo.' + kind : page === 'discover' && section === 'discoveries' && key !== 'farmShiny'
              ? 'discovery.' + key : 'layer.' + key
            return <label key={key} className="check" title={fixed ? t('layer.fixed') : key === 'coverage' ? t('layer.coverageHint') : undefined}>
              <input type="checkbox" checked={layers[key]} disabled={fixed} onChange={() => set({ ...layers, [key]: !layers[key] })}/>
              {kind && <i className={'site-symbol ' + kind}/>}
              <span className="fill">{t(label)}</span>
              {key in colors && <i style={{ background: colors[key as keyof typeof colors] }}/>}
              {kind && catalog?.ready && <small>{catalog.sites.filter(site => kind === 'tp' ? isTeleport(site) : site.kind === kind).length}</small>}
            </label>
          })}
          {section === 'base' && !picking && (layers.specialSites || layers.eggSites) &&
            <div className="visited-key" title={t('kibo.visitedHint')}>
              {layers.specialSites && <i className="site-symbol special visited"/>}
              {layers.eggSites && <i className="site-symbol egg visited"/>}
              {t('kibo.visited')}
            </div>}
          {section === 'base' && !picking && catalog && choose && <>
            {layers.bossSites && <div className="boss-key">{(['world', 'elite', 'minor'] as const).map(tier =>
              <span key={tier}><i className={'site-symbol boss ' + tier}/>{t(tier === 'world' ? 'kibo.worldBoss' : 'kibo.' + tier)}</span>)}</div>}
            <KiboLayers data={catalog} locate={choose}/>
          </>}
        </section>
      })}
    </div>}
  </>
}
