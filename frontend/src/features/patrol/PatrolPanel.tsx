import { useQueryClient } from '@tanstack/react-query'
import { Crosshair, Pause, Play, RotateCcw, Square } from 'lucide-react'
import { AlertDialog } from 'radix-ui'
import { useCallback, useEffect, useRef, useState } from 'react'
import { Panel } from '@/components/shell/Panel'
import { Button } from '@/components/ui/button'
import { Checkbox } from '@/components/ui/checkbox'
import { Segmented } from '@/components/ui/segmented'
import { Tip } from '@/components/ui/tooltip'
import { mapController } from '@/features/map/controller'
import {
  useConfigItem,
  useConfigPending,
  useMapPending,
  useConfigSchema,
  useConfigSet,
  useTakeoffConfirm,
  useEngineCommand,
  useGates,
  useHealth,
  useMaps,
  usePerceptionModels,
  useRecordedFollow,
  useRecordedFollowPending,
  useRoutes,
} from '@/lib/queries'
import { useEngine } from '@/stores/engine'
import { useUi } from '@/stores/ui'
import {
  isTaskActive,
  patrolRecoveryState,
  patrolStartState,
  PATROL_CALIBRATION_KEY,
  TAKEOFF_MODE_KEY,
  TAKEOFF_CONFIRMED_KEY,
  runtimePresentation,
  selectedRecordedFollowRoute,
  summarizeRoutes,
  type PatrolFlightMode,
  type PatrolStartContext,
  type PatrolStartWrite,
} from '@/lib/patrol-state'
import { LiveStatus } from './LiveStatus'
import { LastResult } from './LastResult'
import { MissingResourcesNotice } from '@/features/setup/MissingResourcesNotice'
import { GateSummary, ModeSection, type ModeConversion } from './Preflight'
import { ROUTE_KEY, RouteList } from './RouteList'

/* 巡航页任务面板（DESIGN.md §5.1）。
 * 自上而下就是一次巡航的流程：检查环境 → 选方式 → 选航线 → 开始；
 * 运行中顶部换成实时状态，配置区锁定，底部操作换成暂停/停止。 */
export function PatrolPanel() {
  const schema = useConfigSchema()
  const health = useHealth()
  const mode = runtimePresentation(health.data?.simulate)
  const snapshot = useEngine((s) => s.snapshot)
  const { mapId } = useUi()
  const maps = useMaps()
  const mapName = maps.data?.find((m) => m.id === mapId)?.name ?? mapId
  const hud = useConfigItem('游戏内巡航HUD')
  const hudWrite = useConfigSet(), configPending = useConfigPending()
  const readonly = health.data?.readonly !== false || schema.data?.readonly !== false
  const active = isTaskActive(snapshot) || snapshot.recording_active === true
  // 覆盖两次配置写入的间隔与乐观值；失败后仍需显式重试，不提前开放新启动。
  const [conversion, setConversion] = useState<ModeConversion | null>(null)
  const [preparing, setPreparing] = useState(false)
  const followPending = useRecordedFollowPending()
  const [flightMode, setFlightMode] = useState<PatrolFlightMode>('legacy')
  const flightModeRef = useRef<PatrolFlightMode>('legacy')
  const readFlightMode = useCallback(() => flightModeRef.current, [])
  const following = flightMode === 'recorded_follow'
  const locked = active || preparing || followPending
  const conversionProblem = conversion?.converting ? '正在切换为航线巡航，请稍候' : (conversion?.error ?? '')
  // 点开始巡航后自动把面板滑到顶部，露出实时状态卡片（LiveStatus 在最上方）。
  const scrollRef = useRef<HTMLDivElement | null>(null)
  const wasActive = useRef(false)
  useEffect(() => {
    if (active && !wasActive.current) {
      // 找到滚动容器（Panel 的内容区），滚到最顶。
      scrollRef.current?.scrollTo({ top: 0, behavior: 'smooth' })
      // Panel 内部滚动容器不是本组件直接持有，兜底向上找最近可滚动祖先。
      requestAnimationFrame(() => {
        const el = scrollRef.current
        let node = el?.parentElement
        while (node) {
          if (node.scrollHeight > node.clientHeight + 8) {
            node.scrollTo({ top: 0, behavior: 'smooth' })
            break
          }
          node = node.parentElement
        }
      })
    }
    wasActive.current = active
  }, [active])

  return (
    <Panel
      title="巡航"
      subtitle={mapName}
      actions={<FocusRoutes following={following} />}
      footer={
        <ActionBar conversionProblem={conversionProblem} preparing={preparing} followPending={followPending}
          flightMode={flightMode} readFlightMode={readFlightMode} onPreparingChange={setPreparing} />
      }
    >
      <div ref={scrollRef} className="min-w-0 max-w-full" data-patrol-panel-content>
        <LastResult />
        {!active && mode.kind === 'real' && typeof snapshot.info?.['跟飞前台交接'] === 'string' &&
          !snapshot.info['跟飞前台交接'].startsWith('已确认') &&
          <p role="status" className="mb-3 rounded-lg border border-warning/25 px-3 py-2 text-xs">{snapshot.info['跟飞前台交接']}</p>}
        {mode.kind !== 'real' && (
          <div role="note" className="mb-6 rounded-xl border border-warning/25 bg-warning/[0.06] px-4 py-3 text-sm">
            <p className="font-medium text-warning">{mode.title}</p>
            <p className="mt-1 text-xs leading-relaxed text-muted-foreground">{mode.hint}</p>
          </div>
        )}
        <MissingResourcesNotice />
        {!schema.data?.ready ? (
          <p className="py-8 text-center text-sm text-muted-foreground">
            {schema.error?.message ?? schema.data?.hint ?? '加载任务配置…'}
          </p>
        ) : (
          <>
            {active ? <LiveStatus /> : <GateSummary />}
            <ModeSection locked={locked} conversion={conversion} onConversionChange={setConversion} />
            <Segmented aria-label="飞行模式" className="mt-4" value={flightMode}
              options={[
                { value: 'legacy', label: '原有巡航', disabled: locked },
                { value: 'recorded_follow', label: '按路线跟飞', disabled: locked },
              ]}
              onValueChange={(value) => {
                if (locked || (value !== 'legacy' && value !== 'recorded_follow')) return
                flightModeRef.current = value
                setFlightMode(value)
              }} />
            <RouteList locked={locked || conversion?.converting === true} following={following} />
            <label className="mt-4 flex items-center gap-2 text-xs text-muted-foreground"><Checkbox aria-label="巡航HUD" checked={hud?.value !== false} disabled={locked || readonly || configPending || !hud} onCheckedChange={value => hudWrite.mutate({ key: '游戏内巡航HUD', value: value === true })} />巡航 HUD</label>
            {hudWrite.error && <p role="alert" className="mt-1 text-xs text-destructive">{hudWrite.error.message}</p>}
          </>
        )}
      </div>
    </Panel>
  )
}

function FocusRoutes({ following }: { following: boolean }) {
  const item = useConfigItem(ROUTE_KEY)
  const mode = useConfigItem('运行模式')
  const scan = useConfigItem('扫描方式')
  const { mapId } = useUi()
  const stored = useRoutes(mapId).data?.route_store?.routes ?? []
  const target = following ? selectedRecordedFollowRoute(item?.value, stored).route : undefined
  const routes = following ? (target ? [target] : []) : summarizeRoutes(mode?.value, scan?.value, item?.value, stored).routes
  const pts = routes.flatMap((r) => r.waypoints.map((w) => [w.x, w.y] as [number, number]))
  return (
    <Tip content="地图聚焦到已选航线">
      <Button
        variant="ghost"
        size="icon-sm"
        aria-label="聚焦航线"
        disabled={!pts.length}
        onClick={() => mapController.fitPoints(pts)}
      >
        <Crosshair />
      </Button>
    </Tip>
  )
}

type TakeoffChoice = '双击空格' | '长按空格' | null
const RECOVERY_FOCUS_HINT = '3 秒后自动切回游戏；倒计时内可停止。系统拒绝切窗时不会传送。'
interface TakeoffPrompt {
  resolve: (choice: TakeoffChoice) => void
  recovery: boolean
}

/** 首次真实起飞的召唤方式确认（DESIGN.md §5.1 流程内弹窗）；选择与设置页“起飞方式”分段控件同款。 */
function TakeoffDialog({ prompt, onChoose }: { prompt: TakeoffPrompt | null; onChoose: (choice: TakeoffChoice) => void }) {
  const cancel = useRef<HTMLButtonElement | null>(null)
  const [mode, setMode] = useState<'双击空格' | '长按空格'>('双击空格')
  // 每次重新弹出都回到默认选项，避免上次的临时选择被误确认。
  useEffect(() => {
    if (prompt) setMode('双击空格')
  }, [prompt])
  return (
    <AlertDialog.Root open={prompt !== null} onOpenChange={(open) => { if (!open) onChoose(null) }}>
      {prompt && <AlertDialog.Portal>
        <AlertDialog.Overlay className="fixed inset-0 z-[2200] bg-foreground/25 dark:bg-background/75" />
        <AlertDialog.Content
          data-themed-dialog
          className="fixed top-1/2 left-1/2 z-[2201] w-[min(420px,calc(100vw-48px))] -translate-x-1/2 -translate-y-1/2 rounded-2xl border bg-card p-6 text-card-foreground shadow-2xl outline-none"
          onOpenAutoFocus={(event) => { event.preventDefault(); cancel.current?.focus() }}
          onKeyDown={(event) => event.stopPropagation()}
        >
          <AlertDialog.Title className="text-base font-semibold">起飞方式：游戏内怎么召唤坐骑？</AlertDialog.Title>
          <AlertDialog.Description className="mt-3 text-xs leading-relaxed text-muted-foreground">
            巡航起飞靠召唤坐骑。选错方式会起飞失败，确认后不再询问；之后可在任务设置的“起飞方式”里修改。
            {prompt.recovery && <span className="mt-2 block text-foreground">{RECOVERY_FOCUS_HINT}</span>}
          </AlertDialog.Description>
          <Segmented
            aria-label="起飞方式"
            className="mt-4"
            value={mode}
            onValueChange={(value) => setMode(value as '双击空格' | '长按空格')}
            options={[{ value: '双击空格', label: '双击空格' }, { value: '长按空格', label: '长按空格' }]}
          />
          <div className="mt-6 flex justify-end gap-2">
            {/* data-dialog-confirm/cancel 供验收脚本应答确认或取消。 */}
            <AlertDialog.Cancel asChild><Button ref={cancel} variant="outline" data-dialog-cancel onClick={() => onChoose(null)}>取消</Button></AlertDialog.Cancel>
            <AlertDialog.Action asChild>
              <Button data-dialog-confirm onClick={() => onChoose(mode)}>{prompt.recovery ? '确认并恢复' : '确认并开始'}</Button>
            </AlertDialog.Action>
          </div>
        </AlertDialog.Content>
      </AlertDialog.Portal>}
    </AlertDialog.Root>
  )
}

function startNoticeScope(token: string, recovery?: ReturnType<typeof patrolRecoveryState>) {
  return recovery ? JSON.stringify([token, recovery.key, recovery.problem]) : token
}

function ActionBar({
  conversionProblem,
  preparing,
  followPending,
  flightMode,
  readFlightMode,
  onPreparingChange,
}: {
  conversionProblem: string
  preparing: boolean
  followPending: boolean
  flightMode: PatrolFlightMode
  readFlightMode: () => PatrolFlightMode
  onPreparingChange: (value: boolean) => void
}) {
  const { snapshot, connected } = useEngine()
  const qc = useQueryClient()
  const cmd = useEngineCommand()
  const launchFollow = useRecordedFollow()
  const set = useConfigSet()
  const confirmTakeoff = useTakeoffConfirm()
  const health = useHealth()
  const schema = useConfigSchema()
  const configPending = useConfigPending()
  const mapPending = useMapPending()
  const gates = useGates()
  const perceptionModels = usePerceptionModels()
  const { mapId } = useUi()
  const maps = useMaps()
  const routes = useRoutes(mapId)
  const following = flightMode === 'recorded_follow'
  const inFlight = useRef(false)
  const mounted = useRef(true)
  const [startNotice, setStartNotice] = useState<{
    scope: string; recovery: boolean; kind: 'failure' | 'cancelled'; message: string
  } | null>(null)
  const [takeoff, setTakeoff] = useState<TakeoffPrompt | null>(null)
  const takeoffRef = useRef<TakeoffPrompt | null>(null)
  const chooseTakeoff = (choice: TakeoffChoice) => {
    const current = takeoffRef.current
    takeoffRef.current = null
    if (mounted.current) setTakeoff(null)
    current?.resolve(choice)
  }
  const [sessionOnly, setSessionOnly] = useState(false)
  const context: PatrolStartContext = {
    snapshot,
    connected,
    mapId,
    page: useUi.getState().page,
    flightMode,
    schema,
    health,
    maps,
    routes,
    gates,
    perceptionModels,
    configPending,
    mapPending,
    commandPending: cmd.isPending || followPending,
    conversionProblem,
  }
  const latest = useRef(context)
  latest.current = context
  useEffect(() => {
    mounted.current = true
    return () => {
      mounted.current = false
      takeoffRef.current?.resolve(null)
      takeoffRef.current = null
    }
  }, [])
  const state = patrolStartState(context)
  const recoveryState = patrolRecoveryState(context, state.mode.kind)
  const recovery = recoveryState.recovery
  const recoveryRoute = recovery && routes.data?.route_store?.routes.find((route) => route.id === recovery.route_id)
  const busy = cmd.isPending || !connected

  // QueryClient/store 同步读取可覆盖通知尚未触发 React 重渲染的窗口；不另发 REST。
  const readCurrent = useCallback((): PatrolStartContext => {
    const current = latest.current
    const query = <T,>(key: readonly unknown[], fallback: { data?: T; isPending?: boolean; error?: Error | null }) => {
      const cached = qc.getQueryState<T>(key)
      return cached ? { data: cached.data, isPending: cached.status === 'pending', error: cached.error } : fallback
    }
    const engine = useEngine.getState()
    const currentMapId = useUi.getState().mapId
    return {
      ...current,
      snapshot: engine.snapshot,
      connected: engine.connected,
      mapId: currentMapId,
      page: useUi.getState().page,
      flightMode: readFlightMode(),
      schema: query(['config'], current.schema),
      health: query(['health'], current.health),
      maps: query(['maps'], current.maps),
      routes: query(['routes', currentMapId], currentMapId === current.mapId ? current.routes : { isPending: true }),
      gates: query(['gates'], current.gates),
      perceptionModels: query(['perception-models'], current.perceptionModels ?? { isPending: true }),
      configPending: qc.isMutating({ mutationKey: ['config-write'] }) > 0,
      mapPending: qc.isMutating({ mutationKey: ['map-management'] }) > 0,
      commandPending: qc.isMutating({ mutationKey: ['engine-command'] }) > 0 || current.commandPending,
    }
  }, [qc, readFlightMode])
  const noticeMatches = startNotice !== null &&
    startNotice.scope === startNoticeScope(state.token, startNotice.recovery ? recoveryState : undefined)
  // 即使用户切走又切回（或通知批处理合并了两次变化），也不要恢复旧尝试的失败。
  if (startNotice && !noticeMatches) setStartNotice(null)
  useEffect(() => {
    if (!startNotice) return
    const invalidate = () => {
      const current = readCurrent()
      const next = patrolStartState(current)
      const retry = startNotice.recovery ? patrolRecoveryState(current, next.mode.kind) : undefined
      if (startNotice.scope !== startNoticeScope(next.token, retry))
        setStartNotice((notice) => notice === startNotice ? null : notice)
    }
    const unsubscribe = [useEngine.subscribe(invalidate), useUi.subscribe(invalidate), qc.getQueryCache().subscribe((event) => {
      if (event.type === 'updated' && ['config', 'health', 'maps', 'routes', 'gates', 'perception-models'].includes(String(event.query.queryKey[0]))) invalidate()
    })]
    return () => unsubscribe.forEach((stop) => stop())
  }, [qc, readCurrent, startNotice])
  const start = async (recoveryKey?: string) => {
    if (inFlight.current || preparing) return
    const initialContext = readCurrent()
    if (initialContext.flightMode !== flightMode || (following && recoveryKey !== undefined)) return
    const initial = patrolStartState(initialContext)
    // 未提交的门控由下方常规提示说明，不作为请求失败。过时的点击不能启动另一条航线。
    if (initial.problem || initial.token !== state.token) return
    const retry = recoveryKey === undefined ? undefined : patrolRecoveryState(initialContext, initial.mode.kind)
    if (retry && (retry.problem || retry.key !== recoveryKey)) {
      setStartNotice({ scope: startNoticeScope(initial.token, retry), recovery: true, kind: 'cancelled',
        message: '失败航线的恢复状态已变化，请重新检查后再试' })
      return
    }
    inFlight.current = true
    onPreparingChange(true)
    setStartNotice(null)
    setSessionOnly(false)
    // 初始token永不重置。只允许本次明确请求的字段从before变到after；其他变化永久作废。
    let changed = false
    let ownOperation: unknown = null
    const ownWrites: Record<string, PatrolStartWrite> = {}
    const confirmedTransitions = new Set<string>()
    const initialItems = initialContext.schema.data?.categories?.flatMap((category) => category.items) ?? []
    const initialValue = (key: string) => initialItems.find((item) => item.key === key)?.value
    const allowWrite = (key: string, after: unknown) => { ownWrites[key] = { before: initialValue(key), after } }
    const observe = () => {
      const current = readCurrent()
      const next = patrolStartState(current, ownWrites)
      const nextRecovery = retry && patrolRecoveryState(current, next.mode.kind)
      const observedItems = current.schema.data?.categories?.flatMap((category) => category.items) ?? []
      for (const [key, write] of Object.entries(ownWrites)) {
        const matches = JSON.stringify(observedItems.find((item) => item.key === key)?.value) === JSON.stringify(write.after)
        if (matches) confirmedTransitions.add(key)
        else if (confirmedTransitions.has(key)) changed = true
      }
      if (
        changed ||
        next.token !== initial.token ||
        (nextRecovery && (nextRecovery.problem || nextRecovery.key !== recoveryKey)) ||
        !current.schema.data?.ready ||
        current.schema.error ||
        current.health.error ||
        current.maps.error ||
        current.routes.error ||
        current.gates.error ||
        next.perceptionProblem ||
        current.mapPending ||
        (current.configPending && ownOperation === null) ||
        current.conversionProblem
      ) {
        changed = true
        chooseTakeoff(null)
      }
    }
    const unsubscribe = [
      qc.getQueryCache().subscribe(observe), useEngine.subscribe(observe), useUi.subscribe(observe),
      qc.getMutationCache().subscribe((event) => {
        if (event.type === 'updated' && event.action.type === 'pending' &&
            event.mutation.options.mutationKey?.[0] === 'config-write' &&
            event.mutation.state.variables !== ownOperation) {
          changed = true
          chooseTakeoff(null)
        }
      }),
    ]
    const ensureCurrent = () => {
      observe()
      if (!mounted.current || changed) throw new Error(retry
        ? '恢复条件已变化，请重新检查后再试' : '启动条件已变化，请重新检查后开始')
    }
    let phase = '校准策略设置失败'
    try {
      if (initial.calibration?.value !== initial.requiredCalibration) {
        ensureCurrent()
        allowWrite(PATROL_CALIBRATION_KEY, initial.requiredCalibration)
        const operation = { key: PATROL_CALIBRATION_KEY, value: initial.requiredCalibration }
        ownOperation = operation
        const result = await set.mutateAsync(operation)
        ownOperation = null
        if (!result.ok) throw new Error(result.error ?? '后端未确认混合定位')
        const confirmed = result.schema?.categories
          ?.flatMap((category) => category.items)
          .find((item) => item.key === PATROL_CALIBRATION_KEY)
        if (result.schema && (!result.schema.ready || confirmed?.value !== initial.requiredCalibration))
          throw new Error('后端未确认混合定位')
        if (mounted.current) setSessionOnly((value) => value || result.readonly === true || readCurrent().health.data?.readonly === true)
      }
      // 首次真实起飞先确认召唤方式（后端 requires_takeoff_setup 门的界面侧前置）。
      phase = '起飞方式确认失败'
      if (initial.mode.kind === 'real' && initialValue(TAKEOFF_CONFIRMED_KEY) !== true) {
        ensureCurrent()
        const chosen = await new Promise<TakeoffChoice>((resolve) => {
          const next = { resolve, recovery: Boolean(retry) }
          takeoffRef.current = next
          if (mounted.current) setTakeoff(next)
        })
        ensureCurrent()
        if (chosen === null) return
        phase = '起飞方式保存失败'
        allowWrite(TAKEOFF_MODE_KEY, chosen)
        allowWrite(TAKEOFF_CONFIRMED_KEY, true)
        const operation = { mode: chosen }
        ownOperation = operation
        const result = await confirmTakeoff.mutateAsync(operation)
        ownOperation = null
        ensureCurrent()
        if (mounted.current) setSessionOnly((value) => value || result.readonly === true)
      }
      ensureCurrent()
      const currentContext = readCurrent()
      const current = patrolStartState(currentContext, ownWrites)
      const currentItems = currentContext.schema.data?.categories?.flatMap((category) => category.items) ?? []
      const confirmedWrites = Object.entries(ownWrites).every(([key, write]) =>
        JSON.stringify(currentItems.find((item) => item.key === key)?.value) === JSON.stringify(write.after))
      if (current.problem || current.calibration?.value !== initial.requiredCalibration || !confirmedWrites)
        throw new Error(current.problem || '后端尚未确认启动配置，请重新开始')
      if (following) {
        phase = '跟飞未开始'
        const route = current.followRoute
        if (!route) throw new Error('请明确勾选一条已保存的录制航线')
        await launchFollow.mutateAsync({ mid: currentContext.mapId, route, stillSelected: () => {
          observe()
          return mounted.current && !changed
        } })
        return
      }
      phase = retry ? '恢复失败' : '启动失败'
      const recoveryToken = retry?.recovery?.token
      await cmd.mutateAsync(recoveryToken || current.perceptionFingerprint ? {
        action: 'start',
        ...(current.perceptionFingerprint ? { expected_perception: current.perceptionFingerprint } : {}),
        ...(recoveryToken ? { recovery_token: recoveryToken } : {}),
      } : 'start')
    } catch (error) {
      observe()
      const current = readCurrent()
      const currentState = patrolStartState(current, ownWrites)
      const currentRetry = retry && patrolRecoveryState(current, currentState.mode.kind)
      const sameScope = startNoticeScope(currentState.token, currentRetry) === startNoticeScope(initial.token, retry)
      if (mounted.current && (sameScope || (changed && !following))) {
        // 自己已确认的配置写入会改变实际 token，用写入后的快照显示本次结果。
        const scope = startNoticeScope(patrolStartState(current).token, currentRetry)
        setStartNotice({ scope, recovery: Boolean(retry), kind: changed ? 'cancelled' : 'failure', message: changed
          ? retry ? '恢复已取消：恢复条件已变化，请重新检查后再试' : '启动已取消：启动条件已变化，请重新检查后开始'
          : `${phase}：${error instanceof Error ? error.message : '请重试'}` })
      }
    } finally {
      unsubscribe.forEach((stop) => stop())
      inFlight.current = false
      chooseTakeoff(null)
      if (mounted.current) onPreparingChange(false)
    }
  }

  if (isTaskActive(snapshot)) {
    return (
      <div className="grid grid-cols-2 gap-2">
        {snapshot.paused ? (
          <Button size="lg" disabled={busy} onClick={() => cmd.mutate('resume')}>
            <Play /> 继续
          </Button>
        ) : snapshot.running ? (
          <Button size="lg" variant="secondary" disabled={busy} onClick={() => cmd.mutate('pause')}>
            <Pause /> 暂停
          </Button>
        ) : (
          <p className="text-xs text-muted-foreground">{snapshot.preparing ? '正在校验并准备任务，可随时停止…' : '任务已启用，等待引擎执行…'}</p>
        )}
        <Button
          size="lg"
          variant="outline"
          className="text-destructive hover:text-destructive"
          disabled={busy}
          onClick={() => cmd.mutate('stop')}
        >
          <Square /> 停止
        </Button>
        {cmd.error && <p className="col-span-2 text-xs text-destructive">{cmd.error.message}</p>}
      </div>
    )
  }
  const problem = preparing
    ? (takeoff?.recovery ? '正在准备恢复，请先确认起飞方式' : following ? '正在准备跟飞，请稍候' : '正在准备巡航，请稍候')
    : state.problem
  const recoveryProblem = recoveryState.problem
  const description = state.mode.kind === 'demo' ? '演示模式：熟悉界面用，不会执行航线。'
    : following ? `仅跟飞「${state.followRoute?.name || state.followRoute?.id || '未选择'}」` : state.selection.description
  return (
    <div className="flex flex-col gap-2">
      <TakeoffDialog prompt={takeoff} onChoose={(choice) => {
        if (takeoff && takeoffRef.current === takeoff) chooseTakeoff(choice)
      }} />
      {!following && recovery && !recoveryProblem && (
        <div id="patrol-recovery-help" className="space-y-1 break-words rounded-lg border border-warning/25 bg-warning/[0.06] px-3 py-2 text-xs leading-relaxed">
          <p className="font-medium">「{recoveryRoute?.name || recovery.route_id}」第 {recovery.waypoint} 航点失败 · {recovery.pending} 条待恢复</p>
          <p>失败处理：{recovery.label}。{recovery.policy === 'rejoin' && '近场接回尚未启用，改用传送（TP）。'}</p>
          <p>从起点传送重跑此航线；已下发或已完成的升降动作不会重发（本次跳过 {recovery.skipped_altitudes} 个）。</p>
          <p className="font-medium">{RECOVERY_FOCUS_HINT}</p>
        </div>
      )}
      <div className={following ? 'grid' : 'grid grid-cols-2 gap-2'}>
        <Button size="lg" className="min-w-0 px-2" disabled={busy || Boolean(problem)} onClick={() => void start()}>
          <Play /> {state.mode.startLabel}
        </Button>
        {!following && <Button
          size="lg"
          variant="secondary"
          className="min-w-0 px-2"
          aria-describedby="patrol-recovery-help"
          disabled={busy || Boolean(problem || recoveryProblem) || !recoveryState.key}
          onClick={() => { if (recoveryState.key) void start(recoveryState.key) }}
        >
          <RotateCcw /> 失败后继续
        </Button>}
      </div>
      <p className="text-center text-xs text-muted-foreground">{problem || description}</p>
      {!following && recoveryProblem && (
        <p id="patrol-recovery-help" className="break-words text-center text-xs text-muted-foreground">{recoveryProblem}</p>
      )}
      {sessionOnly && (
        <p role="status" className="text-center text-xs text-muted-foreground">
          只读模式：已确认配置仅对当前会话生效，未写盘。
        </p>
      )}
      {noticeMatches && (startNotice.kind === 'failure' ? !problem && (
        <p role="alert" className="text-center text-xs text-destructive">{startNotice.message}</p>
      ) : (
        <p role="status" className="text-center text-xs text-muted-foreground">{startNotice.message}</p>
      ))}
    </div>
  )
}
