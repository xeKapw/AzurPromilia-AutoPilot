import { useEffect, useState } from 'react'
import { useActive, useRunningMap } from '../bridge'
import type { Atlas, Point } from '../model'
import { useWorkspace } from '../workspace'
import { fitPoints, latLng, LiveDrawing } from './Drawing'
import { ExploreControls, ExploreStatus, type ExploreMenu } from './ExploreControls'
import { t } from '../text'
import { report } from '../ui'
import { PointCard, usePointCard } from './PointCard'
import { useAtlasMap } from './useAtlasMap'
import { LayerMenu } from './LayerMenu'
import { AtlasSwitcher, MapControls } from './MapControls'
import { TeleportSites } from './KiboCatalog'
import { useMapLayers } from './useMapLayers'

// Running tasks and links into history may temporarily display another atlas.
export function useTaskAtlas(initialPreview?: string) {
  const { home, selectMap, switchingMap, starting } = useWorkspace()
  const active = useActive()
  const [preview, previewMap] = useState(initialPreview)
  const atlas = home?.atlases.find(a => a.id === preview) ?? home?.atlas
  function changeMap(id: string, reset: () => void) {
    if (switchingMap || starting) return
    if (active) {
      previewMap(id)
      reset()
      return
    }
    void selectMap(id).then(() => { previewMap(undefined); reset() }).catch(report)
  }
  return { atlas, previewMap, changeMap, switchingMap }
}

export function useTaskMap(atlas: Atlas | undefined, page: 'egg' | 'chest', storageKey: string = page) {
  const prefs = useMapLayers(page, storageKey)
  const view = useAtlasMap(atlas, prefs.layers.image, storageKey)
  const [menu, setMenu] = useState<'atlas' | 'layers' | ExploreMenu>()
  const { inspect } = useWorkspace()
  const { card, close, events } = usePointCard(view.map, discovery => inspect({ discovery }), () => {
    setMenu(undefined)
    view.setFollow(false)
  })
  function dismiss() { setMenu(undefined); close() }
  view.click.current = dismiss
  useEffect(() => { if (menu) close() }, [menu])
  useEffect(() => {
    if (!menu && !card) return
    const escape = (e: KeyboardEvent) => { if (e.key === 'Escape') dismiss() }
    window.addEventListener('keydown', escape)
    return () => window.removeEventListener('keydown', escape)
  }, [menu, card])
  return { ...view, prefs, atlas, menu, setMenu, card, close, events, dismiss }
}

export function TaskMapControls({ view, points, request, changeMap, mapLocked, visited }: {
  visited?: ReadonlySet<string>
  view: ReturnType<typeof useTaskMap>; points: Point[]; request?: Point[]; changeMap: (id: string) => void; mapLocked?: boolean
}) {
  const { prefs, map, atlas, follow, setFollow, menu, setMenu, card, close, events, dismiss } = view
  const { home, switchingMap, starting } = useWorkspace()
  const active = useActive()
  const liveMap = useRunningMap()
  useEffect(() => { if (mapLocked && menu === 'atlas') setMenu(undefined) }, [mapLocked, menu, setMenu])
  useEffect(() => {
    if (!map || !request?.length) return
    dismiss()
    setFollow(false)
    fitPoints(map, request)
  }, [map, request, setFollow])
  return <>
    {atlas && <div className="atlas-controls">
      <AtlasSwitcher atlas={atlas} atlases={home?.atlases} disabled={mapLocked || switchingMap || starting} open={menu === 'atlas'}
        toggle={() => setMenu(menu === 'atlas' ? undefined : 'atlas')} change={changeMap}/>
    </div>}
    {map && prefs.layers.tpSites &&
      <TeleportSites map={map} events={events} selected={card && !menu ? String(card.item.id) : undefined}/>}
    {map && card && !menu && <PointCard key={card.item.id} map={map} card={card} items={[]} close={close} visited={visited}
      locate={point => map.setView(latLng(point), Math.max(map.getZoom(), 2), { animate: false })}/>}
    {map && active && liveMap === atlas?.id && <LiveDrawing map={map} layers={prefs.layers} follow={follow}/>}
    <div className="map-info">
      {liveMap === atlas?.id && <ExploreStatus/>}
      <span className="map-coords" ref={view.coords} aria-label={t('map.position')}>{t('common.empty')}</span>
    </div>
    <div className="map-top-right">
      <LayerMenu prefs={prefs} open={menu === 'layers'} toggle={() => setMenu(menu === 'layers' ? undefined : 'layers')}/>
    </div>
    <MapControls map={map} atlas={atlas} follow={follow} setFollow={setFollow} player={prefs.layers.player}
      close={dismiss} focus={map && points.length ? () => fitPoints(map, points) : undefined}>
      <ExploreControls menu={menu} change={setMenu} atlas={atlas?.id === home?.atlas.id ? atlas : undefined}
        reveal={() => prefs.set({ ...prefs.layers, player: true })}/>
    </MapControls>
  </>
}
