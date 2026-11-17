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
      ? `观测时玩家位置 · (~${item.player_pose[0].toFixed(0)}, ${item.player_pose[1].toFixed(0)})，非目标坐标`
      : '仅感知 · 未定位'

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

  return (
    <Panel title="发现" subtitle="北京时间 04:00 刷新周期">
      <div
        className="grid grid-cols-3 gap-3 border-b pb-5"
        title="有效发现按可定位组计数（自动来源门控或记录绑定的人工确认），不等同于独立个体数量"
      >
        {[
          [
            '本周期有效发现',
            entries.filter((e) => e.kind === 'sightings' && isFresh(e.item, refreshCycle) && located(e.item)).length,
          ],
          ['已定位蛋组', eggs.data?.located_count ?? 0],
          ['扫描记录', viewer.data?.runs.length ?? 0],
        ].map(([label, value]) => (
          <div key={label}>
            <div className="font-mono text-2xl tabular-nums">{value}</div>
            <div className="mt-1 text-[11px] text-muted-foreground">{label}</div>
          </div>
        ))}
      </div>
      {health.data?.readonly && <p className="mt-3 text-xs text-warning">只读模式 · 不修改列表</p>}
      {busy && <p className="mt-3 text-xs text-muted-foreground">请停止任务并连接后清空或恢复列表。</p>}
      {error && (
        <p role="alert" className="mt-3 text-sm text-destructive">
          {error.message}
        </p>
      )}
      {message && (
        <p role="status" className="mt-3 text-xs text-primary">
          {message}
        </p>
      )}
      <details className="mt-3 text-xs text-muted-foreground">
        <summary className="cursor-pointer rounded-sm focus-visible:ring-[3px] focus-visible:ring-ring">
          统计口径与排除记录
        </summary>
        <p className="mt-2">
          有效发现按具有合格来源或人工确认坐标的组计数；未定位发现观测 {sightings.data?.unlocated_count ?? 0}{' '}
          条，未定位蛋观测 {eggs.data?.unlocated_count ?? 0} 条。未知分类不是已确认个体，高度数据未提供。
        </p>
        <p className="mt-2">谜题/背景等不计入当前档案；重分类蛋见奇波蛋档案。原始证据保留。</p>
        <div className="mt-3 divide-y" role="list" aria-label="分类排除记录">
          {!excluded.length && <p className="py-2">没有分类排除记录。</p>}
          {excluded.map(({ item, kind }) => (
            <div key={`${kind}:${item.ref}`} role="listitem" className="py-2">
              <p className="break-all">
                {kind === 'eggs' ? '蛋记录' : '发现记录'} · {String(item.id ?? '未编号')} ·{' '}
                {item.boss_site
                  ? `已知Boss点位 ${item.boss_site.name ?? ''}`
                  : classificationLabel(item.classification)}
              </p>
              <Button
                size="sm"
                variant="ghost"
                className="mt-1"
                aria-label={`查看排除证据 · ${String(item.id ?? item.ref)}`}
                onClick={() => setSelected(discoveryKey(kind, item, true))}
              >
                查看排除依据
              </Button>
            </div>
          ))}
        </div>
      </details>
      <Section title="批量管理">
        <p className="mb-2 text-xs text-muted-foreground">
          只作用于当前地图；隐藏只是不再显示，原始记录不会被删除。
        </p>
        {(['sightings', 'eggs'] as const).map((kind) => {
          const data = kind === 'sightings' ? sightings.data : eggs.data
          const refs = (data?.groups ?? []).flatMap((item) => item.members?.map((member) => member.ref) ?? [item.ref])
          const hidden = data?.dismissed ?? []
          return (
            <div key={kind} className="mt-2 flex flex-wrap items-center gap-2 text-xs">
              <span className="flex-1">
                {kind === 'eggs' ? '奇波蛋' : '特殊奇波'} · 已隐藏{hidden.length}条
              </span>
              <Button
                size="sm"
                variant="ghost"
                disabled={locked || !refs.length || data === undefined}
                onClick={() => void apply(kind, refs, 'dismiss')}
              >
                清空{kind === 'eggs' ? '奇波蛋' : '特殊奇波'}（可恢复）
              </Button>
              <Button
                size="sm"
                variant="ghost"
                disabled={locked || !hidden.length}
                onClick={() =>
                  void apply(
                    kind,
                    hidden.map((item) => item.ref),
                    'restore',
                  )
                }
              >
                恢复{kind === 'eggs' ? '奇波蛋' : '特殊奇波'}
              </Button>
            </div>
          )
        })}
      </Section>
      <Section title={`发现档案 · ${entries.length} 组${pendingEntries.length ? ` · ${pendingEntries.length}条待确认记录` : ''}`}>
        {sightings.isPending || eggs.isPending ? <p className="text-sm text-muted-foreground">加载发现…</p> : null}
        {!displayed.length && !sightings.isPending && !eggs.isPending && !error && (
          <p className="py-8 text-center text-sm text-muted-foreground">还没有可展示的发现</p>
        )}
        <div className="flex flex-col gap-2">
          {displayed.map(({ item, kind }) => {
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
                  'relative overflow-hidden rounded-lg border p-3 text-left transition-colors hover:bg-muted focus-visible:ring-[3px] focus-visible:ring-ring',
                  selected === key && 'border-primary bg-accent/50',
                )}
              >
                {fresh && (
                  <span
                    className="absolute inset-x-0 top-0 h-0.5"
                    style={{ background: `linear-gradient(90deg,${defs.data?.rainbow.join(',')})` }}
                  />
                )}
                <span className="flex items-center gap-2 text-sm font-medium">
                  <span className={cn('size-2 rounded-full', kind === 'eggs' ? 'bg-warning' : 'bg-primary')} />
                  {item.group_kind === 'sensing_batch' && !located(item)
                    ? `未定位感知批次 · ${item.member_count ?? item.members?.length ?? 1}条来源记录`
                    : `${kind === 'eggs' ? '奇波蛋' : '特殊奇波发现'} · ${String(item.id ?? '未编号')}`}
                  <span className="ml-auto text-[10px] text-muted-foreground">
                    {discoveryStateLabel(item)}
                  </span>
                  {(item.suspected || item.boss_suspect) && (
                    <ShieldQuestion className="size-3.5 text-warning" aria-label="疑似" />
                  )}
                </span>
                {item.boss_suspect && (
                  <span className="mt-1 block text-[11px] text-warning">
                    疑似：靠近Boss {item.boss_suspect.name ?? ''}，可能只是Boss图标
                    {item.coordinate_status === 'boss_suspect_spawn' && '；坐标取旁边的刷新点，非实测'}
                  </span>
                )}
                {locationSummary && (
                  <span className="mt-1 block text-[11px] leading-relaxed text-muted-foreground">{locationSummary}</span>
                )}
                <span className="mt-2 flex items-center gap-2 font-mono text-xs text-muted-foreground tabular-nums">
                  <MapPin className="size-3" />
                  {item.discovery_state === 'pending' ? '等待类别确认' : coordinates(item, kind)}
                </span>
                <span className="mt-2 flex justify-between text-[11px] text-muted-foreground">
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
    </Panel>
  )
}
