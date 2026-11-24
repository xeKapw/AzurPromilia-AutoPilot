import { MapReadinessPanel } from '@/components/shell/MapReadinessPanel'
import { useMapReadiness } from '@/lib/queries'
import { useEffect, useRef, useState } from 'react'
import { confirmAction } from '@/lib/dialogs'
import { Button } from '@/components/ui/button'
import { useArchiveRuns, useReports, useHealth } from '@/lib/queries'
import { useEngine } from '@/stores/engine'
import { isTaskActive } from '@/lib/patrol-state'
import { mapController } from '@/features/map/controller'
import { Panel } from '@/components/shell/Panel'
import { Badge } from '@/components/ui/badge'
import { useViewer } from '@/lib/queries'
import { cn } from '@/lib/utils'
import { useUi } from '@/stores/ui'
import type { PlannedRouteInfo, PlannedWaypoint, RecordedFollowHistory, RecordedPlayback } from '@/lib/types'

function FollowCloseout({ data }: { data: RecordedFollowHistory }) {
  return (
    <section className="mt-3 rounded-lg border bg-card p-2.5">
      <h3 className="font-medium">录制航线跟飞 · {data.route_id}</h3>
      <div className="mt-1.5 space-y-1 text-muted-foreground">
        <p>停止原因：{data.stop_reason ?? '未记录'}</p>
        <p className="tabular-nums">沿路线实测进度：{data.progress_m == null ? '未记录' : `${data.progress_m.toFixed(1)} 米`}</p>
        <p>已确认松键：{data.confirmed_releases.length === 0 ? '无回执' : data.confirmed_releases.map(({ key, held_seconds }) =>
          `${key}${held_seconds == null ? '' : `（持键 ${held_seconds.toFixed(2)} 秒）`}`).join('、')}</p>
        {data.release_error && <p className="text-warning">松键未确认：{data.release_error}</p>}
        {data.cleanup_error && <p className="text-warning">收尾异常：{data.cleanup_error}</p>}
        <p>跟飞进度不代表逐点到达；缺少航点回执不等于未到达。</p>
      </div>
      {data.raw && <details className="mt-2 border-t pt-2">
        <summary className="cursor-pointer font-medium text-muted-foreground">跟飞原始诊断</summary>
        <pre className="mt-2 max-h-48 overflow-auto rounded-md bg-muted p-3 select-text">{JSON.stringify(data.raw, null, 2)}</pre>
      </details>}
    </section>
  )
}

function TrackDispatch({ data }: { data: NonNullable<PlannedRouteInfo['dispatch_summary']> }) {
  const failure = data.failure
  return <details className="mt-2 border-t pt-2 text-xs text-muted-foreground">
    <summary className="cursor-pointer font-medium">输入轨回放{data.processed != null && ` · 已处理 ${data.processed} 个事件`}</summary>
    {data.reason && <p className="mt-1">停止原因：{data.reason}</p>}
    {failure ? <p>第 {failure.seq} 个事件（同刻第 {failure.same_time_seq} 个）：{({ turn: '镜头转向', down: '按下', up: '松开' })[failure.kind]}，{({ sent: '已派发', not_sent: '未派发', unconfirmed: '未获确认' })[failure.state]}{failure.late_ms != null && `；距计划时刻 ${failure.late_ms.toFixed(1)} ms`}。</p> : data.reason && <p>本记录没有该事件的单独回执或耗时。</p>}
  </details>
}

function PlaybackDiagnostic({ data }: { data: RecordedPlayback }) {
  const speed = (value: number | null) => value === null ? '未记录' : `${value.toFixed(1)} m/s`
  const sources = { prior: '配置值', prior_or_vo: '配置或视觉运动估计', native_sift: '小地图实测参与规划' }
  return (
    <details className="mt-2 border-t pt-2 text-xs text-muted-foreground">
      <summary className="cursor-pointer font-medium">录制航线复飞诊断</summary>
      <div className="mt-1.5 space-y-1 tabular-nums">
        <p>坐骑配置速度：{speed(data.prior_m_s)} · 最近实测：{speed(data.observed_m_s)}</p>
        <p>最后规划速度：{speed(data.planning_m_s)}（{data.source ? sources[data.source] : '来源未确认'}）</p>
        {data.speed_note && <p>最后未采用实测的原因：{data.speed_note}</p>}
        <p>实际派发：{data.counts ? `停车 ${data.counts.stopped} 次 · 不停 ${data.counts.smooth} 次` : '未记录'}</p>
        {data.w_overlap && <p>全程同持回执：W＋空格 {data.w_overlap.ascend} 次 · W＋Ctrl {data.w_overlap.descend} 次
          {data.w_overlap.unproven > 0 && `；另有 ${data.w_overlap.unproven} 次缺少完整配对`}</p>}
        {data.stop_reason && <p>停车升降原因：{data.stop_reason}</p>}
        {data.interruption && <p>最近一次航中升降中断{data.interruption.waypoint !== null && `（第 ${data.interruption.waypoint} 点）`}：{data.interruption.reason}</p>}
        <p>{data.arrow_wait ? '本次升降后曾等待可信方向箭头；这不是另一次停车升降。' : '等待方向箭头属于保护措施，不计入停车升降次数。'}</p>
      </div>
    </details>
  )
}

interface WaypointRange {
  label: string
  waypoints: PlannedWaypoint[]
  isSingle: boolean
}

function compressWaypointRanges(unreached: PlannedWaypoint[], allWaypoints: PlannedWaypoint[]): WaypointRange[] {
  if (unreached.length === 0) return []
  const indexed = unreached
    .map((wp) => ({
      index: allWaypoints.indexOf(wp) + 1,
      wp,
    }))
    .filter((it) => it.index > 0)
    .sort((a, b) => a.index - b.index)

  if (indexed.length === 0) return []

  const ranges: WaypointRange[] = []
  let startIdx = indexed[0].index
  let endIdx = indexed[0].index
  let groupWps = [indexed[0].wp]

  for (let i = 1; i < indexed.length; i++) {
    const cur = indexed[i]
    if (cur.index === endIdx + 1) {
      endIdx = cur.index
      groupWps.push(cur.wp)
    } else {
      ranges.push({
        label: startIdx === endIdx ? `${startIdx}` : `${startIdx}-${endIdx}`,
        waypoints: groupWps,
        isSingle: startIdx === endIdx,
      })
      startIdx = cur.index
      endIdx = cur.index
      groupWps = [cur.wp]
    }
  }

  ranges.push({
    label: startIdx === endIdx ? `${startIdx}` : `${startIdx}-${endIdx}`,
    waypoints: groupWps,
    isSingle: startIdx === endIdx,
  })

  return ranges
}

/* 运行记录（DESIGN.md §5.4）。旧版把「记录」下拉塞在地图顶栏里，和实时巡航混在一起；
 * 这里单独成页：选中一条记录，地图显示那次的计划航线与实际轨迹（轨迹图层见 TASKS.md F2）。 */
export function HistoryPanel() {
  const { mapId, runId, setRunId } = useUi()
  const mapContext = useMapReadiness(mapId)
  const viewer = useViewer(mapId, runId)
  const reports = useReports(mapId)
  const archive = useArchiveRuns(mapId)
  const health = useHealth()
  const busy = useEngine((state) => !state.connected || isTaskActive(state.snapshot))
  const [message, setMessage] = useState('')
  const [confirming, setConfirming] = useState(false)
  const [showArchive, setShowArchive] = useState(false)
  const context = useRef({ mapId, runId })
  if (context.current.mapId !== mapId || context.current.runId !== runId) context.current = { mapId, runId }
  useEffect(() => {
    setMessage('')
    setShowArchive(false)
  }, [mapId])
  const locked = busy || health.data?.readonly !== false || archive.isPending || confirming
  const runs = viewer.data?.runs ?? []
  const archivedRuns = reports.data?.archived_runs ?? viewer.data?.archived_runs ?? []
  const manage = async (action: 'archive' | 'restore', requestedIds?: string[]) => {
    if (locked) return
    setConfirming(true)
    const origin = context.current
    try {
      // 每次打开确认都从后端枚举全图报告，不用可能截断或陈旧的列表推断全部。
      const preview = await reports.refetch()
      if (preview.error || !preview.data) throw preview.error ?? new Error('报告预览失败')
      const source = action === 'archive' ? preview.data.runs : preview.data.archived_runs
      const ids = requestedIds ?? source.map((r) => r.id)
      if (!ids.length) {
        setMessage('没有待操作的记录。')
        return
      }
      if (ids.some((id) => !source.some((r) => r.id === id))) throw new Error('记录已变化，请重新选择')
      if (
        !(await confirmAction(
          `确认${action === 'archive' ? '清空当前地图记录列表（可恢复）' : '恢复归档记录'}，共 ${ids.length} 份报告？只修改归档索引，不删除或搬移原报告、截图，不影响发现、每日访问、配置或航线。确认期间新生成的报告不在本次集合内。`,
        ))
      )
        return
      if (useUi.getState().mapId !== mapId || context.current !== origin) {
        setMessage('地图或所选记录已变化，请重新确认。')
        return
      }
      const result = await archive.mutateAsync({ action, ids })
      if (useUi.getState().mapId === mapId)
        setMessage(`已${action === 'archive' ? '归档' : '恢复'} ${result.changed} 份报告，原始文件保留。`)
    } catch (error) {
      if (useUi.getState().mapId === mapId)
        setMessage(error instanceof Error ? error.message : '操作失败，列表未确认修改。')
    } finally {
      setConfirming(false)
    }
  }
  const history = Object.entries(viewer.data?.history ?? {}).sort(([a], [b]) => b.localeCompare(a))

  const totalPlannedWps =
    viewer.data?.total_planned_waypoints ??
    viewer.data?.planned_routes.reduce((acc, r) => acc + (r.waypoints?.length ?? 0), 0) ??
    0
  const totalUnreachedWps =
    viewer.data?.total_unreached_waypoints ??
    viewer.data?.planned_routes.reduce(
      (acc, r) => acc + (r.unreached_count ?? r.waypoints.filter((w) => w.reached !== true && w.status !== 'unconfirmed').length),
      0,
    ) ??
    0
  const totalUnconfirmedWps = viewer.data?.total_unconfirmed_waypoints ??
    viewer.data?.planned_routes.reduce((acc, r) => acc + r.waypoints.filter((w) => w.status === 'unconfirmed').length, 0) ?? 0
  const totalReachedWps = viewer.data?.total_reached_waypoints ??
    Math.max(0, totalPlannedWps - totalUnreachedWps - totalUnconfirmedWps)

  useEffect(() => {
    if (!viewer.data?.run_id) return
    const points = [...viewer.data.planned_routes.flatMap((r) => r.waypoints), ...viewer.data.trajectory]
      .filter((p) => Number.isFinite(p.x) && Number.isFinite(p.y))
      .map((p) => [p.x, p.y] as [number, number])
    return mapController.onReady(() => mapController.fitPoints(points))
    // 仅切记录 / 地图时自动聚焦，不在后台刷新时抢占用户视口。
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [viewer.data?.run_id, mapId])

  if (!mapContext.ready) return <MapReadinessPanel title="记录" context={mapContext} />

  return (
    <Panel title="记录" subtitle={`${runs.length} 次运行 · ${archivedRuns.length} 份归档`}>
      <div className="mb-4 border-b pb-4">
        <p className="mb-2 text-xs text-muted-foreground">清空仅归档当前地图列表，可恢复；原始报告和截图保留。</p>
        {health.data?.readonly && <p className="mb-2 text-xs text-warning">只读模式 · 不修改归档索引</p>}
        {busy && <p className="mb-2 text-xs text-muted-foreground">请停止任务并连接后清空或恢复记录。</p>}
        <div className="flex flex-wrap gap-2">
          <Button size="sm" variant="outline" disabled={locked || !runs.length} onClick={() => void manage('archive')}>
            清空记录（可恢复）
          </Button>
          <Button size="sm" variant="ghost" onClick={() => setShowArchive(!showArchive)} aria-expanded={showArchive}>
            归档列表 · {archivedRuns.length}
          </Button>
        </div>
        {message && (
          <p role="status" className="mt-2 text-xs text-muted-foreground">
            {message}
          </p>
        )}
        {archive.error && (
          <p role="alert" className="mt-2 text-xs text-destructive">
            {archive.error.message}
          </p>
        )}
        {reports.error && (
          <p role="alert" className="mt-2 text-xs text-destructive">
            {reports.error.message}
          </p>
        )}
        {showArchive && (
          <div className="mt-3 space-y-2">
            <Button
              size="sm"
              variant="outline"
              disabled={locked || !archivedRuns.length}
              onClick={() => void manage('restore')}
            >
              恢复全部归档
            </Button>
            {!archivedRuns.length && <p className="text-xs text-muted-foreground">当前地图没有归档记录。</p>}
            {archivedRuns.map((r) => (
              <div key={r.id} className="flex items-center gap-2 border-b py-2">
                <Button
                  size="sm"
                  variant="ghost"
                  className="min-w-0 flex-1 justify-start"
                  onClick={() => setRunId(r.id)}
                  title={r.id}
                >
                  查看归档 · {r.id}
                </Button>
                <Button size="sm" variant="ghost" disabled={locked} onClick={() => void manage('restore', [r.id])}>
                  恢复此记录
                </Button>
              </div>
            ))}
          </div>
        )}
        {viewer.data?.run_archived && <p className="mt-2 text-xs text-warning">正在查看归档报告；不改变归档状态。</p>}
      </div>
      {viewer.error && (
        <p role="alert" className="mb-3 text-xs text-destructive">
          {viewer.error.message}
        </p>
      )}
      {viewer.data?.run_id && (
        <div className="mb-5 border-b pb-4 text-xs">
          <p className="font-medium">{viewer.data.status}</p>
          {viewer.data.recorded_follow && <FollowCloseout data={viewer.data.recorded_follow} />}
          <dl className="mt-3 grid grid-cols-2 gap-2 text-muted-foreground">
            <dt>运行判定</dt>
            <dd className={viewer.data.run_passed === false ? 'text-destructive' : 'text-primary'}>
              {viewer.data.run_passed === true ? '通过' : viewer.data.run_passed === false ? '未通过' : '未提供'}
            </dd>
            <dt>按键脉冲</dt>
            <dd className="font-mono tabular-nums">{viewer.data.pulse_count ?? '未提供'}</dd>
          </dl>
          {totalPlannedWps > 0 && (
            <div className="mt-3 flex items-center justify-between rounded-lg border bg-card p-2.5">
              <div>
                <div className="text-[11px] font-medium text-muted-foreground">规划航点到达概况</div>
                <div className="mt-0.5 text-xs font-semibold tabular-nums">
                  已到达 {totalReachedWps} / 共 {totalPlannedWps} 点
                </div>
              </div>
              <div className="flex flex-wrap justify-end gap-1">
                {totalUnreachedWps > 0 && <Badge tone="danger" dot>未到达 {totalUnreachedWps} 点</Badge>}
                {totalUnconfirmedWps > 0 && <Badge>无逐点回执 {totalUnconfirmedWps} 点</Badge>}
                {totalUnreachedWps === 0 && totalUnconfirmedWps === 0 && <Badge tone="success" dot>全部到达</Badge>}
              </div>
            </div>
          )}
          <p className="mt-3 leading-relaxed text-muted-foreground">{viewer.data.geometry_source_note}</p>
          <p className="mt-2 leading-relaxed text-muted-foreground">{viewer.data.trajectory_note}</p>
          {!viewer.data.report_coverage && (
            <p className="mt-2 text-warning">该记录未提供覆盖半径，不绘制历史覆盖带。</p>
          )}
        </div>
      )}
      {viewer.data?.run_id && viewer.data.planned_routes && viewer.data.planned_routes.length > 0 && (
        <div className="mb-5 border-b pb-4 text-xs">
          <div className="mb-2.5 flex items-center justify-between font-medium text-muted-foreground">
            <span>规划航线与航点执行明细</span>
            {totalUnreachedWps > 0 && (
              <span className="text-[11px] font-bold text-destructive">共 {totalUnreachedWps} 个点未到达</span>
            )}
          </div>
          <div className="flex flex-col gap-2">
            {viewer.data.planned_routes.map((r, rIdx) => {
              const unreached = r.waypoints.filter((w) => w.reached !== true && w.status !== 'unconfirmed')
              const unconfirmedCount = r.unconfirmed_count ?? r.waypoints.filter((w) => w.status === 'unconfirmed').length
              const reachedCount = r.reached_count ?? r.waypoints.length - unreached.length - unconfirmedCount
              const isExecuted = viewer.data?.recorded_follow?.route_id === r.route_id || r.attempted === true ||
                (viewer.data?.routes_completed?.some((c) => c.route_id === r.route_id) ?? false) ||
                (viewer.data?.current_route as { route_id?: string } | undefined)?.route_id === r.route_id ||
                Boolean(r.recorded_playback || r.dispatch_summary) ||
                r.waypoints.some((w) => w.reached || w.status === 'target' || w.status === 'skipped')
              const isNotRun = reachedCount === 0 && !isExecuted

              if (isNotRun) {
                return (
                  <div
                    key={r.route_id || rIdx}
                    className="flex items-center justify-between rounded-lg border border-border/40 bg-muted/20 px-3 py-2 text-xs text-muted-foreground"
                  >
                    <span className="truncate pr-2 font-medium">{r.name || `航线 ${r.route_id}`}</span>
                    <span className="shrink-0 rounded bg-muted/60 px-1.5 py-0.5 text-[11px] font-medium text-muted-foreground">
                      未运行 · {r.waypoints.length} 点
                    </span>
                  </div>
                )
              }

              const ranges = compressWaypointRanges(unreached, r.waypoints)

              return (
                <div
                  key={r.route_id || rIdx}
                  className={cn(
                    'rounded-lg border p-2.5 text-xs transition-colors',
                    unreached.length > 0 ? 'border-destructive/40 bg-destructive/5' : 'bg-card',
                  )}
                >
                  <div className="flex items-center justify-between font-medium">
                    <span className="truncate pr-2 font-semibold text-foreground">
                      {r.name || `航线 ${r.route_id}`}
                    </span>
                    <span
                      className={cn(
                        'shrink-0 tabular-nums font-medium',
                        unreached.length > 0 ? 'text-destructive font-bold' : unconfirmedCount > 0 ? 'text-muted-foreground' : 'text-primary',
                      )}
                    >
                      {unconfirmedCount > 0 ? `无逐点回执 ${unconfirmedCount} 点` : `${reachedCount}/${r.waypoints.length} 到达`}
                    </span>
                  </div>
                  {r.dispatch_summary && <TrackDispatch data={r.dispatch_summary} />}
                  {r.recorded_playback && <PlaybackDiagnostic data={r.recorded_playback} />}
                  {unreached.length > 0 && (
                    <div className="mt-2 flex flex-col gap-1.5 border-t border-destructive/20 pt-2">
                      <div className="text-[11px] font-medium text-destructive">未到达点位（点击聚焦）：</div>
                      <div className="flex flex-wrap gap-1.5">
                        {ranges.map((rg) => (
                          <button
                            key={rg.label}
                            type="button"
                            onClick={() => {
                              if (rg.isSingle) {
                                mapController.flyTo(rg.waypoints[0].x, rg.waypoints[0].y)
                              } else {
                                mapController.fitPoints(rg.waypoints.map((w) => [w.x, w.y] as [number, number]))
                              }
                            }}
                            title={
                              rg.isSingle
                                ? `航点 #${rg.label}${rg.waypoints[0].skip_reason ? ` (${rg.waypoints[0].skip_reason})` : ''} · 点击对焦`
                                : `航点 #${rg.label}（共 ${rg.waypoints.length} 点）· 点击框选视野`
                            }
                            className="flex items-center justify-center rounded border border-destructive/30 bg-destructive/15 px-2 py-0.5 font-mono text-[11px] font-bold text-destructive transition-colors hover:bg-destructive hover:text-white"
                          >
                            {rg.label}
                          </button>
                        ))}
                      </div>
                    </div>
                  )}
                </div>
              )
            })}
          </div>
        </div>
      )}
      {viewer.data?.run_id && (
        <details className="mb-4 text-xs">
          <summary className="cursor-pointer font-medium text-muted-foreground">定位与几何诊断</summary>
          {Array.isArray(viewer.data.missing_route_ids) && viewer.data.missing_route_ids.length > 0 && (
            <p className="mt-2 text-warning">
              缺失航线快照：{viewer.data.missing_route_ids.map(String).join('、')}。不把当前库补全当作历史原貌。
            </p>
          )}
          <p className="mt-2 text-muted-foreground">
            目录坐标是按刷新点关联推测的，不是实测落点。
          </p>
          <h3 className="mt-3 font-medium">TP观测 / 预测与实测</h3>
          <pre className="mt-2 max-h-48 overflow-auto rounded-md bg-muted p-3 select-text">
            {JSON.stringify(viewer.data.tp_observations ?? [], null, 2)}
          </pre>
          <h3 className="mt-3 font-medium">估计与实测误差</h3>
          <pre className="mt-2 max-h-48 overflow-auto rounded-md bg-muted p-3 select-text">
            {JSON.stringify(viewer.data.estimation_errors ?? [], null, 2)}
          </pre>
        </details>
      )}
      <div className="flex flex-col gap-1">
        {runs.map((r, i) => {
          const active = viewer.data?.run_id === r.id
          const failed = /error|失败|denied/i.test(r.status)
          return (
            <button
              key={r.id}
              aria-pressed={active}
              data-run-id={r.id}
              onClick={() => setRunId(i === 0 ? null : r.id)}
              className={cn(
                'flex flex-col gap-1 rounded-lg px-3 py-2.5 text-left transition-colors hover:bg-muted',
                active && 'bg-accent/60 ring-1 ring-primary/30',
              )}
            >
              <span className="flex items-center gap-2 text-sm">
                <span className={cn('size-1.5 shrink-0 rounded-full', failed ? 'bg-destructive' : 'bg-primary')} />
                <span className="flex-1 tabular-nums">
                  {new Date(r.modified * 1000).toLocaleString('zh-CN', { hour12: false })}
                </span>
                <span className="font-mono text-[11px] text-muted-foreground">{r.id.slice(0, 6)}</span>
              </span>
              <span className="line-clamp-2 pl-3.5 text-xs text-muted-foreground" title={r.status}>
                {r.route_summary || r.id} · {r.status || '—'}
              </span>
            </button>
          )
        })}
        {runs.length === 0 && <p className="py-8 text-center text-sm text-muted-foreground">当前列表没有未归档记录</p>}
      </div>
      {history.length > 0 && (
        <div className="mt-6">
          <div className="mb-2 text-xs font-medium text-muted-foreground">每日访问点位</div>
          <div className="flex flex-col gap-1">
            {history.map(([day, n]) => (
              <div key={day} className="flex items-center gap-3 text-xs">
                <span className="w-20 text-muted-foreground tabular-nums">{day.slice(5)}</span>
                <div className="h-1.5 flex-1 overflow-hidden rounded-full bg-muted">
                  <div
                    className="h-full rounded-full bg-primary/70"
                    style={{ width: `${Math.min(100, (n / Math.max(...history.map(([, v]) => v))) * 100)}%` }}
                  />
                </div>
                <span className="w-10 text-right tabular-nums">{n}</span>
              </div>
            ))}
          </div>
        </div>
      )}
    </Panel>
  )
}
