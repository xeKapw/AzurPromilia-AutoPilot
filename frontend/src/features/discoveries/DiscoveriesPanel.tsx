import { confirmAction } from '@/lib/dialogs'
import { MapReadinessPanel } from '@/components/shell/MapReadinessPanel'
import { useMapReadiness } from '@/lib/queries'
import { useEffect, useRef, useState } from 'react'
import { useEngine } from '@/stores/engine'
import { isTaskActive } from '@/lib/patrol-state'
import { MapPin, ShieldQuestion } from 'lucide-react'
import { Panel, Section } from '@/components/shell/Panel'
import { Button } from '@/components/ui/button'
import { isFresh, located } from '@/features/map/data'
import { mapController } from '@/features/map/controller'
import { useDismiss, useEggs, useHealth, useLayerDefs, useSightings, useViewer } from '@/lib/queries'
import type { Discovery } from '@/lib/types'
import { cn } from '@/lib/utils'
import { useUi } from '@/stores/ui'
import { useRefreshCycle } from '@/lib/useRefreshCycle'
import { DiscoveryEvidence } from './DiscoveryEvidence'
import { TrialDiscoverySection } from './TrialDiscoverySection'
import { FixedEggCatalogSection } from './FixedEggCatalogSection'
import { classificationLabel, discoveryKey, discoveryLocationSummary, discoveryStateLabel, evidenceRecords, excludedEvidence, type EvidenceTarget } from './evidence'

const stamp = (value: number | null) =>
  value == null ? '时间未知' : new Date(value * 1000).toLocaleString('zh-CN', { hour12: false })
const coordinates = (item: Discovery, kind: 'sightings' | 'eggs') =>
  located(item)
    ? `${item.position[0].toFixed(1)}, ${item.position[1].toFixed(1)}`
    : kind === 'sightings' && item.player_pose && Array.isArray(item.player_pose) && item.player_pose.length === 2
      && item.player_pose.every((value) => typeof value === 'number' && Number.isFinite(value))
      ? `附近位置 · (~${item.player_pose[0].toFixed(0)}, ${item.player_pose[1].toFixed(0)})`
      : '未定位'

export function DiscoveriesPanel() {
  const mid = useUi((s) => s.mapId)
  const experimentalUnlocked = useUi((s) => s.experimentalUnlocked)
  const mapContext = useMapReadiness(mid)
  const refreshCycle = useRefreshCycle()
  const sightings = useSightings(mid)
  const eggs = useEggs(mid)
  const viewer = useViewer(mid, null)
  const health = useHealth()
  const defs = useLayerDefs()
  const dismiss = useDismiss(mid)
  const selected = useUi((state) => state.discoverySelection)
  const setSelected = useUi((state) => state.selectDiscovery)
  const [message, setMessage] = useState('')
  const [kindFilter, setKindFilter] = useState<'all' | 'sightings' | 'eggs'>('all')
  const busy = useEngine((state) => !state.connected || isTaskActive(state.snapshot))
  const [confirming, setConfirming] = useState(false)
  const context = useRef({ mid, sightings: sightings.data, eggs: eggs.data })
  if (context.current.mid !== mid || context.current.sightings !== sightings.data || context.current.eggs !== eggs.data)
    context.current = { mid, sightings: sightings.data, eggs: eggs.data }
  useEffect(() => {
    setMessage('')
  }, [mid])
  const locked = busy || health.data?.readonly !== false || dismiss.isPending || confirming
  const entries: EvidenceTarget[] = [
    ...(sightings.data?.groups ?? []).map((item) => ({ item, kind: 'sightings' as const, excluded: false })),
    ...(eggs.data?.groups ?? []).map((item) => ({ item, kind: 'eggs' as const, excluded: false })),
  ].sort((a, b) => (b.item.last_seen ?? 0) - (a.item.last_seen ?? 0))
  const pendingEntries: EvidenceTarget[] = (eggs.data?.pending ?? [])
    .map((item) => ({ item, kind: 'eggs' as const, excluded: false }))
  const displayed = [...entries, ...pendingEntries]
    .sort((a, b) => (b.item.last_seen ?? 0) - (a.item.last_seen ?? 0))
  const excluded = excludedEvidence(sightings.data, eggs.data).filter(({ item }) => item.map_id === mid)
  const active = [...displayed, ...excluded].find(
    ({ item, kind, excluded: isExcluded }) => discoveryKey(kind, item, isExcluded) === selected,
  )
  const error = sightings.error ?? eggs.error ?? dismiss.error
  const apply = async (kind: 'sightings' | 'eggs', refs: string[], action: 'dismiss' | 'restore') => {
    const unique = [...new Set(refs)]
    if (locked || !unique.length) return
    const origin = context.current
    const source = kind === 'eggs' ? origin.eggs : origin.sightings
    setConfirming(true)
    try {
      if (
        !(await confirmAction(
          `确认${action === 'restore' ? '恢复' : '清空（可恢复）'}当前地图的${unique.length}条${kind === 'eggs' ? '奇波蛋' : '特殊奇波'}观测记录？原始文件和截图不会被删除。`,
        ))
      )
        return
      if (
        useUi.getState().mapId !== mid ||
        context.current !== origin ||
        (kind === 'eggs' ? context.current.eggs : context.current.sightings) !== source
      ) {
        setMessage('地图或发现数据已变化，请重新确认。')
        return
      }
      const result = await dismiss.mutateAsync({ kind, refs: unique, action })
      if (useUi.getState().mapId !== mid) return
      setMessage(`已${action === 'restore' ? '恢复' : '清空'}${result.changed}条观测记录，原始证据保留，可恢复。`)
      setSelected(null)
    } catch {
      /* 错误由mutation显示，保留原选择供重试。 */
    } finally {
      setConfirming(false)
    }
  }
  const act = () =>
    active && apply(active.kind, active.item.members?.map((member) => member.ref) ?? [active.item.ref], 'dismiss')
  const copy = async (text: string) => {
    try {
      await navigator.clipboard.writeText(text)
      setMessage('已复制。')
    } catch {
      setMessage('复制失败，请检查剪贴板权限；可从原始JSON选择复制。')
    }
  }

  const onVisit = async (runId: string) => {
    await useUi.getState().setPage('history')
    if (useUi.getState().page === 'history' && useUi.getState().mapId === mid)
      useUi.getState().setRunId(runId)
  }

  if (!mapContext.ready) return <MapReadinessPanel title="发现" context={mapContext} />

  const sightingsCount = displayed.filter((e) => e.kind === 'sightings').length
  const eggsCount = displayed.filter((e) => e.kind === 'eggs').length
  const filteredDisplayed = kindFilter === 'all' ? displayed : displayed.filter((e) => e.kind === kindFilter)

  return (
    <Panel title="发现" subtitle="北京时间 04:00 刷新周期">
      <div
        className="grid grid-cols-3 gap-2"
        title="有效发现按可定位组计数（自动来源门控或记录绑定的人工确认），不等同于独立个体数量"
      >
        {[
          [
            '有效发现',
            entries.filter((e) => e.kind === 'sightings' && isFresh(e.item, refreshCycle) && located(e.item)).length,
            'text-primary',
          ],
          ['已定位蛋组', eggs.data?.located_count ?? 0, 'text-warning'],
          ['扫描记录', viewer.data?.runs.length ?? 0, 'text-foreground'],
        ].map(([label, value, tone]) => (
          <div key={String(label)} className="rounded-xl border border-border/60 bg-muted/25 px-3 py-2.5">
            <div className={cn('font-mono text-xl font-semibold tabular-nums', String(tone))}>{value}</div>
            <div className="mt-0.5 text-[11px] text-muted-foreground">{label}</div>
          </div>
        ))}
      </div>
      {(health.data?.readonly || busy || error || message) && (
        <div className="mt-3 space-y-1.5 text-xs">
          {health.data?.readonly && <p className="rounded-lg border border-warning/30 bg-warning/10 px-2.5 py-1.5 text-warning">只读模式 · 列表不可修改</p>}
          {busy && <p className="rounded-lg border border-border/60 bg-muted/40 px-2.5 py-1.5 text-muted-foreground">请停止任务并连接后再管理列表。</p>}
          {error && <p role="alert" className="rounded-lg border border-destructive/30 bg-destructive/10 px-2.5 py-1.5 text-destructive">{error.message}</p>}
          {message && <p role="status" className="rounded-lg border border-primary/25 bg-primary/5 px-2.5 py-1.5 text-primary">{message}</p>}
        </div>
      )}
      <Section title={`发现档案 · ${entries.length} 组${pendingEntries.length ? ` · ${pendingEntries.length} 条待确认` : ''}`}>
        {sightingsCount > 0 && eggsCount > 0 && (
          <div className="mb-2.5 flex items-center gap-1 rounded-xl bg-muted/60 p-1 text-xs" role="group" aria-label="按类别筛选发现">
            {([
              ['all', `全部 ${displayed.length}`],
              ['sightings', `特殊奇波 ${sightingsCount}`],
              ['eggs', `奇波蛋 ${eggsCount}`],
            ] as const).map(([key, label]) => (
              <button
                key={key}
                type="button"
                onClick={() => setKindFilter(key)}
                className={cn(
                  'flex-1 rounded-lg py-1 text-center text-[11px] font-medium transition-all outline-none focus-visible:ring-[3px] focus-visible:ring-ring',
                  kindFilter === key ? 'bg-card text-foreground shadow-xs' : 'text-muted-foreground hover:text-foreground',
                )}
              >
                {label}
              </button>
            ))}
          </div>
        )}
        {sightings.isPending || eggs.isPending ? <p className="py-6 text-center text-xs text-muted-foreground">加载发现…</p> : null}
        {!filteredDisplayed.length && !sightings.isPending && !eggs.isPending && !error && (
          <div className="rounded-xl border border-dashed border-border/70 bg-muted/20 px-4 py-8 text-center">
            <p className="text-sm font-medium text-muted-foreground">还没有可展示的发现</p>
            <p className="mt-1 text-xs text-muted-foreground/80">完成巡航扫描后，定位到的特殊奇波与奇波蛋会显示在这里。</p>
          </div>
        )}
        <div className="flex flex-col gap-2">
          {filteredDisplayed.map(({ item, kind }) => {
            const key = `${kind}:${item.group_id ?? item.ref}`
            const fresh = kind === 'sightings' && isFresh(item, refreshCycle)
            const locationSummary = discoveryLocationSummary(item,
              evidenceRecords(kind === 'eggs' ? eggs.data : sightings.data, kind, mid))
            return (
              <button
                key={key}
                data-discovery-key={key}
                aria-pressed={selected === key}
                onClick={() => {
                  setSelected(selected === key ? null : key)
                  if (item.discovery_state !== 'pending' && located(item)) {
                    mapController.flyTo(...item.position)
                  } else if (
                    kind === 'sightings' &&
                    item.player_pose &&
                    Array.isArray(item.player_pose) &&
                    item.player_pose.length === 2 &&
                    item.player_pose.every(Number.isFinite)
                  ) {
                    mapController.flyTo(item.player_pose[0], item.player_pose[1])
                  }
                }}
                className={cn(
                  'relative overflow-hidden rounded-xl border p-3 text-left transition-all focus-visible:ring-[3px] focus-visible:ring-ring',
                  selected === key
                    ? 'border-primary/45 bg-primary/[0.06] shadow-xs'
                    : 'border-border/60 bg-card/50 hover:border-border hover:bg-muted/45',
                )}
              >
                {fresh && (
                  <span
                    className="absolute inset-x-0 top-0 h-0.5"
                    style={{ background: `linear-gradient(90deg,${defs.data?.rainbow.join(',')})` }}
                  />
                )}
                <span className="flex items-center gap-2 text-[13px] font-medium">
                  <span className={cn('size-2 shrink-0 rounded-full', kind === 'eggs' ? 'bg-warning' : 'bg-primary')} />
                  <span className="min-w-0 flex-1 truncate">
                    {item.group_kind === 'sensing_batch' && !located(item)
                      ? `未定位感知批次 · ${item.member_count ?? item.members?.length ?? 1} 条`
                      : `${kind === 'eggs' ? '奇波蛋' : '特殊奇波'} · ${String(item.id ?? '未编号')}`}
                  </span>
                  <span className="shrink-0 rounded-full border border-border/60 bg-muted/60 px-2 py-0.5 text-[10px] font-normal text-muted-foreground">
                    {discoveryStateLabel(item)}
                  </span>
                  {(item.suspected || item.boss_suspect) && (
                    <ShieldQuestion className="size-3.5 shrink-0 text-warning" aria-label="疑似" />
                  )}
                </span>
                {item.boss_suspect && (
                  <span className="mt-1.5 block rounded-md bg-warning/10 px-2 py-1 text-[11px] text-warning">
                    靠近 Boss {item.boss_suspect.name ?? ''}，可能只是 Boss 图标
                    {item.coordinate_status === 'boss_suspect_spawn' && '（坐标取旁刷新点）'}
                  </span>
                )}
                {locationSummary && (
                  <span className="mt-1.5 block text-[11px] leading-relaxed text-muted-foreground">{locationSummary}</span>
                )}
                <span className="mt-2 flex items-center gap-1.5 font-mono text-[11px] text-muted-foreground tabular-nums">
                  <MapPin className="size-3 shrink-0 text-muted-foreground/70" />
                  <span className="truncate">{item.discovery_state === 'pending' ? '等待类别确认' : coordinates(item, kind)}</span>
                </span>
                <span className="mt-1.5 flex items-center justify-between border-t border-border/40 pt-1.5 text-[11px] text-muted-foreground tabular-nums">
                  <span>{item.observations} 次观测</span>
                  <span>{stamp(item.last_seen)}</span>
                </span>
              </button>
            )
          })}
        </div>
      </Section>
      {active && (
        <Section title={active.excluded ? '分类排除详情' : '发现详情'}>
          <DiscoveryEvidence
            key={`${mid}:${selected}`}
            target={active}
            records={evidenceRecords(active.kind === 'eggs' ? eggs.data : sightings.data, active.kind, mid)}
            runs={[...(viewer.data?.runs ?? []), ...(viewer.data?.archived_runs ?? [])]}
            onCopy={copy}
            onHide={() => void act()}
            pending={locked}
            onVisit={onVisit}
          />
        </Section>
      )}
      <FixedEggCatalogSection key={`catalog:${mid}`} mid={mid} catalog={eggs.data?.fixed_catalog}
        loading={eggs.isPending} failed={Boolean(eggs.error)} />
      {experimentalUnlocked && <TrialDiscoverySection key={mid} mid={mid}
        runs={[...(viewer.data?.runs ?? []), ...(viewer.data?.archived_runs ?? [])]} onVisit={onVisit} />}
      <Section title="列表管理">
        <div className="space-y-2 rounded-xl border border-border/60 bg-muted/20 p-3">
          {(['sightings', 'eggs'] as const).map((kind) => {
            const data = kind === 'sightings' ? sightings.data : eggs.data
            const refs = (data?.groups ?? []).flatMap((item) => item.members?.map((member) => member.ref) ?? [item.ref])
            const hidden = data?.dismissed ?? []
            return (
              <div key={kind} className="flex flex-wrap items-center gap-1.5 border-t border-border/50 pt-2 text-xs first:border-t-0 first:pt-0">
                <span className="min-w-0 flex-1 font-medium">
                  {kind === 'eggs' ? '奇波蛋' : '特殊奇波'}
                  {hidden.length > 0 && <span className="ml-1.5 font-normal text-[11px] text-muted-foreground">已隐藏 {hidden.length}</span>}
                </span>
                <Button
                  size="sm"
                  variant="ghost"
                  className="h-7 px-2 text-xs"
                  disabled={locked || !refs.length || data === undefined}
                  onClick={() => void apply(kind, refs, 'dismiss')}
                >
                  清空
                </Button>
                {hidden.length > 0 && (
                  <Button
                    size="sm"
                    variant="ghost"
                    className="h-7 px-2 text-xs"
                    disabled={locked}
                    onClick={() =>
                      void apply(
                        kind,
                        hidden.map((item) => item.ref),
                        'restore',
                      )
                    }
                  >
                    恢复
                  </Button>
                )}
              </div>
            )
          })}
        </div>
      </Section>
      {(excluded.length > 0 || experimentalUnlocked) && (
        <details className="mt-4 rounded-xl border border-border/60 bg-muted/15 px-3 py-2.5 text-xs text-muted-foreground">
          <summary className="cursor-pointer font-medium text-foreground/80 outline-none focus-visible:ring-[3px] focus-visible:ring-ring">
            已排除记录{excluded.length > 0 ? `（${excluded.length}）` : ''}
          </summary>
          <div className="mt-2 divide-y border-t" role="list" aria-label="分类排除记录">
            {!excluded.length && <p className="py-2">暂无排除记录。</p>}
            {excluded.map(({ item, kind }) => (
              <div key={`${kind}:${item.ref}`} role="listitem" className="flex items-center justify-between gap-2 py-2">
                <p className="min-w-0 flex-1 truncate">
                  {kind === 'eggs' ? '奇波蛋' : '特殊奇波'} · {String(item.id ?? '未编号')} ·{' '}
                  {item.boss_site
                    ? `Boss 点位 ${item.boss_site.name ?? ''}`
                    : classificationLabel(item.classification)}
                </p>
                <Button
                  size="sm"
                  variant="ghost"
                  className="h-7 shrink-0 px-2 text-xs"
                  aria-label={`查看排除证据 · ${String(item.id ?? item.ref)}`}
                  onClick={() => setSelected(discoveryKey(kind, item, true))}
                >
                  查看
                </Button>
              </div>
            ))}
          </div>
        </details>
      )}
    </Panel>
  )
}
