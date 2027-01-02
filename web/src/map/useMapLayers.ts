import { useState } from 'react'
import { mapLayers, readMapLayers, mapLayerVersion, type Layers, type MapPage } from './mapLayers'

function read(page: MapPage, key: string) {
  try { return readMapLayers(page, JSON.parse(localStorage.getItem('apap.layers.1.' + key) || 'null')) }
  catch { return mapLayers(page) }
}

export function useMapLayers(page: MapPage, key: string = page) {
  const [state, update] = useState(() => ({ page, key, layers: read(page, key) }))
  if (state.page !== page || state.key !== key) update({ page, key, layers: read(page, key) })
  function set(next: Layers) {
    const layers = mapLayers(page, next)
    update({ page, key, layers })
    try { localStorage.setItem('apap.layers.1.' + key, JSON.stringify({ ...layers, mapLayerVersion })) } catch { /* Session only. */ }
  }
  return { page, layers: state.layers, set, reset: () => set(mapLayers(page)) }
}
export type LayerPreferences = ReturnType<typeof useMapLayers>
