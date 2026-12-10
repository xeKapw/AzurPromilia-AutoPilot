import type {
  HealthStatus,
  LocalizationProbeStatus,
  ChildSessionConfig,
  ChildSessionStatus,
  SpecialKiboAlarmSettings,
  ManualRecording,
  ObservationDelta,
  RecordingPreview,
  ListWriteResponse,
  ReportIndex,
  LastResultResponse,
  EnvironmentStatus,
  ResourceSetupStatus,
  RouteIssue,
  RouteCheckResponse,
  MapManagement,
  MapImportResponse,
  MapUploadFile,
  ConfigSchema,
  ConfigWriteResponse,
  TakeoffMode,
  TakeoffConfirmResponse,
  AppearanceResponse,
  AppearanceSettings,
  Route,
  RoutePreviewResponse,
  RouteImportResponse,
  RouteStoreResponse,
  DiscoveryData,
  TrialDiscoveries,
  EngineCommand,
  RecordedFollowPreflight,
  RecordedVerticalChange,
  PerceptionModelsResponse,
  GateRow,
  LayerDef,
  MapGeometry,
  MapSummary,
  Snapshot,
  TilesMeta,
  ViewerState,
} from './types'

/* 会话令牌：启动器把它放在 URL ?t= 里。读一次后存 sessionStorage，
   并从地址栏抹掉，避免截图/复制链接时泄露。 */
const TOKEN_KEY = 'kibo.token'
function readToken(): string {
  const url = new URL(window.location.href)
  const fromUrl = url.searchParams.get('t')
  if (fromUrl) {
    sessionStorage.setItem(TOKEN_KEY, fromUrl)
    url.searchParams.delete('t')
    window.history.replaceState(null, '', url.toString())
    return fromUrl
  }
  return sessionStorage.getItem(TOKEN_KEY) ?? ''
}
export const token = readToken()

export class ApiError extends Error {
  constructor(
    public status: number,
    message: string,
    public issues: RouteIssue[] = [],
  ) {
    super(message)
  }
}

async function request<T>(path: string, init?: RequestInit): Promise<T> {
  const res = await fetch(path, {
    ...init,
    headers: { 'Content-Type': 'application/json', 'X-Kibo-Token': token, ...init?.headers },
  })
  const body = await res.json().catch(() => {
    throw new ApiError(res.status, '后端响应不是有效的 JSON')
  })
  if (!res.ok || body?.ok === false) {
    const message =
      typeof body?.error === 'string'
        ? body.error
        : typeof body?.detail === 'string'
          ? body.detail
          : res.ok
            ? '操作未成功，请重试'
            : res.status === 422
              ? '请求参数不符合接口格式'
              : res.statusText
    const issues = Array.isArray(body?.issues)
      ? body.issues.filter(
          (issue: unknown): issue is RouteIssue =>
            !!issue &&
            typeof issue === 'object' &&
            typeof (issue as RouteIssue).code === 'string' &&
            typeof (issue as RouteIssue).message === 'string',
        )
      : []
    throw new ApiError(res.status, message, issues)
  }
  return body as T
}
const get = <T>(path: string) => request<T>(path)
const post = <T>(path: string, body?: unknown) => request<T>(path, { method: 'POST', body: JSON.stringify(body ?? {}) })

export const api = {
  localizationProbe: (signal?: AbortSignal) => request<LocalizationProbeStatus>('/api/localization-probe/status', { signal }),
  startLocalizationProbe: (mapId: string, routeId: string, cameraUp: boolean) =>
    post<LocalizationProbeStatus>(`/api/maps/${encodeURIComponent(mapId)}/localization-probe/start`, { route_id: routeId, camera_up: cameraUp }),
  stopLocalizationProbe: () => post<LocalizationProbeStatus>('/api/localization-probe/stop'),
  childSessionStatus: () => get<ChildSessionStatus>('/api/child-session/status'),
  childSessionSetMode: (body: Pick<ChildSessionConfig, 'mode'>) => post<ChildSessionStatus>('/api/child-session/mode', body),
  childSessionSaveConfig: (body: Partial<ChildSessionConfig>) => post<ChildSessionStatus>('/api/child-session/config', body),
  childSessionRepair: () => post<ChildSessionStatus>('/api/child-session/repair'),
  childSessionConnect: (body: { show_preview?: boolean; auto_launch_game?: boolean | null }) => post<ChildSessionStatus>('/api/child-session/connect', body),
  childSessionDisconnect: (body: { logoff?: boolean | null }) => post<ChildSessionStatus>('/api/child-session/disconnect', body),
  childSessionPreview: (body: { visible: boolean; read_only?: boolean }) => post<ChildSessionStatus>('/api/child-session/preview', body),
  childSessionLaunchGame: (body: { exe_path?: string }) => post<{ ok: boolean; pid?: number; message?: string }>('/api/child-session/launch-game', body),
  environment: () => get<EnvironmentStatus>('/api/environment'),
  resourceSetup: () => get<ResourceSetupStatus>('/api/setup/resources'),
  resourceSetupStart: (packageIds: string[], source?: string) => post<ResourceSetupStatus>('/api/setup/resources/start', source ? { package_ids: packageIds, source } : { package_ids: packageIds }),
  resourceSetupCancel: () => post<ResourceSetupStatus>('/api/setup/resources/cancel'),
  windowState: () => get<{ ok: boolean; maximized: boolean; error?: string }>('/api/native/window'),
  windowCommand: (
    action:
      | 'minimize'
      | 'maximize'
      | 'close'
      | 'drag'
      | 'resize-n'
      | 'resize-s'
      | 'resize-e'
      | 'resize-w'
      | 'resize-ne'
      | 'resize-nw'
      | 'resize-se'
      | 'resize-sw',
  ) =>
    post<{ ok: boolean; maximized: boolean; error?: string }>(`/api/native/window/${action}`),
  toggleGameBorderless: () =>
    post<{ ok: boolean; mode?: string; width?: number; height?: number; message?: string; error?: string }>('/api/game/borderless'),
  logs: () =>
    get<{
      ok: boolean
      data: {
        text: string
        note?: string
        truncated?: boolean
        log_file?: string | null
        error_lines?: string[]
        diagnostics?: {
          error_count: number
          warn_count: number
          alerts: Array<{
            key: string
            level: 'error' | 'warn'
            code: string
            module: string
            message: string
            detail?: string | null
            exc?: string | null
            count: number
            last_ts: number
          }>
          counters: Record<string, number>
          summary_text: string
        }
      }
    }>('/api/logs').then(
      (result) => result.data,
    ),
  openOutput: () => post<{ ok: boolean; readonly?: boolean }>('/api/native/open-output'),
  restartApp: () => post<{ ok: boolean; restarting?: boolean; message?: string }>('/api/app/restart'),
  health: () => get<HealthStatus>('/api/health'),
  snapshot: () => get<{ snapshot: Snapshot }>('/api/snapshot').then((r) => r.snapshot),
  command: (command: EngineCommand) => {
    const { action, ...body } = typeof command === 'string' ? { action: command } : command
    return post<{ ok: boolean; snapshot: Snapshot; error?: string }>(`/api/engine/${action}`, body)
  },
  perceptionModels: () => request<PerceptionModelsResponse>('/api/perception/models', { cache: 'no-store' }),
  gates: () => get<{ rows: GateRow[]; readonly?: boolean }>('/api/gates'),

  configSchema: () => request<ConfigSchema>('/api/config/schema', { cache: 'no-store' }),
  configSet: (key: string, value: unknown) => post<ConfigWriteResponse>('/api/config', { key, value }),
  configReset: (key?: string) => post<ConfigWriteResponse>('/api/config/reset', { key: key ?? null }),
  takeoffConfirm: (mode: TakeoffMode) => post<TakeoffConfirmResponse>('/api/config/takeoff/confirm', { mode }),

  layers: () => get<{ layers: LayerDef[]; rainbow: string[] }>('/api/layers'),
  maps: () => get<{ maps: MapSummary[] }>('/api/maps').then((r) => r.maps),
  geometry: (mid: string, revision = '') =>
    get<{ map: MapGeometry }>(`/api/maps/${mid}/geometry?v=${encodeURIComponent(revision)}`).then((r) => r.map),
  tiles: (mid: string, revision = '') => get<TilesMeta>(`/api/maps/${mid}/tiles?v=${encodeURIComponent(revision)}`),
  tileUrl: (mid: string, revision = '') => `/api/maps/${mid}/tiles/{z}/{x}/{y}?v=${encodeURIComponent(revision)}`,
  imageUrl: (mid: string, w = 2048, revision = '') => `/api/maps/${mid}/image?w=${w}&v=${encodeURIComponent(revision)}`,
  imageRegionUrl: (mid: string, w: number, region: number[], revision = '') =>
    `/api/maps/${encodeURIComponent(mid)}/image?w=${w}&x0=${region[0]}&y0=${region[1]}&x1=${region[2]}&y1=${region[3]}&v=${encodeURIComponent(revision)}`,
  mapManagement: () => get<MapManagement>('/api/maps/manage'),
  mapReload: () => post<MapImportResponse>('/api/maps/reload'),
  mapImport: (files: MapUploadFile[], preview: boolean, replace = false, revision?: string) =>
    post<MapImportResponse>('/api/maps/import', { files, preview, replace, revision }),
  observations: (mid: string, stream: string | null, after: number, signal: AbortSignal) =>
    request<{ delta: ObservationDelta }>(`/api/maps/${encodeURIComponent(mid)}/observations?after=${after}${stream ? `&stream=${encodeURIComponent(stream)}` : ''}`,
      { signal, cache: 'no-store' }).then(r => r.delta),
  viewer: (mid: string, run?: string | null) =>
    get<{ state: ViewerState }>(`/api/maps/${mid}/viewer${run ? `?run=${encodeURIComponent(run)}` : ''}`).then(
      (r) => r.state,
    ),
  sightings: (mid: string) => get<{ data: DiscoveryData }>(`/api/maps/${mid}/sightings`).then((r) => r.data),
  officialPoints: (mid: string) =>
    get<{
      data: {
        map_id: string
        layers: Record<string, [number, number, string, number | null][]>
        catalog?: Record<string, { name: string; count: number; icon_key: string | null }[]>
        icon_map?: Record<string, string>
      }
    }>(`/api/maps/${encodeURIComponent(mid)}/official-points`).then((r) => r.data),
  macroPlan: (mid: string) =>
    get<{
      data: {
        map_id: string
        routes: {
          id: string
          name: string
          tp_name: string
          tp_landing_xy: [number, number]
          tp_alt_m?: number
          is_highland?: boolean
          distance_m: number
          climb_m?: number
          drop_m?: number
          est_seconds: number
          waypoints: { x: number; y: number; z?: number }[]
          kibos_covered: number
          eggs_covered: number
        }[]
      }
    }>(`/api/maps/${encodeURIComponent(mid)}/macro-plan`).then((r) => r.data),
  trialDiscoveries: (mid: string) =>
    request<{ data: TrialDiscoveries }>(`/api/maps/${encodeURIComponent(mid)}/trial-discoveries`, { cache: 'no-store' })
      .then((result) => result.data),
  discoveryImage: async (mid: string, runId: string, kind: 'trial' | 'egg' | 'special', sourceId: string, signal?: AbortSignal) => {
    const path = `/api/maps/${encodeURIComponent(mid)}/discovery-images/${encodeURIComponent(runId)}/${kind}/${encodeURIComponent(sourceId)}`
    const response = await fetch(path, { headers: { 'X-Kibo-Token': token }, cache: 'no-store', signal })
    if (!response.ok) throw new ApiError(response.status, '此来源图片缺失、已变化或不可读取')
    const blob = await response.blob()
    if (!['image/png', 'image/jpeg'].includes(blob.type) || blob.size === 0 || blob.size > 8 * 1024 * 1024)
      throw new ApiError(response.status, '证据图片格式或大小不符')
    return blob
  },
  mapIcon: async (key: string) => {
    const response = await fetch(`/api/map-icons/${encodeURIComponent(key)}`, {
      headers: { 'X-Kibo-Token': token }, cache: 'no-store',
    })
    if (!response.ok) throw new ApiError(response.status, '本地图标不可用')
    const blob = await response.blob()
    if (!['image/png', 'image/webp'].includes(blob.type) || !blob.size || blob.size > 1024 * 1024)
      throw new ApiError(response.status, '图标格式或大小不符')
    return blob
  },
  eggs: (mid: string) => get<{ data: DiscoveryData }>(`/api/maps/${mid}/eggs`).then((r) => r.data),

  recording: (signal: AbortSignal) => request<{ ok: true; recording: ManualRecording }>('/api/recording', { signal, cache: 'no-store' }).then(r => r.recording),
  recordingStart: (map_id: string, takeoff_mode: TakeoffMode) =>
    post<{ ok: true; recording: ManualRecording }>('/api/recording/start', { map_id, takeoff_mode }).then(r => r.recording),
  recordingEnd: (action: 'stop' | 'cancel', session_id: string) =>
    post<{ ok: true; recording: ManualRecording }>(`/api/recording/${action}`, { session_id }).then(r => r.recording),
  savedShape: (route: Route, low:number, high:number, wanted:number, tolerance:number, signal?:AbortSignal) =>
    request<import('./types').SavedShapePreview>('/api/recording/saved-shape', { method:'POST', body:JSON.stringify({route,low,high,wanted,tolerance}), signal }),
  recordedEditPreview: (mid: string, route: Route, candidate: Route, signal?: AbortSignal) =>
    request<import('./types').RecordedEditPreview>(`/api/maps/${encodeURIComponent(mid)}/routes/recorded-edit-preview`, {
      method: 'POST', body: JSON.stringify({ route, candidate }), signal, cache: 'no-store',
    }),
  recordedVerticalPreview: (mid: string, route: Route, change: RecordedVerticalChange, signal: AbortSignal) =>
    request<{ ok: true; route: Route }>(`/api/maps/${encodeURIComponent(mid)}/routes/recorded-vertical-preview`, {
      method: 'POST', body: JSON.stringify({ route, ...change }), signal, cache: 'no-store',
    }),
  manualObservation: (signal: AbortSignal) =>
    request<import('./types').ManualObservationResponse>('/api/manual-observation', { signal, cache: 'no-store' }),
  specialKiboAlarm: () => request<SpecialKiboAlarmSettings>('/api/special-kibo-alarm', { cache: 'no-store' }),
  setSpecialKiboAlarm: (enabled: boolean) => post<SpecialKiboAlarmSettings>('/api/special-kibo-alarm', { enabled }),
  setSpecialKiboAlarmSound: async (file: File) => {
    if (file.size > 5 * 1024 * 1024) throw new Error('请选择不超过 5 MB 的 MP3 文件。')
    return request<SpecialKiboAlarmSettings>('/api/special-kibo-alarm/sound', {
      method: 'POST', body: file, headers: { 'Content-Type': 'audio/mpeg', 'X-Alarm-Filename': encodeURIComponent(file.name) },
    })
  },
  resetSpecialKiboAlarmSound: () => request<SpecialKiboAlarmSettings>('/api/special-kibo-alarm/sound', { method: 'DELETE' }),
  testSpecialKiboAlarmSound: () => post<{ ok: true }>('/api/special-kibo-alarm/test', {}),
  uiPreferences: () => request<import('./types').UiPreferencesResponse>('/api/ui-preferences', { cache: 'no-store' }),
  setUiPreferences: (patch: Partial<Pick<import('./types').UiPreferences, 'last_map_id' | 'persistent_coordinates' | 'persistent_scan' | 'persistent_auto_refresh' | 'persistent_coverage'>>) =>
    post<import('./types').UiPreferencesResponse>('/api/ui-preferences', patch),
  recordingDraft: (session_id: string, smoothing: number, signal?: AbortSignal) =>
    request<RecordingPreview>('/api/recording/draft', { method: 'POST', body: JSON.stringify({ session_id, smoothing }), signal }),
  recordingSaveMacro: (session_id: string, mode: 'macro' | 'both', smoothing: number) =>
    post<{ ok: true; map_id: string; mode: 'macro' | 'both'; saved_ids: string[]; saved_names: string[]; stats?: Record<string, number> }>(
      '/api/recording/save-macro', { session_id, mode, smoothing }),
  routes: (mid: string) => get<RouteStoreResponse>(`/api/maps/${mid}/routes`),
  routeSave: (mid: string, route: Route, activate = false) =>
    post<RouteStoreResponse>(`/api/maps/${mid}/routes`, { route, activate }),
  routeActivate: (mid: string, rid: string | null) =>
    rid === null
      ? post<RouteStoreResponse>(`/api/maps/${mid}/routes/active`, { route_id: null })
      : post<RouteStoreResponse>(`/api/maps/${mid}/routes/${encodeURIComponent(rid)}/activate`),
  routeReset: (mid: string, route_id: string | null) =>
    post<RouteStoreResponse>(`/api/maps/${mid}/routes/reset`, { route_id }),
  routeDelete: (mid: string, rid: string) =>
    request<RouteStoreResponse>(`/api/maps/${mid}/routes/${encodeURIComponent(rid)}`, { method: 'DELETE' }),
  routeFolderManage: (
    mid: string,
    payload: { action: 'create' | 'rename' | 'delete'; name: string; new_name?: string; delete_routes?: boolean },
  ) => post<RouteStoreResponse>(`/api/maps/${mid}/route-folders`, payload),
  routesFolderAssign: (mid: string, route_ids: string[], folder: string) =>
    post<RouteStoreResponse>(`/api/maps/${mid}/routes/folder`, { route_ids, folder }),
  routeHubRouteMeta: (hubId: string) =>
    get<{ ok: boolean; folder_id: string; folder_title: string; author: string; title: string }>(
      `/api/routehub/route-meta/${encodeURIComponent(hubId)}`,
    ),
  routeGenerate: (mid: string, scope: 'pending' | 'all') =>
    post<RoutePreviewResponse>(`/api/maps/${mid}/routes/generate`, { scope }),
  routeFromReport: (mid: string, run_id: string, route_id: string) =>
    post<RoutePreviewResponse>(`/api/maps/${mid}/routes/from-report`, { run_id, route_id }),
  recordedFollowPreflight: (mid: string, route_id: string, signal: AbortSignal) =>
    request<RecordedFollowPreflight>(`/api/maps/${encodeURIComponent(mid)}/routes/recorded-follow-preflight`, {
      method: 'POST', body: JSON.stringify({ route_id, use_patrol_selection: true }), signal, cache: 'no-store',
    }),
  playbackCheck: (mid: string, route: Route, signal: AbortSignal) =>
    request<import('./types').PlaybackCheck>(`/api/maps/${encodeURIComponent(mid)}/routes/playback-check`, { method: 'POST', body: JSON.stringify({ route }), signal, cache: 'no-store' }),
  routeCheck: (mid: string, route: Route) => post<RouteCheckResponse>(`/api/maps/${mid}/routes/validate`, { route }),
  confirmGroundSpace: (mid: string, route: Route) =>
    post<{ ok: true; digest: string }>(`/api/maps/${mid}/routes/confirm-ground-space`, { route }),
  routeImport: (mid: string, document: unknown) =>
    post<RouteImportResponse>(`/api/maps/${mid}/routes/import`, document),

  lastResult: (mid: string) => get<LastResultResponse>(`/api/maps/${mid}/last-result`),
  reports: (mid: string) => get<ReportIndex>(`/api/maps/${mid}/reports`),
  archiveRuns: (mid: string, action: 'archive' | 'restore', ids: string[]) =>
    post<ListWriteResponse>(`/api/maps/${mid}/reports/archive`, { action, ids }),

  dismiss: (mid: string, kind: 'sightings' | 'eggs', refs: string[], action: 'dismiss' | 'restore' = 'dismiss') =>
    post<ListWriteResponse>(`/api/maps/${mid}/dismiss`, {
      kind,
      action,
      refs,
    }),

  discoveryReviews: (mid: string) =>
    get<{ ok: boolean; map_id: string; reviews: Record<string, { status: 'captured' | 'false_positive'; updated_at: number }> }>(
      `/api/maps/${mid}/discovery-reviews`,
    ),
  setDiscoveryReview: (mid: string, key: string, status: 'captured' | 'false_positive' | 'active') =>
    post<{ ok: boolean; readonly?: boolean; error?: string; reviews?: Record<string, { status: 'captured' | 'false_positive'; updated_at: number }> }>(
      `/api/maps/${mid}/discovery-reviews`,
      { key, status },
    ),

  appearance: () => get<AppearanceResponse>('/api/appearance'),
  setAppearance: (patch: Partial<AppearanceSettings>) => post<AppearanceResponse>('/api/appearance', patch),

  gathering: (mapId?: string) =>
    get<import('./types').GatheringResponse>(mapId ? `/api/gathering?map_id=${encodeURIComponent(mapId)}` : '/api/gathering'),
  setGatheringConfig: (patch: Partial<import('./types').GatherConfig>) =>
    post<{ ok: true; config: import('./types').GatherConfig }>('/api/gathering/config', patch),
  clearGatheringRecords: () =>
    request<{ ok: true; summary: import('./types').GatherSummary }>('/api/gathering/records', { method: 'DELETE' }),

  updatesCheck: () =>
    request<import('./types').GithubUpdateCheckResponse>('/api/updates/check', { cache: 'no-store' }),
  updatesDownloadStart: (url: string, file_name?: string) =>
    post<import('./types').GithubUpdateDownloadStatus>('/api/updates/download', { url, file_name: file_name ?? '' }),
  updatesDownloadStatus: () =>
    request<import('./types').GithubUpdateDownloadStatus>('/api/updates/download/status', { cache: 'no-store' }),
  updatesDownloadCancel: () =>
    post<import('./types').GithubUpdateDownloadStatus>('/api/updates/download/cancel'),
  updatesApply: () =>
    post<{ ok: true; restarting: boolean; message: string }>('/api/updates/apply'),

  exportDiagnostics: (body?: { run_id?: string | null; run_ids?: string[] | null; open_folder?: boolean }) =>
    post<{
      ok: true
      run_id: string | null
      run_ids?: string[]
      run_count?: number
      filename: string
      size_bytes: number
      file_count: number
      skipped_count: number
      truncated: boolean
      opened_folder: boolean
      download_url: string
    }>('/api/runs/export', {
      run_id: body?.run_id ?? null,
      ...(body?.run_ids && body.run_ids.length > 0 ? { run_ids: body.run_ids } : {}),
      open_folder: body?.open_folder ?? true,
    }),

  exportDiscoveryEvidence: (body: { map_id: string; items: Record<string, unknown>[]; run_ids: string[] }) =>
    post<{
      ok: true
      filename: string
      size_bytes: number
      file_count: number
      item_count: number
      run_count: number
      truncated: boolean
      download_url: string
    }>('/api/discoveries/evidence-export', body),

  downloadExportBlob: async (filename: string) => {
    const res = await fetch(`/api/runs/export/${encodeURIComponent(filename)}`, {
      headers: { 'X-Kibo-Token': token },
      cache: 'no-store',
    })
    if (!res.ok) throw new ApiError(res.status, '下载导出包失败')
    return res.blob()
  },

  // ── AI 助手（左侧独立对话框 · 多轮受控 Agent + 历史会话持久化）──
  aiConfig: () =>
    request<{ ok: true; readonly: boolean; config: AiConfig }>('/api/ai/config', { cache: 'no-store' }),
  saveAiConfig: (patch: Partial<AiConfig> & { api_key?: string; clear_api_key?: boolean }) =>
    post<{ ok: true; readonly: boolean; config: AiConfig }>('/api/ai/config', patch),
  aiModels: () =>
    request<{ ok: boolean; models: string[]; error?: string }>('/api/ai/models', { cache: 'no-store' }),
  aiChats: () =>
    request<{ ok: true; chats: AiChatSummary[] }>('/api/ai/chats', { cache: 'no-store' }),
  aiNewChat: () =>
    post<{ ok: true; chat: AiChatState; chats: AiChatSummary[] }>('/api/ai/chats/new'),
  aiDeleteChat: (chatId: string) =>
    request<{ ok: true; chat: AiChatState; chats: AiChatSummary[] }>(`/api/ai/chats/${encodeURIComponent(chatId)}`, { method: 'DELETE' }),
  aiChat: (chatId = 'latest') =>
    request<{ ok: true; chat: AiChatState }>(`/api/ai/chat?chat_id=${encodeURIComponent(chatId)}`, { cache: 'no-store' }),
  aiSend: (body: { message: string; chat_id?: string; map_id?: string; route_id?: string; model?: string; reasoning_effort?: AiReasoningEffort }) =>
    post<{ ok: true; chat: AiChatState }>('/api/ai/chat/send', body),
  aiCancel: (chatId = 'default') =>
    post<{ ok: true; chat: AiChatState }>('/api/ai/chat/cancel', { chat_id: chatId }),
  aiReset: (chatId = 'default') =>
    post<{ ok: true; chat: AiChatState }>('/api/ai/chat/reset', { chat_id: chatId }),

  // ── 巡航定时调度（工作台与 AI 助手共用）──
  schedules: () =>
    request<{ ok: true; readonly: boolean; now: string; schedules: PatrolSchedule[] }>('/api/schedules', { cache: 'no-store' }),
  createSchedule: (body: PatrolScheduleCreate) =>
    post<{ ok: true; schedule: PatrolSchedule; schedules: PatrolSchedule[] }>('/api/schedules', body),
  updateSchedule: (id: string, patch: Partial<PatrolScheduleCreate> & { enabled?: boolean }) =>
    request<{ ok: true; schedule: PatrolSchedule; schedules: PatrolSchedule[] }>(`/api/schedules/${encodeURIComponent(id)}`, {
      method: 'PATCH',
      body: JSON.stringify(patch),
    }),
  deleteSchedule: (id: string) =>
    request<{ ok: true; schedules: PatrolSchedule[] }>(`/api/schedules/${encodeURIComponent(id)}`, { method: 'DELETE' }),
  runScheduleNow: (id: string) =>
    post<{ ok: boolean; result: { ok: boolean; status: string; message: string }; schedule: PatrolSchedule; schedules: PatrolSchedule[] }>(
      `/api/schedules/${encodeURIComponent(id)}/run-now`,
      {},
    ),
}

export type ScheduleKind = 'daily' | 'once' | 'interval'
export type SchedulePlanMode = 'explicit' | 'current'

export interface PatrolSchedulePlanEntry {
  map_id: 'sprout_valley' | 'felis'
  route_ids?: string[]
}

export interface PatrolScheduleCreate {
  name?: string
  enabled?: boolean
  kind: ScheduleKind
  time_of_day?: string
  run_at?: string
  delay_minutes?: number
  interval_minutes?: number
  plan_mode?: SchedulePlanMode
  plan?: PatrolSchedulePlanEntry[]
}

export interface PatrolSchedule {
  id: string
  name: string
  enabled: boolean
  kind: ScheduleKind
  time_of_day?: string | null
  interval_minutes?: number | null
  run_at?: string | null
  plan_mode: SchedulePlanMode
  plan: PatrolSchedulePlanEntry[]
  trigger_label: string
  plan_label: string
  next_run_at?: string | null
  next_run_ts?: number | null
  last_run_at?: string | null
  last_status?: string | null
  last_message?: string
  created_at?: string | null
}

export type AiApiFormat = 'openai_chat' | 'openai_responses' | 'anthropic' | 'gemini'
export type AiReasoningEffort = 'default' | 'none' | 'low' | 'medium' | 'high' | 'xhigh'

export interface AiChatSummary {
  chat_id: string
  title: string
  updated_at: string
  message_count: number
  status: 'idle' | 'running' | 'error'
}

export interface AiConfig {
  api_format: AiApiFormat
  base_url: string
  model: string
  reasoning_effort: AiReasoningEffort
  has_api_key: boolean
  api_key_masked: string
  custom_prompt: string
}

export interface AiToolStep {
  name: string
  label: string
  ok: boolean
}

export interface AiMessage {
  id: string
  role: 'user' | 'assistant'
  content: string
  tools?: AiToolStep[]
  at: string
  pending?: boolean
}

export interface AiChatState {
  chat_id: string
  title: string
  created_at: string
  updated_at: string
  status: 'idle' | 'running' | 'error'
  error: string
  current_action: string
  routes_mutated_maps: string[]
  usage: { prompt_tokens: number; completion_tokens: number; total_tokens: number }
  compaction_count?: number
  messages: AiMessage[]
}

export function wsUrl() {
  const proto = window.location.protocol === 'https:' ? 'wss' : 'ws'
  return `${proto}://${window.location.host}/api/ws?t=${encodeURIComponent(token)}`
}
