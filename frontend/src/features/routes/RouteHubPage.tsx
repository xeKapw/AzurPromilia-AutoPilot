import { ExternalLink, Globe, RefreshCw } from 'lucide-react'
import { useEffect, useRef, useState } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { Button } from '@/components/ui/button'
import { api } from '@/lib/api'
import { PRODUCT_VERSION } from '@/lib/product'
import type { Route } from '@/lib/types'
import { useUi, type RouteHubIntent } from '@/stores/ui'

export const ROUTE_HUB_URL = 'https://ap.88480721.xyz/'
const ROUTE_HUB_ORIGIN = 'https://ap.88480721.xyz'
const CLIENT_APP_VERSION = PRODUCT_VERSION

function cleanFolderName(raw: unknown): string {
  if (typeof raw !== 'string') return ''
  const cleaned = raw.replace(/[\x00-\x1f\x7f]/g, '').trim()
  return cleaned.slice(0, 52)
}

function formatShortStamp(date = new Date()): string {
  const pad = (n: number) => String(n).padStart(2, '0')
  return `${pad(date.getMonth() + 1)}-${pad(date.getDate())} ${pad(date.getHours())}:${pad(date.getMinutes())}`
}

function pickUniqueFolderName(base: string, existingFolders: Set<string>): string {
  const root = cleanFolderName(base) || '导入路线'
  if (!existingFolders.has(root)) return root
  let n = 2
  while (existingFolders.has(`${root} (${n})`)) n += 1
  return `${root} (${n})`.slice(0, 60)
}

function compareNaturalRouteName(a: string, b: string): number {
  return a.localeCompare(b, 'zh-CN', { numeric: true, sensitivity: 'base' })
}

async function fetchHubMetaMap(items: any[]): Promise<Map<string, { folder_title: string; author: string }>> {
  const result = new Map<string, { folder_title: string; author: string }>()
  const hasExplicitFolder = (it: any) =>
    Boolean(
      cleanFolderName(it?.folder_title) ||
        cleanFolderName(it?.folder) ||
        cleanFolderName(it?.pack_name) ||
        cleanFolderName(it?.packName) ||
        cleanFolderName(it?.collection) ||
        cleanFolderName(it?.group) ||
        cleanFolderName(it?.document?.folder) ||
        cleanFolderName(it?.document?.route?.folder),
    )
  const ids = items
    .filter((it) => !hasExplicitFolder(it))
    .map((it) => String(it?.id || '').trim())
    .filter((id) => /^[A-Za-z0-9_-]{1,64}$/.test(id))
  if (!ids.length) return result

  const startedAt = Date.now()
  const TOTAL_BUDGET_MS = 3500
  const queryOne = async (id: string) => {
    try {
      const meta = await api.routeHubRouteMeta(id)
      return {
        ok: Boolean(meta?.ok),
        folder_title: cleanFolderName(meta?.folder_title || ''),
        author: cleanFolderName(meta?.author || ''),
      }
    } catch {
      return { ok: false, folder_title: '', author: '' }
    }
  }

  const firstMeta = await queryOne(ids[0])
  if (!firstMeta.ok) {
    // 后端直连线路库超时或不可达时立即熔断，直接降级使用本地/批次文件夹名，避免拖死 25s 导入通信超时
    return result
  }
  result.set(ids[0], { folder_title: firstMeta.folder_title, author: firstMeta.author })
  if (ids.length === 1 || Date.now() - startedAt >= TOTAL_BUDGET_MS) return result

  const lastId = ids[ids.length - 1]
  const lastMeta = lastId === ids[0] ? firstMeta : await queryOne(lastId)
  if (!lastMeta.ok) return result
  result.set(lastId, { folder_title: lastMeta.folder_title, author: lastMeta.author })

  // 若首尾属于同一原文件夹，整批直接沿用该文件夹名（仅需 2 次极快查询）；否则小并发查齐并受总预算保护
  if (firstMeta.folder_title && firstMeta.folder_title === lastMeta.folder_title) {
    for (const id of ids) result.set(id, { folder_title: firstMeta.folder_title, author: firstMeta.author })
    return result
  }
  if (!firstMeta.folder_title && !lastMeta.folder_title && firstMeta.author && firstMeta.author === lastMeta.author) {
    for (const id of ids) result.set(id, { folder_title: firstMeta.folder_title, author: firstMeta.author })
    return result
  }

  const remaining = ids.filter((id) => !result.has(id))
  let cursor = 0
  const workers = Array.from({ length: Math.min(4, remaining.length) }, async () => {
    while (cursor < remaining.length && Date.now() - startedAt < TOTAL_BUDGET_MS) {
      const id = remaining[cursor++]
      const meta = await queryOne(id)
      if (meta.ok) {
        result.set(id, { folder_title: meta.folder_title, author: meta.author })
      }
    }
  })
  await Promise.all(workers)
  return result
}

function resolveHubImportFolder(
  data: Record<string, unknown>,
  item: any,
  totalCount: number,
  batchStamp: string,
  meta?: { folder_title: string; author: string },
): string {
  const explicit =
    cleanFolderName(meta?.folder_title) ||
    cleanFolderName(item?.folder_title) ||
    cleanFolderName(item?.folder) ||
    cleanFolderName(item?.pack_name) ||
    cleanFolderName(item?.packName) ||
    cleanFolderName(item?.collection) ||
    cleanFolderName(item?.group) ||
    cleanFolderName(item?.document?.folder) ||
    cleanFolderName(item?.document?.route?.folder) ||
    cleanFolderName(data.folder_title) ||
    cleanFolderName(data.folder) ||
    cleanFolderName(data.pack_name) ||
    cleanFolderName(data.packName) ||
    cleanFolderName(data.collection) ||
    cleanFolderName(data.bundle_name) ||
    cleanFolderName(data.bundleName) ||
    cleanFolderName(data.title)
  if (explicit) return explicit
  const author =
    cleanFolderName(meta?.author) ||
    cleanFolderName(item?.author) ||
    cleanFolderName(item?.author_name) ||
    cleanFolderName(item?.authorName) ||
    cleanFolderName(item?.uploader) ||
    cleanFolderName(item?.username) ||
    cleanFolderName(item?.user?.name) ||
    cleanFolderName(data.author) ||
    cleanFolderName(data.author_name) ||
    cleanFolderName(data.uploader)
  if (author) return cleanFolderName(`线路库 · ${author}`)
  if (totalCount > 1) return cleanFolderName(`线路库导入 ${batchStamp}`)
  return '线路库导入'
}

function allocateUniqueRouteId(rawId: unknown, itemId: unknown, idx: number, usedIds: Set<string>): string {
  const rawStr = String(rawId || '').trim()
  const safeItem = String(itemId || '').replace(/[^A-Za-z0-9_-]/g, '').slice(0, 32)
  const looksFactoryDefault =
    /^\d{3,6}$/.test(rawStr) || /^qs-(?:felis|sv)-\d{3}$/.test(rawStr)
  let candidate =
    !looksFactoryDefault && /^[A-Za-z0-9_-]{1,80}$/.test(rawStr) && !usedIds.has(rawStr)
      ? rawStr
      : `hub_${safeItem || 'r'}`
  if (!/^[A-Za-z0-9_-]{1,80}$/.test(candidate) || usedIds.has(candidate)) {
    const suffix = `${Date.now().toString(36).slice(-5)}_${idx}`
    candidate = `hub_${safeItem || 'r'}_${suffix}`.slice(0, 80)
    let seq = 2
    while (usedIds.has(candidate)) {
      candidate = `hub_${safeItem || 'r'}_${suffix}_${seq}`.slice(0, 80)
      seq += 1
    }
  }
  usedIds.add(candidate)
  return candidate
}

async function collectAllLocalRoutes(extra?: { mapId: string; route: Route }) {
  const maps = await api.maps()
  const mapsPayload: Record<string, { routes: Route[] }> = {}
  for (const m of maps) {
    try {
      const res = await api.routes(m.id)
      mapsPayload[m.id] = { routes: [...(res.route_store?.routes ?? [])] }
    } catch {
      // ignore unready maps
    }
  }
  if (extra) {
    const bucket = mapsPayload[extra.mapId] ?? (mapsPayload[extra.mapId] = { routes: [] })
    const idx = bucket.routes.findIndex((r) => r.id === extra.route.id)
    if (idx >= 0) bucket.routes[idx] = extra.route
    else bucket.routes.unshift(extra.route)
  }
  return { schema_version: 2, maps: mapsPayload }
}

export function RouteHubPage() {
  const intent = useUi((s) => s.routeHubIntent)
  const setIntent = useUi((s) => s.setRouteHubIntent)
  const queryClient = useQueryClient()
  const iframeRef = useRef<HTMLIFrameElement>(null)
  const pendingIntentRef = useRef<RouteHubIntent>(intent)
  const hubReadyRef = useRef(false)
  const [reloadKey, setReloadKey] = useState(0)
  const [loaded, setLoaded] = useState(false)

  const sendPrefillIfReady = async () => {
    const pending = pendingIntentRef.current
    const win = iframeRef.current?.contentWindow
    if (!pending || !win || !hubReadyRef.current) return
    pendingIntentRef.current = null
    if (pending.action === 'upload_diag') {
      win.postMessage(
        {
          type: 'apap:prefill-diag-upload',
          filename: pending.filename,
          bytes: pending.bytes,
          title: pending.title,
          description: pending.description,
          category: pending.category,
          appVersion: CLIENT_APP_VERSION,
        },
        ROUTE_HUB_ORIGIN,
      )
      return
    }
    try {
      const bundleDoc = await collectAllLocalRoutes({ mapId: pending.mapId, route: pending.route })
      win.postMessage(
        {
          type: 'apap:prefill-upload',
          mapId: pending.mapId,
          focusMapId: pending.mapId,
          focusRouteId: pending.route.id,
          route: pending.route,
          document: pending.document,
          bundleDoc,
          filename: pending.filename,
          routeKind: pending.routeKind ?? (pending.route.farm_profile ? 'shiny' : 'patrol'),
          isShiny: Boolean(pending.route.farm_profile),
          appVersion: CLIENT_APP_VERSION,
        },
        ROUTE_HUB_ORIGIN,
      )
    } catch {
      win.postMessage(
        {
          type: 'apap:prefill-upload',
          mapId: pending.mapId,
          route: pending.route,
          document: pending.document,
          filename: pending.filename,
          routeKind: pending.routeKind ?? (pending.route.farm_profile ? 'shiny' : 'patrol'),
          isShiny: Boolean(pending.route.farm_profile),
          appVersion: CLIENT_APP_VERSION,
        },
        ROUTE_HUB_ORIGIN,
      )
    }
  }

  useEffect(() => {
    if (intent) {
      pendingIntentRef.current = intent
      setIntent(null)
      void sendPrefillIfReady()
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [intent, setIntent])

  useEffect(() => {
    const onMessage = async (event: MessageEvent) => {
      if (event.origin !== ROUTE_HUB_ORIGIN) return
      const targetWin = iframeRef.current?.contentWindow
      if (!targetWin || event.source !== targetWin) return
      const data = event.data
      if (!data || typeof data !== 'object' || typeof data.type !== 'string') return

      if (data.type === 'apap:hub-ready') {
        hubReadyRef.current = true
        await sendPrefillIfReady()
        return
      }

      if (data.type === 'apap:request-local-routes') {
        const requestId = data.requestId
        try {
          const bundleDoc = await collectAllLocalRoutes()
          targetWin.postMessage(
            {
              type: 'apap:local-routes',
              requestId,
              ok: true,
              appVersion: CLIENT_APP_VERSION,
              bundleDoc,
            },
            ROUTE_HUB_ORIGIN,
          )
        } catch (err) {
          targetWin.postMessage(
            {
              type: 'apap:local-routes',
              requestId,
              ok: false,
              error: err instanceof Error ? err.message : '读取本地线路失败',
            },
            ROUTE_HUB_ORIGIN,
          )
        }
        return
      }

      if (data.type === 'apap:import-routes') {
        const requestId = data.requestId
        const items = Array.isArray(data.routes) ? data.routes : []
        const conflictMode: 'ask' | 'overwrite' | 'copy' =
          data.conflictMode === 'overwrite' || data.conflictMode === 'copy' ? data.conflictMode : 'ask'

        try {
          // 1. 校验目标地图白名单，通过本地后端读取路线库原文件夹名，预检每条线路并按名称自然排序
          const allowedMaps = new Set((await api.maps()).map((m) => m.id))
          const metaById = await fetchHubMetaMap(items)
          const prepared: { item: any; targetMap: string; folder: string; route: Route }[] = []
          const existingByMap = new Map<string, Route[]>()
          const existingFoldersByMap = new Map<string, Set<string>>()
          const batchStamp = formatShortStamp()

          for (const item of items) {
            const doc = item?.document
            if (!doc || typeof doc !== 'object') continue
            const targetMap = String(item.map_id || doc.map_id || 'sprout_valley').trim()
            if (!allowedMaps.has(targetMap)) {
              throw new Error(`不支持的目标地图：${targetMap || '(空)'}`)
            }
            const normalizedDoc = 'route' in doc && doc.route && typeof doc.route === 'object'
              ? doc
              : { schema_version: 2, map_id: targetMap, route: doc }
            const checked = await api.routeImport(targetMap, normalizedDoc)
            const hubItemId = String(item?.id || '').trim()
            const targetFolder = resolveHubImportFolder(
              data as Record<string, unknown>,
              item,
              items.length,
              batchStamp,
              metaById.get(hubItemId),
            )
            prepared.push({ item, targetMap, folder: targetFolder, route: { ...checked.route, folder: targetFolder } })
            if (!existingByMap.has(targetMap)) {
              const store = await api.routes(targetMap)
              const list = store.route_store?.routes ?? []
              existingByMap.set(targetMap, list)
              const fset = new Set<string>(store.route_store?.folders ?? [])
              for (const r of list) {
                if (r.folder) fset.add(r.folder)
              }
              existingFoldersByMap.set(targetMap, fset)
            }
          }

          // 按文件夹 + 路线名称自然排序（001 → 002 → 003…），写入路线库时即保持有序
          prepared.sort((a, b) => {
            const fCmp = compareNaturalRouteName(a.folder, b.folder)
            if (fCmp !== 0) return fCmp
            const nameA = (a.route.name || a.item.title || a.route.id || '').trim()
            const nameB = (b.route.name || b.item.title || b.route.id || '').trim()
            return compareNaturalRouteName(nameA, nameB)
          })

          // 2. 仅在同一文件夹内检测冲突（不同文件夹下即使路线名字完全相同也可直接共存，不再互相冲突）
          const conflicts: { id: string; title: string; existingId: string; existingName: string }[] = []
          const matchMap = new Map<number, Route>()

          prepared.forEach((p, idx) => {
            const existingList = existingByMap.get(p.targetMap) ?? []
            const hubId = `hub_${String(p.item.id || '')}`
            const desiredName = (p.route.name || p.item.title || '').trim()
            const matched = existingList.find(
              (r) =>
                !r.is_default &&
                Boolean(r.farm_profile) === Boolean(p.route.farm_profile) &&
                (r.folder || '').trim() === p.folder &&
                (r.id === p.route.id || r.id === hubId || (desiredName && (r.name || '').trim() === desiredName)),
            )
            if (matched) {
              matchMap.set(idx, matched)
              conflicts.push({
                id: String(p.item.id || ''),
                title: desiredName || matched.name,
                existingId: matched.id,
                existingName: matched.name,
              })
            }
          })

          if (conflictMode === 'ask' && conflicts.length > 0) {
            targetWin.postMessage(
              {
                type: 'apap:import-result',
                requestId,
                ok: true,
                needsResolution: true,
                conflicts,
              },
              ROUTE_HUB_ORIGIN,
            )
            return
          }

          // 3. 按用户选择执行覆盖或新建独立文件夹保存（保留原线路名，按文件夹隔离共存）
          const affectedMaps = new Set<string>()
          const importedNames: string[] = []
          const usedIdsByMap = new Map<string, Set<string>>()
          const copyFolderAlias = new Map<string, string>()

          prepared.forEach((p, idx) => {
            const existingList = existingByMap.get(p.targetMap) ?? []
            let usedIds = usedIdsByMap.get(p.targetMap)
            if (!usedIds) {
              usedIds = new Set(existingList.map((r) => r.id))
              usedIdsByMap.set(p.targetMap, usedIds)
            }
            const existingFolders = existingFoldersByMap.get(p.targetMap) ?? new Set<string>()
            const matched = matchMap.get(idx)
            const routeToSave: Route = { ...p.route }
            delete routeToSave.is_default

            if (matched && conflictMode === 'overwrite') {
              routeToSave.id = matched.id
              routeToSave.folder = p.folder
            } else if (conflictMode === 'copy' && conflicts.length > 0) {
              // 保留两份时直接新建独立文件夹（如 “xxx (2)”），保留每条路线原名不强行加后缀
              const aliasKey = `${p.targetMap}::${p.folder}`
              let newFolder = copyFolderAlias.get(aliasKey)
              if (!newFolder) {
                newFolder = pickUniqueFolderName(p.folder, existingFolders)
                existingFolders.add(newFolder)
                copyFolderAlias.set(aliasKey, newFolder)
              }
              routeToSave.folder = newFolder
              routeToSave.id = allocateUniqueRouteId('', p.item.id, idx, usedIds)
              if (!routeToSave.name && p.item.title) routeToSave.name = String(p.item.title).trim()
            } else {
              routeToSave.folder = p.folder
              routeToSave.id = allocateUniqueRouteId(routeToSave.id, p.item.id, idx, usedIds)
              if (!routeToSave.name && p.item.title) routeToSave.name = String(p.item.title).trim()
            }

            p.route = routeToSave
          })

          for (const p of prepared) {
            await api.routeSave(p.targetMap, p.route, false)
            affectedMaps.add(p.targetMap)
            importedNames.push(p.route.name || p.item.title || p.route.id)
          }

          for (const mid of affectedMaps) {
            await queryClient.invalidateQueries({ queryKey: ['routes', mid] })
          }
          await queryClient.invalidateQueries({ queryKey: ['config'] })
          targetWin.postMessage(
            {
              type: 'apap:import-result',
              requestId,
              ok: true,
              count: importedNames.length,
              shinyCount: prepared.filter((p) => Boolean(p.route.farm_profile)).length,
              names: importedNames,
            },
            ROUTE_HUB_ORIGIN,
          )
        } catch (err) {
          targetWin.postMessage(
            {
              type: 'apap:import-result',
              requestId,
              ok: false,
              error: err instanceof Error ? err.message : '导入本地线路失败',
            },
            ROUTE_HUB_ORIGIN,
          )
        }
      }
    }

    window.addEventListener('message', onMessage)
    return () => window.removeEventListener('message', onMessage)
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [queryClient])

  const isDark = typeof document !== 'undefined' && document.documentElement.classList.contains('dark')
  const params = new URLSearchParams({ embed: 'apap', theme: isDark ? 'dark' : 'light', _r: String(reloadKey) })
  const iframeSrc = `${ROUTE_HUB_URL}?${params.toString()}`

  return (
    <div className="flex h-full min-h-0 flex-col bg-background">
      <div className="flex shrink-0 items-center justify-between gap-3 border-b bg-card px-4 py-2.5">
        <div className="flex min-w-0 items-center gap-2.5">
          <Globe className="size-4 shrink-0 text-primary" />
          <div className="min-w-0">
            <h1 className="truncate text-sm font-semibold leading-tight text-foreground">APAP线路库</h1>
            <p className="truncate text-[11px] text-muted-foreground">
              已开启软件直连模式：支持一键无感导入（冲突可选覆盖/新建）、勾选本地多条上传与文件夹管理
            </p>
          </div>
        </div>
        <div className="flex shrink-0 items-center gap-2">
          <Button
            size="sm"
            variant="outline"
            className="h-7 text-xs"
            onClick={() => {
              hubReadyRef.current = false
              setLoaded(false)
              setReloadKey((k) => k + 1)
            }}
          >
            <RefreshCw className="size-3.5" />
            刷新
          </Button>
          <Button size="sm" variant="outline" className="h-7 text-xs" asChild>
            <a href={ROUTE_HUB_URL} target="_blank" rel="noreferrer">
              <ExternalLink className="size-3.5" />
              浏览器打开
            </a>
          </Button>
        </div>
      </div>

      <div className="relative min-h-0 flex-1 bg-background">
        {!loaded && (
          <div className="pointer-events-none absolute inset-0 z-10 flex items-center justify-center bg-background/80 text-xs text-muted-foreground">
            正在加载 APAP线路库…
          </div>
        )}
        <iframe
          ref={iframeRef}
          key={reloadKey}
          src={iframeSrc}
          title="APAP线路库"
          className="h-full w-full border-0"
          onLoad={() => setLoaded(true)}
          allow="clipboard-write"
        />
      </div>
    </div>
  )
}
