import { useRelief } from './TerrainMap'
import { siteClass } from './KiboCatalog'
import { useEffect, useLayoutEffect, useRef, useState } from 'react'
import type L from 'leaflet'
import { Check, CircleAlert, ImageOff, X } from 'lucide-react'
import type { Discovery, Point } from '../model'
import { displayPoint, localImage } from '../kibo'
import { pointLabel, t, time } from '../text'
import { IconButton, notify, useAction } from '../ui'
import { useWorkspace } from '../workspace'
import { DiscoveryIcon, estimatedDiscovery, markerType } from './DiscoveryIcon'
import { latLng } from './Drawing'
import { pickBestEvidence, Profiles, SiteDetail, useKiboDetail } from './KiboDetail'
import type { MapItem, PointEvents } from './pointEvents'
import './pointCard.css'

export function EggReceiptLink({ item, className }: { item: Discovery; className: string }) {
  const { go, setEggTarget } = useWorkspace()
  const { mapId, eggNestId: nestId, eggTakenAt: takenAt } = item
  if (!nestId || !takenAt) return <span className={className}>{t('find.eggThief')}</span>
  return <button type="button" className={className} title={t('egg.history')}
    onClick={() => { setEggTarget({ mapId, nestId, takenAt }); go('egg') }}>{t('find.eggThief')}</button>
}

export function ReviewButtons({ item }: { item: Discovery }) {
  const { reviewDiscovery } = useWorkspace()
  const { busy, run } = useAction()
  return <div className="review-actions">
    {(['falsePositive', 'caught'] as const).map(state => {
      const active = item.review === state
      const label = t('find.' + state)
      const Glyph = state === 'caught' ? Check : CircleAlert
      return <button key={state} className={state} aria-pressed={active} disabled={busy}
        aria-label={active ? t('find.undo', { state: label }) : label}
        onClick={() => run(async () => {
          await reviewDiscovery(item, active ? '' : state)
          notify(active ? t('find.restored') : t('find.saved', { state: label }))
        })}>
        <Glyph size={14}/>{label}
      </button>
    })}
  </div>
}

function DiscoveryPreview({ item, expanded }: { item: Discovery; expanded: boolean }) {
  const relief = useRelief()
  const { detail, failure, retry } = useKiboDetail(item)
  const [broken, setBroken] = useState('')
  if (markerType(item) === 'manual') return <>
    {item.detail && <p className="point-note">{item.detail}</p>}
    <small>{pointLabel(item.position, relief)} · {time(item.time, true)}</small>
  </>
  const best = detail && pickBestEvidence(detail.evidence)
  const src = localImage(best?.url ?? null)
  const sites = detail?.sites.filter(site => site.species.length) ?? []
  const egg = markerType(item) === 'egg' || item.kind === 'discovery.suspectEgg'
  const candidates = egg ? [] : sites.flatMap(site => site.species).filter((candidate, index, all) =>
    all.findIndex(s => s.id === candidate.id && s.time === candidate.time && s.probability === candidate.probability) === index)
  const observations = item.counts && item.counts.mini + item.counts.world
  return <>
    <div className="point-proof">
      <div className="proof-image">
        {src && src !== broken ? <img alt={t('find.miniProof')} src={src} onError={() => setBroken(src)}/>
          : <><ImageOff size={18}/><small>{t(detail || failure ? 'find.noShot' : 'common.loading')}</small></>}
      </div>
      <div className="point-summary">
        <strong>{t(item.encounter ? 'find.playerPose' : estimatedDiscovery(item) ? 'find.estimate' : 'find.miniProof')}</strong>
        <small>{time(item.time, true)}</small>
        <code>{pointLabel(displayPoint(item), relief)}</code>
        <small>{[observations && t('find.observations', { n: observations }),
          detail?.observations && t('find.photos', { n: detail.observations })].filter(Boolean).join(' · ')}</small>
      </div>
    </div>
    {failure ? expanded ? <button className="link" onClick={retry}>{failure} · {t('common.retry')}</button> : <small>{failure}</small>
      : detail && !egg && (candidates.length ? <>
        <div className="point-caption">
          {t('find.candidates')}
          {candidates.some(c => c.probability != null) && <small>{t('find.spawnRate')}</small>}
        </div>
        <Profiles items={candidates} limit={expanded ? undefined : 3}/>
      </> : <small>{t('kibo.none')}</small>)}
    {expanded ? <ReviewButtons item={item}/> : <small className="point-hint">{t('find.openHint')}</small>}
  </>
}

type Card = { item: MapItem; expanded: boolean }

export function usePointCard(map: L.Map | undefined, select: (item: Discovery) => void, onPin: () => void) {
  const [card, setCard] = useState<Card>()
  const close = () => setCard(undefined)
  const events: PointEvents = {
    hover: item => setCard(prev => prev?.expanded ? prev :
      'position' in item && markerType(item) === 'egg' ? undefined : { item, expanded: false }),
    leave: item => setCard(prev => prev?.item === item && !prev.expanded ? undefined : prev),
    open: (item, context) => {
      if ('position' in item && (!context || markerType(item) === 'manual')) {
        close()
        select(item)
        return
      }
      onPin()
      setCard({ item, expanded: true })
    },
  }
  useEffect(() => {
    if (!map) return
    function dismissHover() { setCard(prev => prev?.expanded ? prev : undefined) }
    map.on('movestart', dismissHover)
    map.getContainer().addEventListener('mouseleave', dismissHover)
    return () => {
      map.off('movestart', dismissHover)
      map.getContainer().removeEventListener('mouseleave', dismissHover)
    }
  }, [map])
  return { card, close, events }
}

export function usePointAnchor(map: L.Map, point: Point, found: boolean, close: () => void) {
  const box = useRef<HTMLElement>(null)
  useLayoutEffect(() => {
    const node = box.current
    if (!node) return
    const anchor = latLng(point)
    const clamp = (n: number, max: number) => Math.max(9, Math.min(n, max - 9))
    function place() {
      if (!node) return
      const { x, y } = map.latLngToContainerPoint(anchor)
      const { x: w, y: h } = map.getSize()
      const width = node.offsetWidth, height = node.offsetHeight
      const gap = found ? 23 : 17
      const above = y > height + gap + 10
      const below = h - y > height + gap + 10
      const vertical = above || below || Math.max(x, w - x) < width + gap + 10
      const top = above || (!below && y > h / 2)
      const left = x > w / 2
      const dx = clamp(vertical ? x - width / 2 : left ? x - width - gap : x + gap, w - width)
      const dy = clamp(vertical ? top ? y - height - gap : y + gap : y - height / 2, h - height)
      node.style.visibility = x < 0 || x > w || y < 0 || y > h ? 'hidden' : 'visible'
      node.style.transform = 'translate3d(' + dx + 'px,' + dy + 'px,0)'
      node.dataset.edge = vertical ? top ? 'bottom' : 'top' : left ? 'right' : 'left'
      node.style.setProperty('--tip', Math.max(16, Math.min(vertical ? x - dx : y - dy, (vertical ? width : height) - 16)) + 'px')
    }
    function checkAnchor() {
      const position = map.latLngToContainerPoint(anchor)
      const size = map.getSize()
      if (position.x < 0 || position.x > size.x || position.y < 0 || position.y > size.y) close()
    }
    const observer = new ResizeObserver(place)
    observer.observe(node)
    map.on('move zoom resize', place).on('moveend', checkAnchor)
    place()
    return () => { observer.disconnect(); map.off('move zoom resize', place).off('moveend', checkAnchor) }
  }, [map, point.x, point.y, found])
  return box
}

export function PointCard({ map, card, items, close, locate, visited }: {
  visited?: ReadonlySet<string>
  map: L.Map; card: Card; items: Discovery[]; close: () => void; locate: (point: Point) => void
}) {
  const { item: original, expanded } = card
  const mark = 'position' in original ? items.find(d => d.id === original.id) : undefined
  const item = mark ?? original
  const found = 'position' in item
  const scanned = !found && visited?.has(item.id)
  const point = found ? displayPoint(item) : item
  const box = usePointAnchor(map, point, found, close)
  if (found && !mark) return null
  const title = found ? t(item.kind) : item.category || t('kibo.' + item.kind)
  return <aside ref={box} className={'point-card' + (expanded ? ' pinned' : '')} role={expanded ? 'region' : 'tooltip'}
    aria-label={title} onContextMenu={e => e.preventDefault()}>
    <section className="point-content">
      <div className="finding-kind">
        {found ? <DiscoveryIcon kind={markerType(item)}/> : <i className={siteClass(item) + (scanned ? ' visited' : '')}/>}
        <strong className="fill">{title}</strong>
        {scanned && <span className="tag">{t('kibo.visited')}</span>}
        {mark?.review && (mark.eggThief && expanded ? <EggReceiptLink item={mark} className="tag"/> :
          <span className="tag">{t(mark.eggThief ? 'find.eggThief' : 'find.' + mark.review)}</span>)}
        {expanded && <IconButton icon={X} label={t('common.close')} onClick={close}/>}
      </div>
      {found ? <DiscoveryPreview item={item} expanded={expanded}/> : <SiteDetail site={item} expanded={expanded} locate={locate}/>}
    </section>
  </aside>
}
