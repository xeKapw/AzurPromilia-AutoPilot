import type L from 'leaflet'
import { eggThiefResultCross, eggThiefResultLabel, type EggThiefResult } from '@/lib/egg-thief'

/** Only expose picked targets in a dedicated layer when the normal egg layer is hidden. */
export const shouldShowEggThiefSelection = (onEggThief: boolean, eggsVisible: boolean, selectedCount: number) =>
  onEggThief && !eggsVisible && selectedCount > 0

export function syncEggThiefSelectionLayer(map: L.Map, group: L.LayerGroup, onEggThief: boolean,
  eggsVisible: boolean, selectedCount: number) {
  if (shouldShowEggThiefSelection(onEggThief, eggsVisible, selectedCount)) {
    if (!map.hasLayer(group)) group.addTo(map)
  } else if (map.hasLayer(group)) map.removeLayer(group)
}

/** 高亮留在图标容器上，异步换图不丢失；颜色由主题CSS统一提供。 */
export function setEggThiefSelectedMarker(element: HTMLElement, targetId?: string) {
  element.classList.toggle('map-egg-selected', Boolean(targetId))
  if (targetId) element.dataset.eggThiefSelected = targetId
  else delete element.dataset.eggThiefSelected
}

/** 图标异步 replaceChildren 后再调用，文字与状态标记始终来自同一结果。 */
export function appendEggThiefResultMarker(element: HTMLElement, result: EggThiefResult | null | undefined) {
  element.querySelector('[data-egg-thief-result]')?.remove()
  if (!result) return
  const overlay = document.createElement('span')
  overlay.dataset.eggThiefResult = result.status
  overlay.style.cssText = 'position:absolute;inset:0;pointer-events:none;'
  const collected = eggThiefResultCross(result)
  const failed = result.status === 'failed'
  if (collected || failed) {
    const mark = document.createElement('span')
    mark.textContent = collected ? '✓' : '✕'
    mark.setAttribute('aria-hidden', 'true')
    const markColor = collected ? '#16a34a' : '#dc2626'
    const markSize = collected ? '32px' : '26px'
    mark.style.cssText = `position:absolute;inset:0;display:flex;align-items:center;justify-content:center;color:${markColor};font-size:${markSize};font-weight:900;line-height:1;text-shadow:0 0 3px white,0 0 3px white,0 1px 2px rgba(0,0,0,.35);`
    overlay.append(mark)
  }
  const label = document.createElement('span')
  label.textContent = eggThiefResultLabel(result)
  const labelColor = collected ? '#15803d' : failed ? '#dc2626' : '#475569'
  label.style.cssText = `position:absolute;top:100%;left:50%;transform:translateX(-50%);margin-top:3px;white-space:nowrap;border-radius:5px;background:rgba(255,255,255,.94);padding:1px 4px;font:600 10px/1.4 sans-serif;color:${labelColor};box-shadow:0 1px 3px rgba(0,0,0,.15);`
  overlay.append(label)
  element.append(overlay)
}
