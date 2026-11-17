import { useIsMutating, useMutation, useQuery, useQueryClient, type QueryClient } from '@tanstack/react-query'
import { api } from './api'
import { isTaskActive, PERCEPTION_MODE_KEY, PERCEPTION_MODEL_KEY, PERCEPTION_EXISTING } from './patrol-state'
import { mapReadiness, readReadyMap } from './map-readiness'
import { isLiveViewer, viewerRefreshInterval } from './live-state'
import { useEngine } from '@/stores/engine'
import { useUi } from '@/stores/ui'
import { useRouteDraft } from '@/stores/routeDraft'
import { ConfigWriteQueue, type ConfigValue } from './config-writes'
import type {
  AppearanceSettings,
  ConfigItem,
  ConfigSchema,
  ConfigWriteResponse,
  TakeoffMode,
  EngineCommand,
  MapUploadFile,
  MapImportResponse,
  Route,
  MapSummary,
} from './types'

/* 所有 REST 读取集中在这里，组件不直接 fetch。 */

export const useEnvironment = () =>
  useQuery({ queryKey: ['environment'], queryFn: api.environment, retry: false, staleTime: 0 })

export const useResourceSetup = (enabled = true) => useQuery({
  queryKey: ['resource-setup'], queryFn: api.resourceSetup, enabled, retry: false,
  refetchInterval: (query) => !enabled ? false : ['running', 'cancelling'].includes(query.state.data?.status ?? '') ? 1_000 : 10_000,
})
export function useResourceSetupStart() {
  const qc = useQueryClient()
  return useMutation({ mutationKey: ['resource-setup-write'], mutationFn: api.resourceSetupStart,
    onSuccess: (data) => qc.setQueryData(['resource-setup'], data) })
}
export function useResourceSetupCancel() {
  const qc = useQueryClient()
  return useMutation({ mutationKey: ['resource-setup-write'], mutationFn: api.resourceSetupCancel,
    onSuccess: (data) => qc.setQueryData(['resource-setup'], data) })
}

export const useLogs = (enabled: boolean) =>
  useQuery({ queryKey: ['logs'], queryFn: api.logs, enabled, refetchInterval: enabled ? 2_000 : false, retry: false })
export const useWindowCommand = () => useMutation({ mutationKey: ['desktop-window'], mutationFn: api.windowCommand })

export const useOpenOutput = () => useMutation({ mutationFn: api.openOutput })

/** 用户显式请求重启软件；仅冻结版后端会自动重启，源码模式返回手动重启提示。 */
export function useAppRestart() {
  return useMutation({ mutationKey: ['app-restart'], mutationFn: api.restartApp })
}

export const useMaps = () => useQuery({ queryKey: ['maps'], queryFn: api.maps, staleTime: Infinity })

export function useMapReadiness(mid: string) {
  const maps = useMaps()
  return { ...mapReadiness(mid, maps.data, maps.isPending, maps.error), error: maps.error, retry: maps.refetch }
}

export function useGeometry(mid: string) {
  const context = useMapReadiness(mid)
  const revision = context.map?.revision ?? ''
  return useQuery({
    queryKey: ['geometry', mid, revision],
    queryFn: () => readReadyMap(context, () => api.geometry(mid, revision)),
    staleTime: Infinity,
    enabled: context.ready,
  })
}
export function useTiles(mid: string) {
  const context = useMapReadiness(mid)
  const revision = context.map?.revision ?? ''
  return useQuery({
    queryKey: ['tiles', mid, revision],
    queryFn: () => readReadyMap(context, () => api.tiles(mid, revision)),
    staleTime: Infinity,
    // 几何revision不随后台显示层变化；准备时独立轮询，完成后停止。
    refetchInterval: (query) => query.state.data?.state === 'preparing' ? 500 : false,
    enabled: context.ready,
  })
}

export const useMapManagement = (enabled: boolean) =>
  useQuery({ queryKey: ['map-management'], queryFn: api.mapManagement, enabled })
export const useMapPending = () => useIsMutating({ mutationKey: ['map-management'] }) > 0

function readMapFile(file: File): Promise<MapUploadFile> {
  return new Promise((resolve, reject) => {
    const reader = new FileReader()
    reader.onerror = () => reject(new Error(`无法读取文件：${file.name}`))
    reader.onload = () =>
      resolve({ name: file.webkitRelativePath || file.name, content: String(reader.result).split(',')[1] ?? '' })
    reader.readAsDataURL(file)
  })
}

export function useMapWrite() {
  const qc = useQueryClient()
  return useMutation({
    mutationKey: ['map-management'],
    gcTime: 0,
    mutationFn: async (
      operation:
        | { action: 'reload' }
        | { action: 'import'; files: File[]; preview: boolean; replace?: boolean; revision?: string },
    ) => {
      if (isTaskActive(useEngine.getState().snapshot)) throw new Error('请停止任务后更新地图')
      if (operation.action === 'reload') return api.mapReload()
      if (
        !operation.files.length ||
        operation.files.length > 16 ||
        operation.files.some((file) => file.size > 64 * 1024 * 1024) ||
        operation.files.reduce((total, file) => total + file.size, 0) > 96 * 1024 * 1024
      )
        throw new Error('每批1～16文件，单文件64MiB、总计96MiB以内')
      const files: MapUploadFile[] = []
      for (const file of operation.files) files.push(await readMapFile(file))
      return api.mapImport(files, operation.preview, operation.replace, operation.revision)
    },
    onMutate: () => useRouteDraft.getState().setSaving(true),
    onSuccess: async (result: MapImportResponse) => {
      if (!result.maps || !result.map_revision) return
      useRouteDraft.getState().clear()
      const current = useUi.getState()
      const nextId = result.maps.some((map) => map.id === current.mapId) ? current.mapId : (result.maps[0]?.id ?? '')
      // 已完成丢弃确认；这里发布服务器目录，不能再被“正在保存”的保护挡住切图。
      useUi.setState({
        mapId: nextId,
        runId: nextId === current.mapId ? current.runId : null,
        mapPoint: null,
        mapSearchOpen: false,
        discoverySelection: null,
        hoverRoute: null,
      })
      qc.setQueryData(['maps'], result.maps)
      await Promise.all(
        ['geometry', 'tiles', 'viewer', 'routes', 'config', 'map-management'].map((key) =>
          qc.invalidateQueries({ queryKey: [key] }),
        ),
      )
    },
    onSettled: () => useRouteDraft.getState().setSaving(false),
  })
}

export const useLayerDefs = () => useQuery({ queryKey: ['layers'], queryFn: api.layers, staleTime: Infinity })

export function useViewer(mid: string, run: string | null) {
  const active = useEngine((state) => isTaskActive(state.snapshot))
  const context = useMapReadiness(mid)
  return useQuery({
    queryKey: ['viewer', mid, run],
    queryFn: () => readReadyMap(context, () => api.viewer(mid, run)),
    enabled: context.ready,
    staleTime: 10_000,
    refetchInterval: context.ready ? viewerRefreshInterval(run, active) : false,
  })
}

const resultSettleUntil = new WeakMap<QueryClient, number>()

/** 起止/重连先更新轻量结果；停止信号可能早于 finally 写报告，留20秒短轮询收尾窗口。 */
export function refreshLiveData(qc: QueryClient) {
  resultSettleUntil.set(qc, Date.now() + 20_000)
  void qc.invalidateQueries({ queryKey: ['last-result'] })
  void qc.invalidateQueries({
    predicate: (query) => isLiveViewer(query.queryKey) || ['sightings', 'eggs'].includes(String(query.queryKey[0])),
  })
}

/** 独立轻量投影，不拉 viewer 全量 summary，也不以 lastRun 快照冒充结果。 */
export function useLastPatrolResult(mid: string) {
  const qc = useQueryClient()
  const context = useMapReadiness(mid)
  const active = useEngine((state) => isTaskActive(state.snapshot))
  return useQuery({
    queryKey: ['last-result', mid],
    queryFn: () => readReadyMap(context, () => api.lastResult(mid)),
    enabled: context.ready,
    staleTime: 0,
    retry: false,
    refetchInterval: () => {
      if (!context.ready) return false
      if (Date.now() < (resultSettleUntil.get(qc) ?? 0)) return 750
      return active ? 3_000 : false
    },
  })
}

export const useGates = () =>
  useQuery({ queryKey: ['gates'], queryFn: api.gates, refetchInterval: 5_000, retry: false })

const configQueues = new WeakMap<QueryClient, ConfigWriteQueue>()
function configQueue(qc: QueryClient) {
  let queue = configQueues.get(qc)
  if (!queue) {
    queue = new ConfigWriteQueue(
      () => qc.getQueryData<ConfigSchema>(['config']),
      (schema) => qc.setQueryData(['config'], schema),
      (change) => {
        if (isTaskActive(useEngine.getState().snapshot))
          return Promise.reject(new Error('任务已启用，请停止后修改配置'))
        return change.kind === 'set' ? api.configSet(change.key, change.value) : api.configReset(change.key)
      },
      () => void qc.invalidateQueries({ queryKey: ['config'] }),
    )
    configQueues.set(qc, queue)
  }
  return queue
}

/** 元数据在后端后台加载（约 2-4s），未就绪时轮询。 */
export function useConfigSchema() {
  const queue = configQueue(useQueryClient())
  return useQuery({
    queryKey: ['config'],
    queryFn: async ({ signal }) => {
      const schema = await api.configSchema()
      signal.throwIfAborted()
      return queue.receive(schema)
    },
    refetchInterval: (q) => (q.state.data?.ready ? false : 1_000),
  })
}

/** 默认巡航不读模型目录；实验方式或正在浏览实验设置时才读取文件元数据。 */
export function usePerceptionModels(settingsVisible = false) {
  const schema = useConfigSchema()
  const modeItem = schema.data?.categories?.flatMap((category) => category.items)
    .find((item) => item.key === PERCEPTION_MODE_KEY)
  const mode = modeItem ? modeItem.value : PERCEPTION_EXISTING
  const enabled = schema.data?.ready === true && (settingsVisible || mode !== PERCEPTION_EXISTING)
  return useQuery({
    queryKey: ['perception-models'],
    queryFn: api.perceptionModels,
    enabled,
    retry: false,
    staleTime: 0,
    refetchInterval: enabled ? 5_000 : false,
  })
}

/** 按 key 取单个配置项（schema 未就绪时为 undefined） */
export function useConfigItem(key: string): ConfigItem | undefined {
  const schema = useConfigSchema()
  return schema.data?.categories?.flatMap((c) => c.items).find((i) => i.key === key)
}

export const useConfigPending = () => useIsMutating({ mutationKey: ['config-write'] }) > 0

function applyConfigContext(result: ConfigWriteResponse) {
  const mid = result.schema?.map_id
  if (mid && mid !== useUi.getState().mapId) {
    useRouteDraft.getState().clear()
    useUi.getState().setMapId(mid)
  }
}

/** 首次起飞一次原子确认，不乐观投影 confirmed，也不在两次写之间启动 refetch。 */
export function useTakeoffConfirm() {
  const qc = useQueryClient()
  return useMutation({
    mutationKey: ['config-write', 'takeoff-confirm'],
    mutationFn: async ({ mode }: { mode: TakeoffMode }) => {
      if (isTaskActive(useEngine.getState().snapshot)) throw new Error('请停止任务后确认起飞方式')
      if (qc.isMutating({ mutationKey: ['config-write'] }) > 1) throw new Error('正在保存其他配置，请稍后重试')
      await qc.cancelQueries({ queryKey: ['config'] })
      const result = await api.takeoffConfirm(mode)
      const items = result.schema?.categories?.flatMap((category) => category.items) ?? []
      if (!result.ok || result.mode !== mode || result.confirmed !== true || !result.schema?.ready ||
          items.find((item) => item.key === '起飞方式')?.value !== mode ||
          items.find((item) => item.key === '_起飞方式已确认')?.value !== true)
        throw new Error(result.error ?? '后端未确认起飞方式与确认标记')
      // 迟到的读取即使忽略 abort，也不能在 queryFn 结束时让 queue.receive 回灌旧配置。
      await qc.cancelQueries({ queryKey: ['config'] })
      return result
    },
    onSuccess: (result) => qc.setQueryData(['config'], configQueue(qc).receive(result.schema)),
  })
}

export function useConfigSet() {
  const qc = useQueryClient()
  return useMutation({
    mutationKey: ['config-write'],
    mutationFn: ({ key, value }: { key: string; value: ConfigValue }) => {
      void qc.cancelQueries({ queryKey: ['config'] })
      return configQueue(qc).enqueue({ kind: 'set', key, value })
    },
    onSuccess: (result, change) => {
      applyConfigContext(result)
      if ([PERCEPTION_MODE_KEY, PERCEPTION_MODEL_KEY].includes(change.key))
        void qc.invalidateQueries({ queryKey: ['perception-models'] })
    },
  })
}

export function useConfigReset() {
  const qc = useQueryClient()
  return useMutation({
    mutationKey: ['config-write'],
    mutationFn: (key?: string) => {
      void qc.cancelQueries({ queryKey: ['config'] })
      return configQueue(qc).enqueue({ kind: 'reset', key })
    },
    onSuccess: (result, key) => {
      applyConfigContext(result)
      if (key === undefined || [PERCEPTION_MODE_KEY, PERCEPTION_MODEL_KEY].includes(key))
        void qc.invalidateQueries({ queryKey: ['perception-models'] })
    },
  })
}

export const useEngineCommand = () => useMutation({ mutationFn: (command: EngineCommand) => api.command(command) })

export function useSightings(mid: string) {
  const context = useMapReadiness(mid)
  const active = useEngine((state) => isTaskActive(state.snapshot))
  return useQuery({
    queryKey: ['sightings', mid],
    queryFn: () => readReadyMap(context, () => api.sightings(mid)),
    enabled: context.ready,
    refetchInterval: context.ready ? (active ? 1_000 : 10_000) : false,
  })
}
export function useEggs(mid: string) {
  const context = useMapReadiness(mid)
  const active = useEngine((state) => isTaskActive(state.snapshot))
  return useQuery({
    queryKey: ['eggs', mid],
    queryFn: () => readReadyMap(context, () => api.eggs(mid)),
    enabled: context.ready,
    refetchInterval: context.ready ? (active ? 1_000 : 10_000) : false,
  })
}
export function useTrialDiscoveries(mid: string, expanded: boolean) {
  const context = useMapReadiness(mid)
  return useQuery({
    queryKey: ['trial-discoveries', mid, context.map?.revision ?? ''],
    queryFn: () => {
      if (!expanded) throw new Error('请先展开试验发现')
      return readReadyMap(context, () => api.trialDiscoveries(mid))
    },
    enabled: expanded && context.ready,
    staleTime: Infinity,
    refetchInterval: false,
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
    retry: false,
  })
}

export function useDiscoveryImage(mid: string, runId: string, kind: 'trial' | 'egg', sourceId: string | null) {
  const context = useMapReadiness(mid)
  return useQuery({
    queryKey: ['discovery-image', mid, runId, kind, sourceId],
    queryFn: ({ signal }) => {
      if (!sourceId) throw new Error('此来源未保存图片')
      return readReadyMap(context, () => api.discoveryImage(mid, runId, kind, sourceId, signal))
    },
    enabled: context.ready && sourceId !== null,
    staleTime: Infinity,
    gcTime: 0,
    refetchInterval: false,
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
    retry: false,
  })
}

export const useHealth = () => useQuery({ queryKey: ['health'], queryFn: api.health, staleTime: Infinity })

export function useReports(mid: string) {
  const context = useMapReadiness(mid)
  return useQuery({
    queryKey: ['reports', mid],
    queryFn: () => readReadyMap(context, () => api.reports(mid)),
    enabled: context.ready,
    staleTime: 0,
  })
}

/** 提交前重新读取状态；断线、缺字段或快照失败均不能当作停止。 */
async function requireListWrite(mid: string) {
  if (useUi.getState().mapId !== mid) throw new Error('地图已切换，请重新确认')
  if (isTaskActive(useEngine.getState().snapshot)) throw new Error('请停止任务后管理列表')
  const snapshot = await api.snapshot()
  if (
    !snapshot ||
    ['enabled', 'running', 'paused'].some(
      (key) => typeof snapshot[key as 'enabled' | 'running' | 'paused'] !== 'boolean',
    ) ||
    isTaskActive(snapshot)
  )
    throw new Error('未确认任务已停止，请停止后重试')
  if (useUi.getState().mapId !== mid) throw new Error('地图已切换，请重新确认')
}

export function useArchiveRuns(mid: string) {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: async ({ action, ids }: { action: 'archive' | 'restore'; ids: string[] }) => {
      await requireListWrite(mid)
      const result = await api.archiveRuns(mid, action, ids)
      if (!result.ok || result.readonly) throw new Error(result.error ?? '只读模式：未修改记录列表')
      return result
    },
    onSuccess: async (_result, operation) => {
      // 归档成功后清掉所选报告与旧轨迹缓存；失败则不动选择和证据。
      if (useUi.getState().mapId === mid && operation.action === 'archive') useUi.getState().setRunId(null)
      await qc.cancelQueries({ queryKey: ['viewer', mid] })
      await qc.resetQueries({ queryKey: ['viewer', mid] })
      await qc.invalidateQueries({ queryKey: ['reports', mid] })
    },
  })
}

export function useDismiss(mid: string) {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: async ({
      kind,
      refs,
      action,
    }: {
      kind: 'sightings' | 'eggs'
      refs: string[]
      action?: 'dismiss' | 'restore'
    }) => {
      await requireListWrite(mid)
      const result = await api.dismiss(mid, kind, refs, action)
      if (!result.ok || result.readonly) throw new Error(result.error ?? '只读模式：未修改发现列表')
      return result
    },
    onSuccess: (result) => {
      if (result.readonly) return
      for (const key of ['sightings', 'eggs', 'viewer']) void qc.invalidateQueries({ queryKey: [key, mid] })
    },
  })
}

export function useRoutes(mid: string) {
  const context = useMapReadiness(mid)
  return useQuery({
    queryKey: ['routes', mid],
    queryFn: () => readReadyMap(context, () => api.routes(mid)),
    enabled: context.ready,
  })
}
export function useRouteWrite(mid: string) {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (
      operation:
        | { action: 'save'; route: Route }
        | { action: 'reset'; rid: string | null }
        | { action: 'activate'; rid: string | null }
        | { action: 'delete'; rid: string },
    ) => {
      switch (operation.action) {
        case 'save':
          return api.routeSave(mid, operation.route)
        case 'activate':
          return api.routeActivate(mid, operation.rid)
        case 'delete':
          return api.routeDelete(mid, operation.rid)
        case 'reset':
          return api.routeReset(mid, operation.rid)
      }
    },
    onSuccess: (result) => {
      if (result.readonly) return
      qc.setQueryData(['routes', mid], result)
      void qc.invalidateQueries({ queryKey: ['config'] })
      void qc.invalidateQueries({ queryKey: ['viewer', mid] })
    },
  })
}
export function useRouteDraftSource(mid: string) {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: async (
      operation: { action: 'generate'; scope: 'pending' | 'all' } | { action: 'report'; run: string; route: string },
    ) => {
      if (isTaskActive(useEngine.getState().snapshot)) throw new Error('请停止任务后创建来源草稿')
      const result = await (operation.action === 'generate'
        ? api.routeGenerate(mid, operation.scope)
        : api.routeFromReport(mid, operation.run, operation.route))
      const revision = qc.getQueryData<MapSummary[]>(['maps'])?.find((map) => map.id === mid)?.revision
      if (useUi.getState().mapId !== mid || (revision && result.map_revision !== revision))
        throw new Error('地图目录已变化，请重新扫描并创建草稿')
      return result
    },
  })
}

export function useRouteCheck(mid: string) {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: async (route: Route) => {
      const result = await api.routeCheck(mid, route)
      const revision = qc.getQueryData<MapSummary[]>(['maps'])?.find((map) => map.id === mid)?.revision
      if (useUi.getState().mapId !== mid || (revision && result.map_revision !== revision))
        throw new Error('地图目录已变化，请重新选择地图再检查。')
      return result
    },
  })
}

export const useRouteImport = (mid: string) =>
  useMutation({ mutationFn: (document: unknown) => api.routeImport(mid, document) })

export const useAppearance = () =>
  useQuery({
    queryKey: ['appearance'],
    queryFn: async () => {
      const result = await api.appearance()
      if (!result.ok) throw new Error(result.error)
      return result
    },
  })
export function useAppearanceSet() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: async (patch: Partial<AppearanceSettings>) => {
      const result = await api.setAppearance(patch)
      if (!result.ok) throw new Error(result.error)
      return result
    },
    onSuccess: (result) => qc.setQueryData(['appearance'], result),
  })
}
