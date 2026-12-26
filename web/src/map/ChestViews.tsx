import { useCallback, useEffect, useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import { Camera, ChevronLeft, ChevronRight, Expand, Grid2X2, ImageOff, ZoomIn, ZoomOut, X } from 'lucide-react'
import type { ChestView, DailyChestMarker } from '../model'
import { t, time } from '../text'
import { Dialog, IconButton } from '../ui'
import type { chestRecords } from './chestRecords'

type Row = ReturnType<typeof chestRecords>['rows'][number]
type Target = { id: string; stamp: string; x: number; pinned: boolean; index?: number }
const directions = ['dailyChests.north', 'dailyChests.east', 'dailyChests.south', 'dailyChests.west']
const caption = (view: ChestView) => t(directions[view.direction]) +
  (view.estimated ? ' · ' + t('dailyChests.estimated') : '')

export function useChestViews(rows: Row[]) {
  const [target, setTarget] = useState<Target>()
  const timer = useRef<number | undefined>(undefined)
  const dismissed = useRef<{ id: string; x: number; until: number } | undefined>(undefined)
  const keep = useCallback(() => window.clearTimeout(timer.current), [])
  const hide = useCallback(() => {
    keep()
    timer.current = window.setTimeout(() => setTarget(current => current?.pinned ? current : undefined), 350)
  }, [keep])
  useEffect(() => keep, [keep])
  const show = useCallback((chest: DailyChestMarker, source?: Element, pinned = false) => {
    if (!chest.record?.views?.length) return
    // Removing a modal under the cursor can immediately fire another marker mouseover.
    const rect = source?.getBoundingClientRect()
    const x = rect ? rect.left + rect.width / 2 : 0
    const last = dismissed.current
    if (!pinned && last?.id === chest.id && last.x === x && performance.now() < last.until) return
    keep()
    setTarget({ id: chest.id, stamp: chest.record.recordedAtUtc, x, pinned })
  }, [keep])
  const row = target && rows.find(r => r.chest.id === target.id && r.entry.recordedAtUtc === target.stamp)
  const close = () => {
    if (target) dismissed.current = { id: target.id, x: target.x, until: performance.now() + 250 }
    setTarget(undefined)
  }
  useEffect(() => {
    if (target && !row?.entry.views?.length) setTarget(undefined)
  }, [target, row])
  useEffect(() => {
    if (!target || target.pinned) return
    function escape(e: KeyboardEvent) { if (e.key === 'Escape') setTarget(undefined) }
    window.addEventListener('keydown', escape)
    return () => window.removeEventListener('keydown', escape)
  }, [target])
  const preview = row && target && row.entry.views?.length ? createPortal(
    <Gallery key={target.stamp} row={row} views={row.entry.views} target={target}
      choose={index => { keep(); setTarget({ ...target, pinned: true, index }) }}
      keep={keep} hide={hide} close={close}/>, document.body) : null
  return { show, hide, preview }
}

function Gallery({ row, views, target, choose, keep, hide, close }: {
  row: Row; views: ChestView[]; target: Target; choose: (index?: number) => void
  keep: () => void; hide: () => void; close: () => void
}) {
  const [broken, mark] = useState<string[]>([])
  const [actual, zoom] = useState(false)
  const visible = views.filter(v => v.url && !broken.includes(v.url))
  const selected = target.index == null ? undefined : views[target.index]
  const heading = row.segment.title + ' · ' + t('dailyChests.number', { n: row.index + 1 })
  const label = selected ? heading + ' · ' + caption(selected) : heading
  function step(delta: number) {
    if (!selected || !visible.length) return
    const next = visible[(visible.indexOf(selected) + delta + visible.length) % visible.length]
    choose(views.indexOf(next))
  }
  function picture(view: ChestView) {
    const url = view.url
    return url && !broken.includes(url)
      ? <img src={url} alt={caption(view)} draggable={false} onError={() => mark(old => [...old, url])}/>
      : <span className="chest-view-empty"><ImageOff size={20}/>{t('dailyChests.noImage')}</span>
  }
  const grid = <div className="chest-view-grid">{views.map((view, i) =>
    <button key={view.direction} disabled={!visible.includes(view)} onClick={() => choose(i)}
      aria-label={caption(view) + ' · ' + t('kibo.zoom')}>
      {picture(view)}
      <span className="chest-view-bearing">{caption(view)}</span>
      {visible.includes(view) && <Expand size={17}/>}
    </button>)}</div>
  const meta = <div className="chest-view-meta">
    <span>{time(row.entry.recordedAtUtc)}</span>
    <span>{row.chest.x.toFixed(1)}, {row.chest.y.toFixed(1)}</span>
    <span>{t('dailyChests.viewExpiry')}</span>
  </div>
  if (!target.pinned) {
    const left = target.x > window.innerWidth / 2
    const width = Math.min(840, (left ? target.x : window.innerWidth - target.x) - 34)
    return <section className="chest-view-hover" style={{ width, [left ? 'left' : 'right']: 12 }}
      onMouseEnter={keep} onMouseLeave={hide}>
      <header><Camera size={17}/><strong className="fill">{heading}</strong>
        <IconButton icon={X} label={t('common.close')} onClick={close}/></header>
      {grid}{meta}
    </section>
  }
  return <div className="chest-view-modal" onKeyDown={e => {
    if (e.key === 'ArrowLeft' || e.key === 'ArrowRight') {
      e.preventDefault()
      step(e.key === 'ArrowLeft' ? -1 : 1)
    }
    e.stopPropagation()
  }}>
    <Dialog key={selected ? 'image' : 'grid'} title={label} focusBody close={close}
      className={selected ? 'chest-view-large' : 'chest-view-four'}
      footer={selected ? <>
        <button className="button" onClick={() => { zoom(false); choose() }}><Grid2X2 size={15}/>{t('dailyChests.allViews')}</button>
        <IconButton icon={actual ? ZoomOut : ZoomIn} label={t(actual ? 'dailyChests.fit' : 'dailyChests.original')}
          onClick={() => zoom(!actual)}/>
        <IconButton icon={ChevronLeft} label={t('kibo.previous')} disabled={visible.length < 2} onClick={() => step(-1)}/>
        <IconButton icon={ChevronRight} label={t('kibo.next')} disabled={visible.length < 2} onClick={() => step(1)}/>
      </> : meta}>
      {selected ? <div key={selected.direction} className={'chest-view-image' + (actual ? ' actual' : '')}>
        {picture(selected)}
      </div> : grid}
    </Dialog>
  </div>
}
