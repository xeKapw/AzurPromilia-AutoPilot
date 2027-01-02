import { useEffect, useMemo } from 'react'
import L from 'leaflet'
import 'leaflet/dist/leaflet.css'
import type { Atlas, Point } from './model'
import { type RoutePoint } from './communityModel'
import { t } from './text'
import { latLng, mapPanes, planStroke } from './map/Drawing'
import { TaskMapControls, useTaskMap } from './map/TaskMap'
import './map/canvas.css'
import './map/workspace.css'
import './map/patrol.css'

export function CommunityRouteMap({ atlas, points, focus, processed, locked, running, changeMap, select, jump, checked, showArrows }: {
  atlas?: Atlas; points: RoutePoint[]; focus: number; processed: number; locked: boolean; running: boolean
  showArrows: boolean; checked?: Set<string>; changeMap: (map: string) => void; select: (index: number) => void; jump?: Point[]
}) {
  const view = useTaskMap(atlas, 'chest', 'community.chestRoute')
  const { map, box, prefs: { layers } } = view
  const all = useMemo(() => points.flatMap(p => [...p.path, p]), [points])
  useEffect(() => {
    if (!map) return
    const group = L.layerGroup().addTo(map)
    const planned = !checked || checked.size === points.length
    const segment = points[focus]?.segment
    const arrows = L.layerGroup().addTo(group)
    const legs: L.LatLng[][] = []
    points.forEach((p, i) => {
      const hot = focus === i
      const muted = checked && !checked.has(p.id)
      const current = p.segment === segment
      const pane = current ? mapPanes.highlight : mapPanes.route
      const coords = planned ? p.path.map(latLng).filter((p, j, a) => !j || !p.equals(a[j - 1])) : []
      if (layers.path && !muted && coords.length > 1) {
        L.polyline(coords, { ...planStroke(p.walk ? 'ground' : 'air', hot), pane,
          opacity: hot ? 1 : i < processed ? .28 : current ? .98 : .45 }).addTo(group)
        if (current && showArrows) legs.push(coords)
      }
      const last = coords.at(-1)
      if (layers.path && !muted && last) L.polyline([last, latLng(p)], { pane, color: '#fff', weight: 2,
        dashArray: '3 4', interactive: false }).addTo(group)
      if (layers.points && !muted) coords.forEach((at, j) => {
        if (!j) return
        L.circleMarker(at, { pane, radius: 2.6, color: '#fff', weight: 1.3, fillOpacity: 1,
          fillColor: '#1e9984', interactive: false }).addTo(group)
      })
      if (!layers.chests && !hot) return
      const icon = L.divIcon({ className: 'sdk-chest-pin' + (hot ? ' hot' : '') + (muted || i < processed ? ' visited' : ''),
        html: String(i + 1), iconSize: [22, 22], iconAnchor: [11, 11] })
      const title = planned ? t('board.segment', { n: p.segment }) + ' · ' + p.id : p.id
      const marker = L.marker(latLng(p), { icon, zIndexOffset: hot ? 900 : 0, keyboard: !running,
        autoPanOnFocus: false, title }).addTo(group)
      marker.getElement()?.setAttribute('aria-label', title)
      if (!running && !locked) marker.on('click', () => select(i))
    })
    const drawArrows = () => {
      arrows.clearLayers()
      for (const leg of legs) {
        // Approach and departure can retrace the same short spur.
        const pixels = leg.map(at => map.latLngToLayerPoint(at))
        let longest = 52
        let edge = 0
        for (let j = 1; j < pixels.length; j++) {
          const length = pixels[j - 1].distanceTo(pixels[j])
          if (length > longest) { longest = length; edge = j }
        }
        if (edge) {
          const a = pixels[edge - 1]
          const b = pixels[edge]
          const tip = document.createElement('span')
          tip.style.transform = 'rotate(' + (Math.atan2(b.y - a.y, b.x - a.x) + Math.PI / 4) + 'rad)'
          const icon = L.divIcon({ className: 'sdk-chest-arrow', html: tip, iconSize: [10, 10] })
          L.marker(map.layerPointToLatLng(a.add(b).divideBy(2)), {
            icon, interactive: false, keyboard: false, zIndexOffset: -1000,
          }).addTo(arrows)
        }
      }
    }
    drawArrows()
    map.on('zoomend', drawArrows)
    return () => { map.off('zoomend', drawArrows); group.remove() }
  }, [map, points, layers.path, layers.points, layers.chests, focus, processed, running, locked, select, checked, showArrows])
  return <div className="canvas">
    <div ref={box} className="map-surface" aria-label={t('map.title')}/>
    <TaskMapControls view={view} changeMap={changeMap} mapLocked={locked} points={all} request={jump}/>
  </div>
}
