import { useEffect, useState } from 'react'
import { useIsMutating, useMutation, useQueryClient } from '@tanstack/react-query'
import { Check, MapPin, Play, RefreshCw, Route, SkipForward, Square, X } from 'lucide-react'
import { Panel } from '@/components/shell/Panel'
import { MapReadinessPanel } from '@/components/shell/MapReadinessPanel'
import { Button } from '@/components/ui/button'
import { Checkbox } from '@/components/ui/checkbox'
import { mapController } from '@/features/map/controller'
import { SpeciesPortrait } from '@/features/map/portraits'
import { api, token } from '@/lib/api'
import {
  currentEggThiefStatus, eggThiefActive, eggThiefCandidateReason, eggThiefPhase,
  eggThiefPlanCurrent, eggThiefPlanForDisplay, eggThiefPlanUsable, eggThiefReason,
  eggThiefSelectable, eggThiefTime, sameEggThiefAttempt, type EggThiefStatus,
} from '@/lib/egg-thief'
import { isTaskActive } from '@/lib/patrol-state'
import { isValidXY } from '@/lib/discovery-utils'
import { cycleStart } from '@/lib/refresh-cycle'
import type { ConfigSchema, HealthStatus } from '@/lib/types'
import { useConfigSchema, useEngineCommand, useHealth, useMapReadiness } from '@/lib/queries'
import { eggThiefStatusKey, useEggThiefHistory, useEggThiefSelection, useEggThiefStatus } from '@/lib/useEggThiefResults'
import { useRefreshCycle } from '@/lib/useRefreshCycle'
import { cn } from '@/lib/utils'
import { useEngine } from '@/stores/engine'
import { useEggThiefUi } from '@/stores/eggThief'
import { useUi } from '@/stores/ui'

function formatHistoryTime(value: number | string) {
  const ms = eggThiefTime(value)
  if (!Number.isFinite(ms) || ms <= 0) return ''
  const d = new Date(ms)
  const pad = (n: number) => String(n).padStart(2, '0')
  return `${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}`
}

function EggEvidencePreview({ url, alt }: { url: string; alt: string }) {
  const [src, setSrc] = useState<string | null>(null)
  const [failed, setFailed] = useState(false)

  useEffect(() => {
    let active = true
    let objectUrl: string | null = null
    setSrc(null)
    setFailed(false)
    fetch(url, { headers: token ? { 'X-Kibo-Token': token } : undefined })
      .then(res => {
        if (!res.ok) throw new Error(`HTTP ${res.status}`)
        return res.blob()
      })
      .then(blob => {
        if (!active) return
        objectUrl = URL.createObjectURL(blob)
        setSrc(objectUrl)
      })
      .catch(() => {
        if (active) setFailed(true)
      })
    return () => {
      active = false
      if (objectUrl) URL.revokeObjectURL(objectUrl)
    }
  }, [url])

  if (failed) return <p className="text-[11px] text-muted-foreground">截图加载失败或文件不存在</p>
  if (!src) return <p className="text-[11px] text-muted-foreground">加载截图中…</p>
  return (
    <img
      src={src}
      alt={alt}
      className="max-h-48 w-full max-w-[220px] rounded-md border bg-muted/30 object-contain"
    />
  )
}

export function EggThiefPanel() {
  const mid = useUi(state => state.mapId)
  const cycle = useRefreshCycle()
  const ui = useEggThiefUi()
  const scopeReady = ui.mapId === mid && ui.cycle === cycle
  const supported = mid === 'sprout_valley' || mid === 'felis'
  const context = useMapReadiness(mid)
  const health = useHealth(), schema = useConfigSchema()
  const { snapshot, connected, bootError } = useEngine()
  const { candidates, results, items, selected } = useEggThiefSelection(mid, supported && context.ready)
  const history = useEggThiefHistory(mid, supported && context.ready)
  const statusQuery = useEggThiefStatus(mid, supported && context.ready)
  const status = currentEggThiefStatus(mid, cycle, statusQuery.data, snapshot.egg_thief)
  const active = eggThiefActive(status)
  const cancelling = status?.status === 'cancelling' || status?.cancel_requested === true
  const qc = useQueryClient()
  const stop = useEngineCommand()
  const commandsPending = useIsMutating({ mutationKey: ['engine-command'] }) > 0
  const previewsPending = useIsMutating({ mutationKey: ['egg-thief-preview'] }) > 0
  const recordingPending = useIsMutating({ mutationKey: ['recording-command'] }) > 0
  const configPending = useIsMutating({ mutationKey: ['config-write'] }) > 0
  const mapPending = useIsMutating({ mutationKey: ['map-management'] }) > 0
  const [message, setMessage] = useState('')
  const [tab, setTab] = useState<'todo' | 'history'>('todo')
  const [expandedHistoryKey, setExpandedHistoryKey] = useState<string | null>(null)
  useEffect(() => {
    useEggThiefUi.getState().scope(mid, cycle)
    setMessage('')
  }, [mid, cycle])

  // 新尝试落地后撤选；首次读取和切页保留默认选择与用户的显式重试。
  useEffect(() => {
    if (scopeReady) useEggThiefUi.getState().observeResults(items)
  }, [items, scopeReady])
  const selectedIds = selected.map(item => item.target_id)
  const selection = JSON.stringify([mid, cycle, ui.includeSuspected, [...selectedIds].sort()])
  const previewPlan = scopeReady && ui.previewSelection === selection ? ui.preview : null
  const plan = eggThiefPlanForDisplay(ui.displayPlan, ui.displayConsumed, mid, cycle)
  const planReady = eggThiefPlanUsable(previewPlan, mid, cycle) && String(candidates.data?.revision) === String(previewPlan?.revision)
  useEffect(() => {
    if (!ui.preview) return
    if (!scopeReady || ui.previewSelection !== selection || !eggThiefPlanCurrent(ui.preview, mid, cycle) ||
        (candidates.data && String(candidates.data.revision) !== String(ui.preview.revision))) {
      useEggThiefUi.getState().clearPreview()
      return
    }
    const timer = window.setTimeout(() => {
      if (useEggThiefUi.getState().preview === ui.preview) useEggThiefUi.getState().clearPreview()
    }, Math.max(0, eggThiefTime(ui.preview.expires_at) - Date.now()))
    return () => window.clearTimeout(timer)
  }, [ui.preview, ui.previewSelection, scopeReady, selection, mid, cycle, candidates.data])

  const readyProblem = !supported ? '当前仅支持新芽山谷与弗利斯城邦' : !connected ? '等待连接后端' :
    health.error ? '运行状态读取失败，请刷新' : !health.data ? '读取运行状态…' :
    health.data.readonly !== false || schema.data?.readonly === true ? '只读模式下无法启动偷蛋' :
    health.data.simulate !== false ? '演示模式下无法自动偷蛋' : schema.error ? '任务配置读取失败，请刷新' :
    snapshot.boot_error || bootError ? '引擎尚未就绪，请查看运行日志' : !schema.data?.ready ? '引擎准备中…' :
    !context.ready ? '地图尚未就绪' : configPending || mapPending || recordingPending ? '正在更新配置或录制，请稍候' :
    snapshot.recording_active ? '请先结束手飞录制' : isTaskActive(snapshot) || active ? '请先停止当前任务' :
    candidates.error ? '蛋巢列表读取失败，请刷新' : results.error ? '偷蛋结果读取失败，请刷新' :
    statusQuery.error ? '任务状态读取失败，请刷新' : !candidates.data || !results.data || !status ? '读取当天蛋巢…' : ''
  const latestStatus = () => currentEggThiefStatus(mid, cycle,
    qc.getQueryData<EggThiefStatus>(eggThiefStatusKey(mid, cycle)), useEngine.getState().snapshot.egg_thief)
  const ensureControl = () => {
    const engine = useEngine.getState(), current = useUi.getState()
    const health = qc.getQueryData<HealthStatus>(['health']), config = qc.getQueryData<ConfigSchema>(['config'])
    if (current.mapId !== mid || current.page !== 'eggthief' || !engine.connected || (mid !== 'sprout_valley' && mid !== 'felis') ||
        health?.readonly !== false || health.simulate !== false || config?.readonly === true ||
        qc.getQueryState(['health'])?.status === 'error' || qc.getQueryState(['config'])?.status === 'error')
      throw new Error('页面或运行状态已变化，请刷新后重试')
  }
  const ensureIdle = (action: 'preview' | 'start') => {
    ensureControl()
    const engine = useEngine.getState(), current = useEggThiefUi.getState()
    if (readyProblem || isTaskActive(engine.snapshot) || engine.snapshot.recording_active || eggThiefActive(latestStatus()) ||
        current.mapId !== mid || current.cycle !== cycle || cycleStart() !== cycle || current.generation !== ui.generation ||
        qc.isMutating({ mutationKey: ['engine-command'] }) > Number(action === 'start') ||
        qc.isMutating({ mutationKey: ['egg-thief-preview'] }) > Number(action === 'preview') ||
        ['config-write', 'map-management', 'recording-command'].some(key => qc.isMutating({ mutationKey: [key] })))
      throw new Error(readyProblem || '页面或任务状态已变化，请重新预览')
  }
  const refresh = () => {
    void qc.invalidateQueries({ queryKey: ['health'] })
    void qc.invalidateQueries({ queryKey: ['config'] })
    void qc.invalidateQueries({ queryKey: ['egg-thief-candidates', mid] })
    void qc.invalidateQueries({ queryKey: ['egg-thief-results', mid] })
    void qc.invalidateQueries({ queryKey: ['egg-thief-history', mid] })
    void qc.invalidateQueries({ queryKey: ['egg-thief-status', mid] })
  }
  const acceptStatus = async (next: EggThiefStatus) => {
    const currentCycle = cycleStart(), key = eggThiefStatusKey(mid, currentCycle)
    if (!currentEggThiefStatus(mid, currentCycle, next)) { refresh(); return }
    await qc.cancelQueries({ queryKey: key })
    qc.setQueryData(key, currentEggThiefStatus(mid, currentCycle, next,
      qc.getQueryData<EggThiefStatus>(key), useEngine.getState().snapshot.egg_thief))
    refresh()
  }
  const showError = (error: Error) => setMessage(eggThiefReason(error.message, null, '操作未完成，请刷新后重试'))
  const preview = useMutation({
    mutationKey: ['egg-thief-preview'], retry: false,
    mutationFn: async () => {
      ensureIdle('preview')
      if (!selectedIds.length) throw new Error('请先选择可执行的蛋巢')
      useEggThiefUi.getState().clearPreview()
      const generation = useEggThiefUi.getState().generation
      const result = await api.eggThiefPreview(mid, selectedIds, ui.includeSuspected)
      if (useUi.getState().mapId !== mid || useUi.getState().page !== 'eggthief' ||
          isTaskActive(useEngine.getState().snapshot) || eggThiefActive(latestStatus()) ||
          !useEggThiefUi.getState().setPreview(result, selection, generation)) return
      if (!result.legs.length || !result.targets.length) setMessage('所选蛋巢暂无可执行路线，请查看各项原因')
      else {
        const pts: [number, number][] = []
        for (const leg of result.legs) {
          if (isValidXY(leg.from)) pts.push([leg.from[0], leg.from[1]])
          if (isValidXY(leg.to)) pts.push([leg.to[0], leg.to[1]])
        }
        for (const t of result.targets) {
          if (isValidXY(t.position)) pts.push([t.position[0], t.position[1]])
        }
        if (pts.length === 1) mapController.flyTo(pts[0][0], pts[0][1])
        else if (pts.length > 1) mapController.fitPoints(pts)
      }
    },
    onMutate: () => setMessage(''), onError: showError,
  })
  const start = useMutation({
    mutationKey: ['engine-command', 'egg-thief-start'], retry: false,
    mutationFn: async () => {
      ensureIdle('start')
      if (!planReady || !previewPlan || !selectedIds.length || !useEggThiefUi.getState().consumePreview(previewPlan))
        throw new Error('请先预览当前所选蛋巢的线路')
      // 与巡航共用实际轨迹图层；用户的覆盖层开关独立保留。
      useUi.getState().setLayer('estimated', true)
      const result = await api.eggThiefStart(mid, previewPlan.plan_id)
      await acceptStatus(result.egg_thief)
    },
    onMutate: () => setMessage(''), onError: error => {
      showError(error)
      if (previewPlan && useEggThiefUi.getState().preview === previewPlan) useEggThiefUi.getState().clearPreview()
      refresh()
    },
  })
  const skip = useMutation({
    mutationKey: ['engine-command', 'egg-thief-skip'], retry: false,
    mutationFn: async () => {
      ensureControl()
      const current = latestStatus()
      if (qc.isMutating({ mutationKey: ['engine-command'] }) > 1 || !current || !eggThiefActive(current) ||
          current.status === 'cancelling' || current.cancel_requested || current.skip_requested ||
          !current.run_id || !current.current_target_id || !current.attempt_id || !sameEggThiefAttempt(current, status))
        throw new Error('目标已切换或正在处理，请等待状态刷新后重试')
      const result = await api.eggThiefSkip(mid, current.run_id, current.current_target_id, current.attempt_id)
      await acceptStatus(result.egg_thief)
    }, onMutate: () => setMessage(''), onError: error => { showError(error); refresh() },
  })
  const busy = commandsPending || previewsPending
  const locked = busy || !!readyProblem
  const canControl = connected && !health.error && !schema.error && health.data?.readonly === false &&
    health.data.simulate === false && schema.data?.readonly !== true
  const stopTask = async () => {
    setMessage('')
    try {
      ensureControl()
      const current = latestStatus()
      if (qc.isMutating({ mutationKey: ['engine-command'] }) || !eggThiefActive(current) ||
          current?.status === 'cancelling' || current?.cancel_requested)
        throw new Error('任务状态已变化，请等待状态刷新后重试')
      const result = await stop.mutateAsync('stop')
      if (result.snapshot?.egg_thief) await acceptStatus(result.snapshot.egg_thief)
      refresh()
    } catch (error) { showError(error instanceof Error ? error : new Error('停止失败，请重试')) }
  }
  const todoItems = items.filter(item => item.result?.status !== 'success')
  const historyItems = history.data?.items ?? []
  const totalCollected = history.data?.total_count ?? historyItems.length
  const failed = todoItems.filter(item => item.result?.status === 'failed' && eggThiefSelectable(item, ui.includeSuspected))
  const selectedSet = new Set(selectedIds)
  const blocked = new Map(plan?.blocked.map(item => [item.target_id, item]))
  const currentTarget = items.find(item => item.target_id === status?.current_target_id)
  const planHeights = plan?.legs.map(leg => leg.cruise_z).filter(Number.isFinite) ?? []
  const planCeilings = plan?.legs.map(leg => leg.clearance?.ceiling_z)
    .filter((height): height is number => typeof height === 'number' && Number.isFinite(height)) ?? []
  const incompleteObstacles = plan?.legs.some(leg => leg.coverage?.mesh === false || leg.coverage?.mesh === 'partial')
  const terrainAboveCeiling = plan?.legs.some(leg => leg.coverage?.warnings.includes('ceiling_below_terrain_max'))

  useEffect(() => {
    if (results.data?.revision !== undefined) {
      void qc.invalidateQueries({ queryKey: ['egg-thief-history', mid] })
    }
  }, [results.data?.revision, mid, qc])

  if (!supported) return <Panel title="偷蛋大王" subtitle="仅支持新芽山谷">
    <p className="text-sm text-muted-foreground">请切换至新芽山谷地图。</p>
  </Panel>
  if (!context.ready) return <MapReadinessPanel title="偷蛋大王" context={context} />
  return (
    <Panel title="偷蛋大王" subtitle={`每日 04:00 刷新 · 累计已偷 ${totalCollected} 枚`} actions={
      <Button size="icon-sm" variant="ghost" aria-label="刷新偷蛋记录" disabled={busy} onClick={refresh}><RefreshCw /></Button>
    } footer={
      <div className="space-y-2">
        {message && <p role="alert" className="text-xs leading-relaxed text-destructive">{message}</p>}
        {active ? <div className="flex gap-2">
          <Button className="flex-1" variant="outline" disabled={!canControl || commandsPending || cancelling || status?.skip_requested || !status?.run_id || !status.current_target_id || !status.attempt_id}
            onClick={() => skip.mutate()}><SkipForward className="size-4" />{status?.skip_requested ? '跳过中…' : '跳过'}</Button>
          <Button variant="destructive" disabled={!canControl || commandsPending || cancelling} onClick={() => void stopTask()}>
            <Square className="size-4" />{cancelling || stop.isPending ? '停止中…' : '停止'}
          </Button>
        </div> : <>
          {readyProblem && <p role="status" className="text-xs text-muted-foreground">{readyProblem}</p>}
          <div className="flex gap-2">
            <Button className="flex-1" variant="outline" disabled={locked || !selectedIds.length} onClick={() => preview.mutate()}>
              <Route className="size-4" />{preview.isPending ? '预览中…' : '预览线路'}
            </Button>
            <Button className="flex-1" disabled={locked || !planReady || !selectedIds.length} onClick={() => start.mutate()}>
              <Play className="size-4" />{start.isPending ? '准备中…' : '自动偷蛋'}
            </Button>
          </div>
          {!readyProblem && !planReady && <p className="text-[11px] text-muted-foreground">{selectedIds.length ? '请先预览线路' : '请先勾选蛋巢'}</p>}
        </>}
      </div>
    }>
      {status && status.status !== 'idle' && <section aria-label="偷蛋任务状态" className={cn(
        'mb-2.5 rounded-xl border p-2.5',
        status.status === 'failed' ? 'border-destructive/40 bg-destructive/10' : 'bg-muted/30',
      )}>
        <div className="flex items-center justify-between gap-2 text-sm font-medium">
          <span className={status.status === 'failed' ? 'text-destructive' : undefined}>{eggThiefPhase(status)}</span>
          <span className="tabular-nums">{status.completed} / {status.total}</span>
        </div>
        {currentTarget && active && <p className="mt-0.5 text-xs text-muted-foreground">{currentTarget.label || '当前蛋巢'}</p>}
        <p className="mt-0.5 text-xs text-muted-foreground">成功 {status.success_count} · 失败 {status.failed_count}</p>
        {status.status === 'failed' && status.reason && (
          <p role="alert" className="mt-1.5 rounded-lg border border-destructive/30 bg-background/80 px-2 py-1.5 text-xs font-medium leading-relaxed text-destructive">
            异常中止：{eggThiefReason(status.reason, status.detail, '任务未完成')}
          </p>
        )}
        {status.status !== 'failed' && status.reason && (
          <p className={cn('mt-1 text-xs leading-relaxed', status.failed_count > 0 ? 'font-medium text-amber-600 dark:text-amber-400' : 'text-muted-foreground')}>
            {eggThiefReason(status.reason, status.detail, '任务未完成')}
          </p>
        )}
      </section>}
      <div className="mb-2.5 grid grid-cols-2 gap-1 rounded-lg bg-muted/60 p-1" role="tablist" aria-label="偷蛋视图切换">
        <button type="button" role="tab" aria-selected={tab === 'todo'} onClick={() => setTab('todo')}
          className={cn('rounded-md px-2.5 py-1.5 text-xs font-medium transition-colors',
            tab === 'todo' ? 'bg-background text-foreground shadow-xs' : 'text-muted-foreground hover:text-foreground')}>
          今日待偷 ({todoItems.length})
        </button>
        <button type="button" role="tab" aria-selected={tab === 'history'} onClick={() => setTab('history')}
          className={cn('rounded-md px-2.5 py-1.5 text-xs font-medium transition-colors',
            tab === 'history' ? 'bg-background text-foreground shadow-xs' : 'text-muted-foreground hover:text-foreground')}>
          历史已偷 ({totalCollected})
        </button>
      </div>
      {tab === 'todo' ? <>
        <div className="flex items-center justify-between gap-2">
          <label className="flex cursor-pointer items-center gap-1.5 text-xs"><Checkbox checked={scopeReady && ui.includeSuspected} disabled={locked}
            onCheckedChange={value => ui.setIncludeSuspected(value === true)} />含疑似</label>
          <div className="flex items-center gap-1">
            <span className="mr-1 text-xs text-muted-foreground">已选 {selectedIds.length}</span>
            <Button size="sm" variant="ghost" className="h-6 px-2 text-xs" disabled={locked || !todoItems.length} onClick={() => ui.choose(Object.fromEntries(todoItems.map(item => [item.target_id, eggThiefSelectable(item, ui.includeSuspected)])))}>全选</Button>
            <Button size="sm" variant="ghost" className="h-6 px-2 text-xs" disabled={locked || !selectedIds.length} onClick={() => ui.choose(Object.fromEntries(todoItems.map(item => [item.target_id, false])))}>清空</Button>
            {!!failed.length && <Button size="sm" variant="ghost" className="h-6 px-2 text-xs" disabled={locked} onClick={() => ui.choose(Object.fromEntries(todoItems.map(item => [item.target_id, failed.includes(item)])))}>重试失败</Button>}
          </div>
        </div>
        {plan && <section className="mt-2.5 rounded-xl border border-primary/30 bg-primary/5 p-2.5" aria-label={ui.displayConsumed ? '本次偷蛋线路' : '偷蛋线路预览'}>
          <p className="text-xs font-medium">{plan.legs.length} 处 · 约 {Math.round(plan.legs.reduce((sum, leg) => sum + (Number.isFinite(leg.distance_m) ? leg.distance_m : 0), 0))}m{planHeights.length ? ` · 最高 ${Math.max(...planHeights).toFixed(0)}m` : ''}{planCeilings.length ? `/${Math.min(...planCeilings).toFixed(0)}m` : ''}</p>
          {incompleteObstacles && <p className="mt-1 text-[11px] text-warning">部分段无网格，已按 60m 高空规划</p>}
          {terrainAboveCeiling && <p className="mt-1 text-[11px] text-warning">部分区域高于飞行上限</p>}
          {!!plan.blocked.length && <p className="mt-1 text-[11px] text-warning">{plan.blocked.length} 处不可执行</p>}
          <ol className="mt-1.5 space-y-0.5 text-[11px] text-muted-foreground">{plan.legs.map((leg, index) => <li key={`${leg.target_id}:${index}`}>
            {index + 1}. {leg.departure.kind === 'teleport' ? (leg.departure.name || '传送点') : '续飞'} → {items.find(item => item.target_id === leg.target_id)?.label || '蛋巢'}
          </li>)}</ol>
        </section>}
        <div className="mt-2 space-y-1.5">
          {candidates.isPending ? <p className="py-6 text-center text-xs text-muted-foreground">读取中…</p> : candidates.error ?
            <p role="alert" className="py-4 text-sm text-destructive">读取失败，请刷新。</p> : !todoItems.length ?
            <div className="rounded-xl border border-dashed px-4 py-6 text-center text-xs text-muted-foreground">{ui.includeSuspected ? '今日暂无待偷蛋巢' : '今日暂无已确认待偷蛋巢'}</div> :
            todoItems.map((item, index) => {
              const selected = selectedSet.has(item.target_id)
              const result = item.result
              const block = blocked.get(item.target_id)
              const reason = block ? eggThiefReason(block.reason, block.detail) : eggThiefCandidateReason(item)
              return <article key={item.target_id} className={cn('rounded-lg border px-2.5 py-2', selected && 'border-primary/50 bg-primary/5')}>
                <div className="flex items-center gap-2">
                  <Checkbox aria-label={`选择${item.label || `蛋巢 ${index + 1}`}`} checked={selected} disabled={locked || !eggThiefSelectable(item, ui.includeSuspected)}
                    onCheckedChange={value => ui.choose({ [item.target_id]: value === true })} />
                  <span className="relative size-5 shrink-0">
                    <SpeciesPortrait icon="egg" name="奇波蛋" className="size-5" />
                    {result?.status === 'failed' && <X aria-hidden className="absolute inset-0 size-5 text-red-600" strokeWidth={3} />}
                  </span>
                  <span className="min-w-0 flex-1 truncate text-xs font-medium">{item.label || `蛋巢 ${index + 1}`}</span>
                  <span className={cn('shrink-0 rounded px-1.5 py-0.5 text-[10px]',
                    item.confirmed ? 'bg-muted text-muted-foreground' : 'bg-amber-500/15 text-amber-600 dark:text-amber-400')}>
                    {item.confirmed ? '已确认' : '疑似'}
                  </span>
                  <Button size="icon-sm" variant="ghost" className="size-6 shrink-0" title="地图定位" aria-label="定位" disabled={!isValidXY(item.position)}
                    onClick={() => isValidXY(item.position) && mapController.flyTo(...item.position)}><MapPin className="size-3.5" /></Button>
                </div>
                {(result?.status === 'failed' || result?.status === 'skipped' || reason) && <div className="mt-1 flex items-center justify-between gap-2 pl-6">
                  <div className="min-w-0 flex-1 text-[11px] leading-snug">
                    {result?.status === 'failed' && <span className="font-medium text-red-600 dark:text-red-400">
                      偷蛋失败{result.reason_code ? ` · ${eggThiefReason(result.reason_code, result.detail, '拾取失败')}` : ''}
                    </span>}
                    {result?.status === 'skipped' && <span className="text-muted-foreground">本次已跳过</span>}
                    {!result && reason && <span className="text-muted-foreground">{reason}</span>}
                  </div>
                  {result?.status === 'failed' && <Button size="sm" variant="outline" className="h-5 shrink-0 px-2 text-[10px]" disabled={locked || !eggThiefSelectable(item, ui.includeSuspected) || selected}
                    onClick={() => ui.choose({ [item.target_id]: true })}>{selected ? '已选重试' : '重试'}</Button>}
                </div>}
              </article>
            })}
        </div>
      </> : <div className="space-y-1.5">
        {history.isPending ? <p className="py-6 text-center text-xs text-muted-foreground">读取历史记录中…</p> : history.error ?
          <p role="alert" className="py-4 text-sm text-destructive">历史记录读取失败，请刷新。</p> : !historyItems.length ?
          <div className="rounded-xl border border-dashed px-4 py-6 text-center text-xs text-muted-foreground">暂无历史偷蛋记录</div> :
          historyItems.map(item => {
            const key = `${item.cycle_start}:${item.target_id}`
            const expanded = expandedHistoryKey === key
            return (
              <article
                key={key}
                onClick={() => setExpandedHistoryKey(prev => (prev === key ? null : key))}
                className={cn(
                  'cursor-pointer rounded-lg border px-2.5 py-2 transition-colors hover:bg-muted/30',
                  expanded && 'border-primary/40 bg-muted/20',
                )}
              >
                <div className="flex items-center gap-2">
                  <span className="relative size-6 shrink-0">
                    <SpeciesPortrait icon="egg" name="奇波蛋" className="size-6" />
                    <span aria-hidden className="absolute -right-0.5 -bottom-0.5 flex size-3.5 items-center justify-center rounded-full bg-emerald-600 text-white shadow-xs">
                      <Check className="size-2.5" strokeWidth={3.5} />
                    </span>
                  </span>
                  <div className="min-w-0 flex-1">
                    <div className="flex items-center gap-1.5">
                      <span className="min-w-0 truncate text-xs font-medium">{item.egg_name || item.label || '奇波蛋'}</span>
                      <span className={cn('shrink-0 rounded px-1.5 py-0.5 text-[10px] font-medium',
                        item.expired ? 'bg-muted text-muted-foreground' : 'bg-emerald-500/15 text-emerald-700 dark:text-emerald-400')}>
                        {item.expired ? '已过期' : '已偷到'}
                      </span>
                    </div>
                    <div className="mt-0.5 flex items-center gap-1.5 text-[11px] text-muted-foreground">
                      {item.egg_name && item.label && item.egg_name !== item.label && <span className="truncate">{item.label}</span>}
                      {formatHistoryTime(item.updated_at) && <span className="shrink-0 tabular-nums">{formatHistoryTime(item.updated_at)}</span>}
                      {isValidXY(item.position) && <button type="button" className="inline-flex shrink-0 items-center gap-0.5 text-muted-foreground hover:text-foreground"
                        onClick={e => { e.stopPropagation(); if (isValidXY(item.position)) mapController.flyTo(...item.position) }}><MapPin className="size-3" />定位</button>}
                    </div>
                  </div>
                </div>
                {expanded && (
                  <div className="mt-2 border-t border-border/60 pt-2 pl-8" onClick={e => e.stopPropagation()}>
                    {item.evidence_url ? (
                      <EggEvidencePreview url={item.evidence_url} alt={item.egg_name || item.label || '偷蛋截图'} />
                    ) : (
                      <p className="text-[11px] text-muted-foreground">该记录未保存截图</p>
                    )}
                  </div>
                )}
              </article>
            )
          })}
      </div>}
    </Panel>
  )
}
