import type {
  HealthStatus,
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
  environment: () => get<EnvironmentStatus>('/api/environment'),
  resourceSetup: () => get<ResourceSetupStatus>('/api/setup/resources'),
  resourceSetupStart: (packageIds: string[]) => post<ResourceSetupStatus>('/api/setup/resources/start', { package_ids: packageIds }),
  resourceSetupCancel: () => post<ResourceSetupStatus>('/api/setup/resources/cancel'),
  windowCommand: (action: 'minimize' | 'maximize' | 'close') =>
    post<{ ok: boolean; maximized: boolean }>(`/api/native/window/${action}`),
  logs: () =>
    get<{ ok: boolean; data: { text: string; note?: string; truncated?: boolean } }>('/api/logs').then(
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

  configSchema: () => get<ConfigSchema>('/api/config/schema'),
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
  viewer: (mid: string, run?: string | null) =>
    get<{ state: ViewerState }>(`/api/maps/${mid}/viewer${run ? `?run=${encodeURIComponent(run)}` : ''}`).then(
      (r) => r.state,
    ),
  sightings: (mid: string) => get<{ data: DiscoveryData }>(`/api/maps/${mid}/sightings`).then((r) => r.data),
  trialDiscoveries: (mid: string) =>
    request<{ data: TrialDiscoveries }>(`/api/maps/${encodeURIComponent(mid)}/trial-discoveries`, { cache: 'no-store' })
      .then((result) => result.data),
  discoveryImage: async (mid: string, runId: string, kind: 'trial' | 'egg', sourceId: string, signal?: AbortSignal) => {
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
  routeGenerate: (mid: string, scope: 'pending' | 'all') =>
    post<RoutePreviewResponse>(`/api/maps/${mid}/routes/generate`, { scope }),
  routeFromReport: (mid: string, run_id: string, route_id: string) =>
    post<RoutePreviewResponse>(`/api/maps/${mid}/routes/from-report`, { run_id, route_id }),
  routeCheck: (mid: string, route: Route) => post<RouteCheckResponse>(`/api/maps/${mid}/routes/validate`, { route }),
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

  appearance: () => get<AppearanceResponse>('/api/appearance'),
  setAppearance: (patch: Partial<AppearanceSettings>) => post<AppearanceResponse>('/api/appearance', patch),
}

export function wsUrl() {
  const proto = window.location.protocol === 'https:' ? 'wss' : 'ws'
  return `${proto}://${window.location.host}/api/ws?t=${encodeURIComponent(token)}`
}
