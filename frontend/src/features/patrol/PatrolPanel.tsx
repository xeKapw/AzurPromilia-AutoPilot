import { useQueryClient } from '@tanstack/react-query'
import { Crosshair, Pause, Play, Square } from 'lucide-react'
import { AlertDialog } from 'radix-ui'
import { useEffect, useRef, useState } from 'react'
import { Panel } from '@/components/shell/Panel'
import { Button } from '@/components/ui/button'
import { Segmented } from '@/components/ui/segmented'
import { Switch } from '@/components/ui/switch'
import { Tip } from '@/components/ui/tooltip'
import { mapController } from '@/features/map/controller'
import {
  useConfigItem,
  useConfigPending,
  useMapPending,
  useConfigSchema,
  useConfigSet,
  useEngineCommand,
  useGates,
  useHealth,
  useMaps,
  readMapExploration,
  useMapExplorationSet,
  usePerceptionModels,
  useRoutes,
} from '@/lib/queries'
import { useEngine } from '@/stores/engine'
import { useUi } from '@/stores/ui'
import {
  isTaskActive,
  patrolStartState,
  PATROL_CALIBRATION_KEY,
  MAP_EXPLORATION_KEY,
  MINIMAP_MASK_KEY,
  TAKEOFF_MODE_KEY,
  TAKEOFF_CONFIRMED_KEY,
  runtimePresentation,
  summarizeRoutes,
  type PatrolStartContext,
  type PatrolStartWrite,
} from '@/lib/patrol-state'
import type { MapExplorationPreference } from '@/lib/types'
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
  const active = isTaskActive(snapshot)
  // 覆盖两次配置写入的间隔与乐观值；失败后仍需显式重试，不提前开放新启动。
  const [conversion, setConversion] = useState<ModeConversion | null>(null)
  const [preparing, setPreparing] = useState(false)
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
      actions={<FocusRoutes />}
      footer={
        <ActionBar conversionProblem={conversionProblem} preparing={preparing} onPreparingChange={setPreparing} />
      }
    >
      <div ref={scrollRef} className="min-w-0 max-w-full" data-patrol-panel-content>
        <LastResult />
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
            <ModeSection locked={active || preparing} conversion={conversion} onConversionChange={setConversion} />
            <RouteList locked={active || preparing || conversion?.converting === true} />
            <MaskOptions locked={active || preparing || conversion?.converting === true} />
          </>
        )}
      </div>
    </Panel>
  )
}

function useSelectedRoutes() {
  const item = useConfigItem(ROUTE_KEY)
  const mode = useConfigItem('运行模式')
  const scan = useConfigItem('扫描方式')
  const { mapId } = useUi()
  const store = useRoutes(mapId)
  return { ...summarizeRoutes(mode?.value, scan?.value, item?.value, store.data?.route_store?.routes ?? []), store }
}

function FocusRoutes() {
  const { routes } = useSelectedRoutes()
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

function MaskOptions({ locked }: { locked: boolean }) {
  const item = useConfigItem(MINIMAP_MASK_KEY)
  const { mapId } = useUi()
  const schema = useConfigSchema()
  const pending = useConfigPending()
  const mapPending = useMapPending()
  const save = useMapExplorationSet()
  const inFlight = useRef(false)
  const [sessionOnly, setSessionOnly] = useState(false)
  const disabled = locked || pending || mapPending || schema.data?.map_id !== mapId || !item
  const change = async (mask: boolean) => {
    if (disabled || inFlight.current) return
    inFlight.current = true
    try {
      const result = await save.mutateAsync({ mid: mapId, mask })
      setSessionOnly(result.readonly === true)
    } catch {
      // mutation.error 显示失败；控件仍显示服务器最后确认的值。
    } finally {
      inFlight.current = false
    }
  }
  return (
    <details className="mt-4 border-t border-border/60 pt-3">
      <summary className="cursor-pointer rounded-lg py-2 text-sm outline-none focus-visible:ring-[3px] focus-visible:ring-ring">不常用选项</summary>
      <fieldset disabled={disabled} className="space-y-2 py-2">
        <label className="flex items-center justify-between gap-3 text-sm">
          小地图图标遮挡掩膜
          <Switch aria-label="小地图图标遮挡掩膜" checked={item?.value === true} onCheckedChange={(mask) => void change(mask)} />
        </label>
        <p className="text-xs leading-relaxed text-muted-foreground">过滤小地图上高亮图标的干扰。探索度高通常关闭，低通常开启；手动调整会记住当前地图的选择。</p>
        {sessionOnly && <p role="status" className="text-xs text-muted-foreground">只读模式：仅对当前会话生效，未写盘。</p>}
        {save.error && <p role="alert" className="text-xs text-destructive">保存失败：{save.error.message}</p>}
      </fieldset>
    </details>
  )
}

type ExplorationChoice = 'high' | 'low' | null
interface ExplorationPrompt {
  name: string
  resolve: (choice: ExplorationChoice) => void
}

function ExplorationDialog({ prompt, onChoose }: { prompt: ExplorationPrompt | null; onChoose: (choice: ExplorationChoice) => void }) {
  const cancel = useRef<HTMLButtonElement | null>(null)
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
          <AlertDialog.Title className="text-base font-semibold">{prompt.name.endsWith('地图') ? prompt.name : `${prompt.name}地图`}的解谜和调查探索度如何？</AlertDialog.Title>
          <AlertDialog.Description className="mt-3 text-xs leading-relaxed text-muted-foreground">这决定是否启用小地图图标遮挡掩膜。高：关闭掩膜；低：开启掩膜。每张地图只询问一次，之后可在巡航页“不常用选项”调整。</AlertDialog.Description>
          <div className="mt-6 flex justify-end gap-2">
            {/* data-dialog-confirm/cancel 供验收脚本的选择应答观察器使用：true→高，false→取消 */}
            <AlertDialog.Cancel asChild><Button ref={cancel} variant="outline" data-dialog-cancel onClick={() => onChoose(null)}>取消</Button></AlertDialog.Cancel>
            <AlertDialog.Action asChild><Button variant="secondary" data-dialog-confirm onClick={() => onChoose('high')}>高</Button></AlertDialog.Action>
            <AlertDialog.Action asChild><Button onClick={() => onChoose('low')}>低</Button></AlertDialog.Action>
          </div>
        </AlertDialog.Content>
      </AlertDialog.Portal>}
    </AlertDialog.Root>
  )
}

type TakeoffChoice = '双击空格' | '长按空格' | null
interface TakeoffPrompt {
  resolve: (choice: TakeoffChoice) => void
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
          </AlertDialog.Description>
          <Segmented
            aria-label="起飞方式"
            className="mt-4"
            value={mode}
            onValueChange={(value) => setMode(value as '双击空格' | '长按空格')}
            options={[{ value: '双击空格', label: '双击空格' }, { value: '长按空格', label: '长按空格' }]}
          />
          <div className="mt-6 flex justify-end gap-2">
            {/* data-dialog-confirm/cancel 供验收脚本的选择应答观察器使用：true→确认并开始，false→取消 */}
            <AlertDialog.Cancel asChild><Button ref={cancel} variant="outline" data-dialog-cancel onClick={() => onChoose(null)}>取消</Button></AlertDialog.Cancel>
            <AlertDialog.Action asChild><Button data-dialog-confirm onClick={() => onChoose(mode)}>确认并开始</Button></AlertDialog.Action>
          </div>
        </AlertDialog.Content>
      </AlertDialog.Portal>}
    </AlertDialog.Root>
  )
}

function ActionBar({
  conversionProblem,
  preparing,
  onPreparingChange,
}: {
  conversionProblem: string
  preparing: boolean
  onPreparingChange: (value: boolean) => void
}) {
  const { snapshot, connected } = useEngine()
  const qc = useQueryClient()
  const cmd = useEngineCommand()
  const set = useConfigSet()
  const explorationSet = useMapExplorationSet()
  const health = useHealth()
  const selection = useSelectedRoutes()
  const schema = useConfigSchema()
  const configPending = useConfigPending()
  const mapPending = useMapPending()
  const gates = useGates()
  const perceptionModels = usePerceptionModels()
  const { mapId } = useUi()
  const maps = useMaps()
  const inFlight = useRef(false)
  const mounted = useRef(true)
  const [startError, setStartError] = useState('')
  const [prompt, setPrompt] = useState<ExplorationPrompt | null>(null)
  const promptRef = useRef<ExplorationPrompt | null>(null)
  const chooseExploration = (choice: ExplorationChoice) => {
    const current = promptRef.current
    promptRef.current = null
    if (mounted.current) setPrompt(null)
    current?.resolve(choice)
  }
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
    schema,
    health,
    maps,
    routes: selection.store,
    gates,
    perceptionModels,
    configPending,
    mapPending,
    commandPending: cmd.isPending,
    conversionProblem,
  }
  const latest = useRef(context)
  latest.current = context
  useEffect(() => {
    mounted.current = true
    return () => {
      mounted.current = false
      promptRef.current?.resolve(null)
      promptRef.current = null
      takeoffRef.current?.resolve(null)
      takeoffRef.current = null
    }
  }, [])
  const state = patrolStartState(context)
  const busy = cmd.isPending || !connected

  // QueryClient/store 同步读取可覆盖通知尚未触发 React 重渲染的窗口；不另发 REST。
  const readCurrent = (): PatrolStartContext => {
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
      schema: query(['config'], current.schema),
      health: query(['health'], current.health),
      maps: query(['maps'], current.maps),
      routes: query(['routes', currentMapId], currentMapId === current.mapId ? current.routes : { isPending: true }),
      gates: query(['gates'], current.gates),
      perceptionModels: query(['perception-models'], current.perceptionModels ?? { isPending: true }),
      configPending: qc.isMutating({ mutationKey: ['config-write'] }) > 0,
      mapPending: qc.isMutating({ mutationKey: ['map-management'] }) > 0,
    }
  }
  const start = async () => {
    if (inFlight.current || preparing) return
    const initialContext = readCurrent()
    const initial = patrolStartState(initialContext)
    if (initial.problem) {
      setStartError(initial.problem)
      return
    }
    inFlight.current = true
    onPreparingChange(true)
    setStartError('')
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
      const observedItems = current.schema.data?.categories?.flatMap((category) => category.items) ?? []
      for (const [key, write] of Object.entries(ownWrites)) {
        const matches = JSON.stringify(observedItems.find((item) => item.key === key)?.value) === JSON.stringify(write.after)
        if (matches) confirmedTransitions.add(key)
        else if (confirmedTransitions.has(key)) changed = true
      }
      if (
        changed ||
        next.token !== initial.token ||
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
        chooseExploration(null)
      }
    }
    const unsubscribe = [
      qc.getQueryCache().subscribe(observe), useEngine.subscribe(observe), useUi.subscribe(observe),
      qc.getMutationCache().subscribe((event) => {
        if (event.type === 'updated' && event.action.type === 'pending' &&
            event.mutation.options.mutationKey?.[0] === 'config-write' &&
            event.mutation.state.variables !== ownOperation) {
          changed = true
          chooseExploration(null)
        }
      }),
    ]
    const ensureCurrent = () => {
      observe()
      if (!mounted.current || changed) throw new Error('启动条件已变化，请重新检查后开始')
    }
    let phase = '探索度读取失败'
    try {
      const exploration = await readMapExploration(initialContext.mapId)
      ensureCurrent()
      if (!exploration.ok || exploration.map_id !== initialContext.mapId) throw new Error('后端未确认当前地图探索偏好')
      const saved = initialValue(MAP_EXPLORATION_KEY) as Record<string, MapExplorationPreference> | undefined
      if (JSON.stringify(exploration.preference) !== JSON.stringify(saved?.[initialContext.mapId] ?? null)) {
        void qc.invalidateQueries({ queryKey: ['config'] })
        throw new Error('地图探索偏好已变化，请刷新后重新开始')
      }
      if (exploration.preference?.choice !== 'high' && exploration.preference?.choice !== 'low') {
        phase = '启动已取消'
        const choice = await new Promise<ExplorationChoice>((resolve) => {
          const next = { name: initialContext.maps.data?.find((map) => map.id === initialContext.mapId)?.name ?? initialContext.mapId, resolve }
          promptRef.current = next
          setPrompt(next)
        })
        ensureCurrent()
        if (choice === null) return
        phase = '探索度保存失败'
        const preference = { choice, mask: choice === 'low' }
        allowWrite(MAP_EXPLORATION_KEY, { ...saved, [initialContext.mapId]: preference })
        allowWrite(MINIMAP_MASK_KEY, preference.mask)
        const operation = { mid: initialContext.mapId, choice }
        ownOperation = operation
        const result = await explorationSet.mutateAsync(operation)
        ownOperation = null
        ensureCurrent()
        if (!result.ok || result.map_id !== initialContext.mapId ||
            result.preference?.choice !== choice || result.preference.mask !== preference.mask)
          throw new Error('后端未确认探索度与掩膜，未启动')
        if (mounted.current) setSessionOnly(result.readonly === true)
      } else if (initialValue(MINIMAP_MASK_KEY) !== exploration.preference.mask) {
        throw new Error('掩膜与地图偏好不一致，请重新选择执行地图后开始')
      }
      phase = '校准策略设置失败'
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
          const next = { resolve }
          takeoffRef.current = next
          if (mounted.current) setTakeoff(next)
        })
        ensureCurrent()
        if (chosen === null) return
        phase = '起飞方式保存失败'
        allowWrite(TAKEOFF_MODE_KEY, chosen)
        allowWrite(TAKEOFF_CONFIRMED_KEY, true)
        const modeWrite = { key: TAKEOFF_MODE_KEY, value: chosen }
        ownOperation = modeWrite
        const savedMode = await set.mutateAsync(modeWrite)
        ownOperation = null
        if (!savedMode.ok) throw new Error(savedMode.error ?? '后端未确认起飞方式')
        const confirmWrite = { key: TAKEOFF_CONFIRMED_KEY, value: true }
        ownOperation = confirmWrite
        const savedConfirm = await set.mutateAsync(confirmWrite)
        ownOperation = null
        if (!savedConfirm.ok) throw new Error(savedConfirm.error ?? '后端未确认起飞方式')
      }
      ensureCurrent()
      const currentContext = readCurrent()
      const current = patrolStartState(currentContext, ownWrites)
      const currentItems = currentContext.schema.data?.categories?.flatMap((category) => category.items) ?? []
      const confirmedWrites = Object.entries(ownWrites).every(([key, write]) =>
        JSON.stringify(currentItems.find((item) => item.key === key)?.value) === JSON.stringify(write.after))
      if (current.problem || current.calibration?.value !== initial.requiredCalibration || !confirmedWrites)
        throw new Error(current.problem || '后端尚未确认启动配置，请重新开始')
      phase = '启动失败'
      await cmd.mutateAsync(current.perceptionFingerprint
        ? { action: 'start', expected_perception: current.perceptionFingerprint } : 'start')
    } catch (error) {
      if (mounted.current) setStartError(`${changed ? '启动已取消' : phase}：${error instanceof Error ? error.message : '请重试'}`)
    } finally {
      unsubscribe.forEach((stop) => stop())
      inFlight.current = false
      chooseExploration(null)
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
  const problem = preparing ? '正在准备巡航，请稍候' : state.problem
  return (
    <div className="flex flex-col gap-2">
      <ExplorationDialog prompt={prompt} onChoose={(choice) => {
        if (prompt && promptRef.current === prompt) chooseExploration(choice)
      }} />
      <TakeoffDialog prompt={takeoff} onChoose={(choice) => {
        if (takeoff && takeoffRef.current === takeoff) chooseTakeoff(choice)
      }} />
      <Button
        size="lg"
        className="w-full"
        disabled={busy || preparing || Boolean(problem)}
        onClick={() => void start()}
      >
        <Play /> {state.mode.startLabel}
      </Button>
      <p className="text-center text-xs text-muted-foreground">
        {problem || (state.mode.kind === 'demo' ? '演示模式：熟悉界面用，不会执行航线。' : state.selection.description)}
      </p>
      {sessionOnly && (
        <p role="status" className="text-center text-xs text-muted-foreground">
          只读模式：已确认配置仅对当前会话生效，未写盘。
        </p>
      )}
      {startError && (
        <p role="alert" className="text-center text-xs text-destructive">
          {startError}
        </p>
      )}
      {cmd.error && (
        <p role="alert" className="text-center text-xs text-destructive">
          {cmd.error.message}
        </p>
      )}
    </div>
  )
}
