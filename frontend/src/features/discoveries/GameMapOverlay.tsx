import { useEffect, useLayoutEffect, useState } from 'react'
import { Egg, HelpCircle, Sparkles, X } from 'lucide-react'
import { DialogHost } from '@/components/ui/dialog'
import { useDiscoveryReviews, useEggs, useSightings } from '@/lib/queries'
import { useRefreshCycle } from '@/lib/useRefreshCycle'
import { useEngineStream } from '@/lib/useEngineStream'
import { useAppearanceSync } from '@/lib/useAppearance'
import { useUi } from '@/stores/ui'
import { HistoryPanel } from '@/features/history/HistoryPanel'
import { DiscoveriesPanel } from './DiscoveriesPanel'
import { discoveryEntries } from './discovery-entries'
import { gameMapMarkers, layerNames, type GameMapLayer, type Projection } from './game-map-markers'

type View = { generation: number; mapId?: string; projection?: Projection }
type Bridge = {
  addEventListener(type: 'message', cb: (event: MessageEvent<View>) => void): void
  removeEventListener(type: 'message', cb: (event: MessageEvent<View>) => void): void
  postMessage(data: unknown): void
}
const bridge = (window as Window & { chrome?: { webview?: Bridge } }).chrome?.webview
const filterKey = 'apap.game-map.filters'
const categories = Object.keys(layerNames) as GameMapLayer[]
function loadFilters(): Record<GameMapLayer, boolean> {
  const defaults = { special: true, egg: true, suspected: true }
  try {
    const saved = JSON.parse(localStorage.getItem(filterKey) ?? '{}')
    for (const key of categories) if (typeof saved?.[key] === 'boolean') defaults[key] = saved[key]
  } catch { /* Use defaults if the profile is unavailable. */ }
  return defaults
}

function MapContents({ mid, projection }: { mid: string; projection: Projection }) {
  const sightings = useSightings(mid)
  const eggs = useEggs(mid)
  const reviews = useDiscoveryReviews(mid)
  const cycle = useRefreshCycle()
  const [filters, setFilters] = useState(loadFilters)
  const [selected, select] = useState<string | null>(null)
  const [history, setHistory] = useState(false)
  useEffect(() => {
    useUi.getState().syncPatrolMapId(mid)
  }, [mid])
  const marks = reviews.data?.map_id === mid
    ? gameMapMarkers(discoveryEntries(mid, sightings.data, eggs.data), mid, projection,
      reviews.data.reviews, cycle).filter(marker => filters[marker.layer])
    : []
  const active = marks.find(marker => marker.key === selected)
  const neighbors = active ? marks.filter(marker => Math.hypot((marker.x - active.x) * innerWidth,
    (marker.y - active.y) * innerHeight) <= 26) : []
  function close() { select(null); setHistory(false) }
  function toggle(key: GameMapLayer) {
    const value = { ...filters, [key]: !filters[key] }
    setFilters(value)
    if (active?.layer === key && !value[key]) close()
    try { localStorage.setItem(filterKey, JSON.stringify(value)) } catch { /* Session-only preference. */ }
  }
  return <>
    {marks.map(marker => <button key={marker.key} type="button" data-game-hit aria-label={marker.label}
      title={marker.label} className={'game-map-marker ' + marker.layer}
      style={{ left: marker.x * 100 + '%', top: marker.y * 100 + '%' }}
      onClick={() => { select(marker.key); setHistory(false) }}>
      {typeof marker.bearing === 'number' ? <span style={{ transform: 'rotate(' + marker.bearing + 'deg)' }}>↑</span>
        : marker.layer === 'egg' ? <Egg size={17} /> : marker.layer === 'special' ? <Sparkles size={17} /> : <HelpCircle size={17} />}
    </button>)}
    <fieldset data-game-hit aria-label="游戏地图发现图层" className="game-map-filters">
      {categories.map(key => <label key={key}><input type="checkbox" checked={filters[key]}
        onChange={() => toggle(key)} />{layerNames[key]}</label>)}
    </fieldset>
    {active && <aside data-game-hit className="game-map-detail bg-background text-foreground" aria-label="发现详情">
      <div className="sticky top-0 z-10 mb-2 flex items-center justify-between gap-2 bg-background py-1">
        <strong>{history ? '会话记录' : '发现详情'}</strong>
        <button type="button" aria-label="关闭详情" onClick={close}><X size={18} /></button>
      </div>
      {neighbors.length > 1 && <select aria-label="重叠的发现" value={active.key}
        onChange={event => { select(event.target.value); setHistory(false) }}>
        {neighbors.map(marker => <option key={marker.key} value={marker.key}>{marker.label}</option>)}
      </select>}
      {history ? <HistoryPanel /> : <DiscoveriesPanel focus={{ mapId: mid, key: active.key, close,
        visit: runId => { useUi.getState().setRunId(runId); setHistory(true) } }} />}
    </aside>}
    <DialogHost />
  </>
}

export function GameMapOverlay() {
  const [view, setView] = useState<View>({ generation: 0 })
  useEngineStream()
  useAppearanceSync()
  useEffect(() => {
    function receive(event: MessageEvent<View>) {
      const message = event.data
      if (message && Number.isSafeInteger(message.generation)) setView(message)
    }
    bridge?.addEventListener('message', receive)
    bridge?.postMessage('ready')
    return () => bridge?.removeEventListener('message', receive)
  }, [])
  useLayoutEffect(() => {
    if (!view.mapId) return
    let scheduled = 0
    let sent = ''
    function update() {
      scheduled = 0
      const regions = Array.from(document.querySelectorAll('[data-game-hit], [role="dialog"], [role="alertdialog"], [data-radix-popper-content-wrapper]'))
        .map(el => el.getBoundingClientRect()).filter(r => r.width > 0 && r.height > 0)
        .map(r => [r.left/innerWidth, r.top/innerHeight, r.right/innerWidth, r.bottom/innerHeight])
      const key = JSON.stringify(regions)
      if (sent !== key) { sent = key; bridge?.postMessage({ generation: view.generation, regions }) }
    }
    function queue() { if (!scheduled) scheduled = requestAnimationFrame(update) }
    const observer = new MutationObserver(queue)
    observer.observe(document.body, { childList: true, attributes: true, subtree: true, characterData: true })
    window.addEventListener('resize', queue)
    document.addEventListener('load', queue, true)
    update()
    return () => {
      cancelAnimationFrame(scheduled)
      observer.disconnect()
      window.removeEventListener('resize', queue)
      document.removeEventListener('load', queue, true)
    }
  }, [view])
  return <main className="game-map-overlay">{view.mapId && view.projection &&
    <MapContents key={view.mapId} mid={view.mapId} projection={view.projection} />}</main>
}
