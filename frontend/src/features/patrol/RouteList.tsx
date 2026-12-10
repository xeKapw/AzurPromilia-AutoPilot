import { useMemo, useState } from 'react'
import {
  ArrowDown,
  ArrowUp,
  ChevronDown,
  ChevronRight,
  Ellipsis,
  Eye,
  EyeOff,
  Folder,
  FolderInput,
  FolderOpen,
  FolderPlus,
  Pencil,
  Trash2,
} from 'lucide-react'
import { Checkbox } from '@/components/ui/checkbox'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Popover, PopoverContent, PopoverTrigger } from '@/components/ui/popover'
import { isFarmRoute, isGatherRoute, isRecordedRoute, RecordedRouteBadge, RoutePurposeBadge, shortRouteId } from '@/features/routes/RecordedRouteBadge'
import { confirmAction } from '@/lib/dialogs'
import {
  useConfigItem,
  useConfigSchema,
  useConfigSet,
  useRouteFolderManage,
  useRoutes,
  useRoutesFolderAssign,
} from '@/lib/queries'
import { cn } from '@/lib/utils'
import { useUi } from '@/stores/ui'

export const ROUTE_KEY = '巡航航线'
const PREFS_STORAGE_KEY = 'apap_route_prefs_v1'
const DEFAULT_FOLDER_KEY = '__default__'

type RoutePurposeTab = 'patrol' | 'gather' | 'farm'
type RouteFilter = 'all' | 'ordinary' | 'recorded'

interface MapRoutePrefs {
  order: string[]
  hidden: string[]
  collapsed?: string[]
}

type AllRoutePrefs = Record<string, MapRoutePrefs>

function loadRoutePrefs(): AllRoutePrefs {
  try {
    const raw = window.localStorage.getItem(PREFS_STORAGE_KEY)
    if (!raw) return {}
    const parsed = JSON.parse(raw)
    return parsed && typeof parsed === 'object' ? (parsed as AllRoutePrefs) : {}
  } catch {
    return {}
  }
}

function saveRoutePrefs(prefs: AllRoutePrefs) {
  try {
    window.localStorage.setItem(PREFS_STORAGE_KEY, JSON.stringify(prefs))
  } catch {
    // ignore quota / private mode errors
  }
}

const isQuickScanId = (id: string) => id.startsWith('qs-')
const isClassicStandardId = (id: string) => /^\d+$/.test(id)

/** 航线勾选：快扫78m / 标准45m 自动分流，支持全选/全不选、已勾选计数、排序与隐藏。 */
export function RouteList({ locked, following = false }: { locked: boolean; following?: boolean }) {
  const item = useConfigItem(ROUTE_KEY)
  const quickScanItem = useConfigItem('快速扫描刷新')
  const quickScanOn = quickScanItem?.value === true
  const farmLoopItem = useConfigItem('刷怪多线循环')
  const farmCooldownItem = useConfigItem('刷怪刷新冷却(分钟)')
  const farmLoopOn = farmLoopItem?.value === true
  const farmCooldownMin = Number(farmCooldownItem?.value ?? 10) || 10
  const schema = useConfigSchema()
  const set = useConfigSet()
  const { mapId, setHoverRoute } = useUi()
  const activeMapId = schema.data?.map_id ?? mapId
  const library = useRoutes(activeMapId)
  const folderManage = useRouteFolderManage(activeMapId)
  const folderAssign = useRoutesFolderAssign(activeMapId)
  const [purpose, setPurpose] = useState<RoutePurposeTab>('patrol')
  const [filter, setFilter] = useState<RouteFilter>('all')
  const activeFolder = useUi((s) => s.patrolFolderFilter)
  const setActiveFolder = useUi((s) => s.setPatrolFolderFilter)
  const [newFolderOpen, setNewFolderOpen] = useState(false)
  const [newFolderName, setNewFolderName] = useState('')
  const [renamingFolder, setRenamingFolder] = useState<string | null>(null)
  const [renameValue, setRenameValue] = useState('')
  const [moveRouteId, setMoveRouteId] = useState<string | null>(null)
  const [moveNewFolder, setMoveNewFolder] = useState('')
  const [folderError, setFolderError] = useState('')
  const [showHidden, setShowHidden] = useState(false)
  const [allPrefs, setAllPrefs] = useState<AllRoutePrefs>(() => loadRoutePrefs())

  const mapPrefs: MapRoutePrefs = allPrefs[activeMapId] ?? { order: [], hidden: [], collapsed: [] }
  const hiddenSet = useMemo(() => new Set(mapPrefs.hidden), [mapPrefs.hidden])
  const collapsedSet = useMemo(() => new Set(mapPrefs.collapsed ?? []), [mapPrefs.collapsed])

  const updateMapPrefs = (updater: (prev: MapRoutePrefs) => MapRoutePrefs) => {
    setAllPrefs((prev) => {
      const cur = prev[activeMapId] ?? { order: [], hidden: [], collapsed: [] }
      const next = { ...prev, [activeMapId]: updater(cur) }
      saveRoutePrefs(next)
      return next
    })
  }

  const toggleCollapseFolder = (folderKey: string) => {
    updateMapPrefs((prev) => {
      const cur = prev.collapsed ?? []
      const exists = cur.includes(folderKey)
      return {
        ...prev,
        collapsed: exists ? cur.filter((x) => x !== folderKey) : [...cur, folderKey],
      }
    })
  }

  const readonlyRoutes = library.data?.readonly !== false
  const folderBusy = locked || readonlyRoutes || folderManage.isPending || folderAssign.isPending

  const folders = useMemo(() => {
    const out: string[] = []
    const seen = new Set<string>()
    for (const f of library.data?.route_store?.folders ?? []) {
      const c = f.trim()
      if (c && !seen.has(c)) {
        seen.add(c)
        out.push(c)
      }
    }
    for (const r of library.data?.route_store?.routes ?? []) {
      const c = (r.folder || '').trim()
      if (c && !seen.has(c)) {
        seen.add(c)
        out.push(c)
      }
    }
    return out
  }, [library.data])

  const effectiveActiveFolder =
    activeFolder === '__all__' || activeFolder === DEFAULT_FOLDER_KEY || folders.includes(activeFolder)
      ? activeFolder
      : '__all__'

  if (!item) return null

  const byId = new Map((library.data?.route_store?.routes ?? []).map((r) => [r.id, r]))
  const folderOf = (id: string) => (byId.get(id)?.folder || '').trim()
  const selectedList = Array.isArray(item.value) ? (item.value as string[]) : []
  const selected = new Set(selectedList)

  // Apply user custom ordering to options; fallback to folder-grouped natural name sort (001 → 002 → 003…)
  const orderIndex = new Map(mapPrefs.order.map((id, idx) => [id, idx]))
  const folderOrderIndex = new Map(folders.map((f, idx) => [f, idx + 1]))
  const displayNameOf = (id: string) => (byId.get(id)?.name || id).trim()
  const orderedOptions = [...item.options].sort((a, b) => {
    const ia = orderIndex.get(a)
    const ib = orderIndex.get(b)
    if (ia !== undefined && ib !== undefined) return ia - ib
    if (ia !== undefined) return -1
    if (ib !== undefined) return 1
    const fa = folderOf(a)
    const fb = folderOf(b)
    if (fa !== fb) {
      const fia = fa ? (folderOrderIndex.get(fa) ?? 9999) : 0
      const fib = fb ? (folderOrderIndex.get(fb) ?? 9999) : 0
      if (fia !== fib) return fia - fib
      return fa.localeCompare(fb, 'zh-CN', { numeric: true, sensitivity: 'base' })
    }
    const cmp = displayNameOf(a).localeCompare(displayNameOf(b), 'zh-CN', { numeric: true, sensitivity: 'base' })
    if (cmp !== 0) return cmp
    return item.options.indexOf(a) - item.options.indexOf(b)
  })

  const save = (next: Set<string>, customOrder?: string[]) => {
    const baseOrder = customOrder ?? orderedOptions
    const nextList = baseOrder.filter((o) => next.has(o))
    set.mutate({ key: item.key, value: nextList })
  }

  const toggle = (id: string, on: boolean) => {
    set.mutate({
      key: item.key,
      value: (current: unknown) => {
        const next = new Set(Array.isArray(current) ? (current as string[]) : [])
        if (on) next.add(id)
        else next.delete(id)
        return orderedOptions.filter((option) => next.has(option))
      },
    })
  }

  // Split patrol vs gather vs farm, and for patrol auto-filter between 78m QuickScan vs 45m Classic
  const farmOptions = orderedOptions.filter((id) => isFarmRoute(byId.get(id)))
  const gatherOptions = orderedOptions.filter((id) => !isFarmRoute(byId.get(id)) && isGatherRoute(byId.get(id)))
  const allPatrolOptions = orderedOptions.filter((id) => !isFarmRoute(byId.get(id)) && !isGatherRoute(byId.get(id)))
  const hasQuickScan = allPatrolOptions.some(isQuickScanId)
  const patrolOptions = hasQuickScan
    ? allPatrolOptions.filter((id) => {
        if (quickScanOn) return !isClassicStandardId(id)
        return !isQuickScanId(id)
      })
    : allPatrolOptions
  const tabOptions = purpose === 'farm' ? farmOptions : purpose === 'gather' ? gatherOptions : patrolOptions

  const activeTabOptions = tabOptions.filter((id) => !hiddenSet.has(id))
  const hiddenTabOptions = tabOptions.filter((id) => hiddenSet.has(id))

  let ordinaryCount = 0
  let recordedCount = 0
  for (const id of activeTabOptions) {
    const r = byId.get(id)
    if (r && isRecordedRoute(r)) recordedCount += 1
    else ordinaryCount += 1
  }

  const typeFilteredOptions = filter !== 'all'
    ? activeTabOptions.filter((id) => {
        const r = byId.get(id)
        const rec = Boolean(r && isRecordedRoute(r))
        return filter === 'recorded' ? rec : !rec
      })
    : activeTabOptions

  // 按文件夹统计数量（基于当前用途 + 类型筛选后的可见列表）
  const folderCounts = new Map<string, number>()
  let defaultFolderCount = 0
  for (const id of typeFilteredOptions) {
    const f = folderOf(id)
    if (!f) defaultFolderCount += 1
    else folderCounts.set(f, (folderCounts.get(f) ?? 0) + 1)
  }

  const visibleOptions =
    effectiveActiveFolder === '__all__'
      ? typeFilteredOptions
      : effectiveActiveFolder === DEFAULT_FOLDER_KEY
        ? typeFilteredOptions.filter((id) => !folderOf(id))
        : typeFilteredOptions.filter((id) => folderOf(id) === effectiveActiveFolder)

  const visibleSet = new Set(visibleOptions)
  const validSelected = selectedList.filter((id) => item.options.includes(id))
  const hiddenOrOtherSelected = validSelected.filter((id) => !visibleSet.has(id))

  const handleCreateFolder = async () => {
    const clean = newFolderName.trim()
    if (!clean || folderBusy) return
    setFolderError('')
    try {
      await folderManage.mutateAsync({ action: 'create', name: clean })
      setNewFolderName('')
      setNewFolderOpen(false)
      setActiveFolder(clean)
    } catch (err) {
      setFolderError(err instanceof Error ? err.message : '新建文件夹失败')
    }
  }

  const handleRenameFolder = async (oldName: string) => {
    const clean = renameValue.trim()
    if (!clean || folderBusy) return
    if (clean === oldName) {
      setRenamingFolder(null)
      return
    }
    setFolderError('')
    try {
      await folderManage.mutateAsync({ action: 'rename', name: oldName, new_name: clean })
      if (activeFolder === oldName) setActiveFolder(clean)
      setRenamingFolder(null)
      setRenameValue('')
    } catch (err) {
      setFolderError(err instanceof Error ? err.message : '重命名文件夹失败')
    }
  }

  const handleDeleteFolder = async (folderName: string, deleteRoutes: boolean) => {
    if (folderBusy) return
    const msg = deleteRoutes
      ? `确定删除文件夹「${folderName}」及其内部的所有非默认线路？该操作不可恢复。`
      : `确定删除文件夹「${folderName}」？文件夹内的线路会保留并移回「默认（未分组）」。`
    if (!(await confirmAction(msg))) return
    setFolderError('')
    try {
      await folderManage.mutateAsync({ action: 'delete', name: folderName, delete_routes: deleteRoutes })
      if (activeFolder === folderName) setActiveFolder('__all__')
    } catch (err) {
      setFolderError(err instanceof Error ? err.message : '删除文件夹失败')
    }
  }

  const handleAssignRouteFolder = async (routeId: string, targetFolder: string) => {
    if (folderBusy) return
    setFolderError('')
    try {
      await folderAssign.mutateAsync({ route_ids: [routeId], folder: targetFolder.trim() })
      setMoveRouteId(null)
      setMoveNewFolder('')
    } catch (err) {
      setFolderError(err instanceof Error ? err.message : '移动线路失败')
    }
  }

  const moveRoute = (id: string, dir: -1 | 1, scopeList: string[] = visibleOptions) => {
    const visIdx = scopeList.indexOf(id)
    const targetIdx = visIdx + dir
    if (visIdx < 0 || targetIdx < 0 || targetIdx >= scopeList.length) return
    const swapId = scopeList[targetIdx]
    const nextOrder = [...orderedOptions]
    const posA = nextOrder.indexOf(id)
    const posB = nextOrder.indexOf(swapId)
    if (posA < 0 || posB < 0) return
    nextOrder[posA] = swapId
    nextOrder[posB] = id
    updateMapPrefs((prev) => ({ ...prev, order: nextOrder }))
    // Also re-save selected order if either route is selected
    if (selected.has(id) || selected.has(swapId)) {
      save(selected, nextOrder)
    }
  }

  const hideRoute = (id: string) => {
    updateMapPrefs((prev) => ({
      ...prev,
      hidden: prev.hidden.includes(id) ? prev.hidden : [...prev.hidden, id],
    }))
    if (selected.has(id)) {
      const next = new Set(selected)
      next.delete(id)
      save(next)
    }
  }

  const unhideRoute = (id: string) => {
    updateMapPrefs((prev) => ({
      ...prev,
      hidden: prev.hidden.filter((x) => x !== id),
    }))
  }

  const unhideAllInTab = () => {
    const toRestore = new Set(hiddenTabOptions)
    updateMapPrefs((prev) => ({
      ...prev,
      hidden: prev.hidden.filter((x) => !toRestore.has(x)),
    }))
    setShowHidden(false)
  }

  return (
    <section className="mt-5 first:mt-0">
      <div className="mb-2 flex items-center justify-between gap-2">
        <div className="inline-flex items-center gap-0.5 rounded-lg bg-muted/70 p-0.5 text-xs" role="tablist" aria-label="线路用途切换">
          {([
            ['patrol', `巡航 ${activeTabOptions.length === patrolOptions.length && purpose === 'patrol' ? patrolOptions.length : patrolOptions.filter((id) => !hiddenSet.has(id)).length}`],
            ['gather', `采集 ${gatherOptions.filter((id) => !hiddenSet.has(id)).length}`],
            ['farm', `刷怪/刷闪 ${farmOptions.filter((id) => !hiddenSet.has(id)).length}`],
          ] as const).map(([key, label]) => (
            <button
              key={key}
              type="button"
              role="tab"
              aria-selected={purpose === key}
              onClick={() => setPurpose(key)}
              className={cn(
                'rounded-md px-2.5 py-1 text-[11px] font-semibold transition-all outline-none focus-visible:ring-[3px] focus-visible:ring-ring',
                purpose === key ? 'bg-card text-foreground shadow-xs' : 'text-muted-foreground hover:text-foreground',
              )}
            >
              {label}
            </button>
          ))}
        </div>
        <span
          className={cn(
            'rounded-full px-2 py-0.5 text-[11px] font-medium tabular-nums',
            validSelected.length > 0
              ? 'bg-primary/15 text-primary'
              : 'bg-muted/70 text-muted-foreground',
          )}
        >
          已勾选 {validSelected.length} 条
        </span>
      </div>

      {!locked && !following && (
        <div className="mb-2 flex items-center justify-between gap-2">
          <span className="text-[11px] text-muted-foreground">
            {purpose === 'patrol'
              ? (quickScanOn ? '当前显示：78m 快扫航线（旧 50m 已隐藏）' : '当前显示：50m 标准航线（78m 快扫已隐藏）')
              : purpose === 'farm'
                ? '当前显示：刷怪 / 刷闪工作站线路（电子围栏 / 多点闭环）'
                : '当前显示：采集航线'}
          </span>
          <div className="flex items-center gap-1">
            <Button
              size="sm"
              variant="ghost"
              className="h-6 px-2 text-[11px]"
              disabled={!visibleOptions.length}
              onClick={() => save(new Set([...selected, ...visibleOptions]))}
            >
              全选
            </Button>
            <Button
              size="sm"
              variant="ghost"
              className="h-6 px-2 text-[11px]"
              disabled={!selected.size}
              onClick={() => save(new Set())}
            >
              全不选
            </Button>
          </div>
        </div>
      )}

      <div className="mb-2 flex items-center gap-1 rounded-xl bg-muted/60 p-1 text-xs" role="group" aria-label="按类型筛选航线">
        {([
          ['all', `全部 ${activeTabOptions.length}`],
          ['ordinary', `普通 ${ordinaryCount}`],
          ['recorded', `录制 ${recordedCount}`],
        ] as const).map(([key, label]) => (
          <button
            key={key}
            type="button"
            onClick={() => setFilter(key)}
            className={cn(
              'flex-1 rounded-lg py-1 text-center text-[11px] font-medium transition-all outline-none focus-visible:ring-[3px] focus-visible:ring-ring',
              filter === key ? 'bg-card text-foreground shadow-xs' : 'text-muted-foreground hover:text-foreground',
            )}
          >
            {label}
          </button>
        ))}
      </div>

      {/* 文件夹筛选与新建栏 */}
      <div className="mb-2.5 flex flex-wrap items-center gap-1" role="group" aria-label="按文件夹筛选航线">
        <button
          type="button"
          onClick={() => setActiveFolder('__all__')}
          className={cn(
            'inline-flex items-center gap-1 rounded-lg border px-2 py-0.5 text-[11px] font-medium transition-colors',
            effectiveActiveFolder === '__all__'
              ? 'border-primary/40 bg-primary/12 text-primary'
              : 'border-border/50 bg-card/40 text-muted-foreground hover:text-foreground',
          )}
        >
          <span>全部</span>
          <span className="text-[10px] opacity-75">{typeFilteredOptions.length}</span>
        </button>
        {folders.length > 0 && (
          <button
            type="button"
            onClick={() => setActiveFolder(DEFAULT_FOLDER_KEY)}
            className={cn(
              'inline-flex items-center gap-1 rounded-lg border px-2 py-0.5 text-[11px] font-medium transition-colors',
              effectiveActiveFolder === DEFAULT_FOLDER_KEY
                ? 'border-primary/40 bg-primary/12 text-primary'
                : 'border-border/50 bg-card/40 text-muted-foreground hover:text-foreground',
            )}
          >
            <Folder className="size-3" />
            <span>默认</span>
            <span className="text-[10px] opacity-75">{defaultFolderCount}</span>
          </button>
        )}
        {folders.map((fname) => {
          const cnt = folderCounts.get(fname) ?? 0
          const active = effectiveActiveFolder === fname
          return (
            <button
              key={fname}
              type="button"
              onClick={() => setActiveFolder(fname)}
              title={`仅查看文件夹：${fname}`}
              className={cn(
                'inline-flex max-w-[140px] items-center gap-1 rounded-lg border px-2 py-0.5 text-[11px] font-medium transition-colors',
                active
                  ? 'border-primary/40 bg-primary/12 text-primary'
                  : 'border-border/50 bg-card/40 text-muted-foreground hover:text-foreground',
              )}
            >
              {active ? <FolderOpen className="size-3 shrink-0" /> : <Folder className="size-3 shrink-0" />}
              <span className="truncate">{fname}</span>
              <span className="shrink-0 text-[10px] opacity-75">{cnt}</span>
            </button>
          )
        })}
        {!locked && !readonlyRoutes && (
          <Popover open={newFolderOpen} onOpenChange={setNewFolderOpen}>
            <PopoverTrigger asChild>
              <button
                type="button"
                title="新建线路文件夹"
                className="inline-flex items-center gap-1 rounded-lg border border-dashed border-border/70 px-2 py-0.5 text-[11px] font-medium text-muted-foreground transition-colors hover:border-primary/50 hover:text-primary"
              >
                <FolderPlus className="size-3" />
                <span>新建文件夹</span>
              </button>
            </PopoverTrigger>
            <PopoverContent align="start" className="w-60 space-y-2 p-2.5">
              <div className="text-xs font-medium">新建线路文件夹</div>
              <Input
                value={newFolderName}
                onChange={(e) => setNewFolderName(e.target.value)}
                onKeyDown={(e) => {
                  if (e.key === 'Enter') void handleCreateFolder()
                }}
                maxLength={60}
                placeholder="例如：群友A快扫、自用"
                className="h-7 text-xs"
              />
              <div className="flex justify-end gap-1.5">
                <Button size="sm" variant="ghost" className="h-6 px-2 text-[11px]" onClick={() => setNewFolderOpen(false)}>
                  取消
                </Button>
                <Button
                  size="sm"
                  className="h-6 px-2.5 text-[11px]"
                  disabled={!newFolderName.trim() || folderBusy}
                  onClick={() => void handleCreateFolder()}
                >
                  创建
                </Button>
              </div>
            </PopoverContent>
          </Popover>
        )}
      </div>

      {folderError && (
        <p role="alert" className="mb-2 rounded-lg border border-destructive/30 bg-destructive/10 px-2.5 py-1.5 text-xs text-destructive">
          {folderError}
        </p>
      )}

      {(() => {
        const allMapSel = schema.data?.map_route_selections ?? {}
        const otherMapTotal = Object.entries(allMapSel).reduce(
          (acc, [mid, rids]) => (mid !== activeMapId && Array.isArray(rids) ? acc + rids.length : acc),
          0,
        )
        if (otherMapTotal <= 0) return null
        return (
          <div
            role="status"
            className="mb-2 flex items-center justify-between gap-2 rounded-lg border border-primary/35 bg-primary/10 px-2.5 py-1.5 text-xs text-primary"
          >
            <span>另有 {otherMapTotal} 条非当前地图线路处于勾选状态</span>
            {!locked && (
              <button
                type="button"
                onClick={() => set.mutate({ key: '_多图巡航航线', value: validSelected.length ? { [activeMapId]: validSelected } : {} })}
                className="shrink-0 rounded bg-primary/20 px-1.5 py-0.5 text-[11px] font-medium hover:bg-primary/30"
              >
                仅保留当前
              </button>
            )}
          </div>
        )
      })()}

      {hiddenOrOtherSelected.length > 0 && (
        <div
          role="status"
          className="mb-2 flex items-center justify-between gap-2 rounded-lg border border-warning/35 bg-warning/10 px-2.5 py-1.5 text-xs text-warning"
        >
          <span>另有 {hiddenOrOtherSelected.length} 条非当前列表线路处于勾选状态</span>
          {!locked && (
            <button
              type="button"
              onClick={() => save(new Set(validSelected.filter((id) => visibleSet.has(id))))}
              className="shrink-0 rounded bg-warning/20 px-1.5 py-0.5 text-[11px] font-medium hover:bg-warning/30"
            >
              仅保留当前
            </button>
          )}
        </div>
      )}

      {schema.data?.route_options_error && (
        <p role="alert" className="mb-2 rounded-lg border border-destructive/30 bg-destructive/10 px-2.5 py-1.5 text-xs text-destructive">
          航线选项读取失败：{schema.data.route_options_error}
        </p>
      )}
      {[...selected].some((id) => !item.options.includes(id)) && (
        <p role="alert" className="mb-2 rounded-lg border border-warning/30 bg-warning/10 px-2.5 py-1.5 text-xs text-warning">
          已选航线不在当前库中，请重新选择。
        </p>
      )}
      {set.error && (
        <p role="alert" className="mb-2 rounded-lg border border-destructive/30 bg-destructive/10 px-2.5 py-1.5 text-xs text-destructive">
          航线选择保存失败：{set.error.message}
        </p>
      )}

      {(() => {
        const renderRouteCard = (id: string, idx: number, scopeList: string[]) => {
          const route = byId.get(id)
          const on = selected.has(id)
          const name = route?.name.replace(/^\d+\s*·\s*/, '') ?? '未保存的航线'
          const shortId = shortRouteId(id)
          const duration = route?.input_track?.duration
          const curFolder = folderOf(id)
          return (
            <div
              key={id}
              onMouseEnter={() => setHoverRoute(id)}
              className={cn(
                'group flex flex-col gap-1 rounded-xl border px-3 py-2 transition-all',
                on
                  ? 'border-primary/35 bg-primary/[0.06] shadow-[0_1px_2px_rgba(0,0,0,0.03)]'
                  : 'border-border/50 bg-card/40 hover:border-border hover:bg-muted/50',
              )}
            >
              <div className="flex min-w-0 items-center gap-1.5">
                <label className={cn('flex min-w-0 flex-1 items-center gap-1.5', locked ? 'cursor-default' : 'cursor-pointer')}>
                  <Checkbox checked={on} disabled={locked} onCheckedChange={(v) => toggle(id, v === true)} />
                  <span className={cn('min-w-0 flex-1 truncate text-[13px] font-medium', !route && 'text-muted-foreground')}>{name}</span>
                </label>
                <RoutePurposeBadge route={route} />
                <RecordedRouteBadge route={route} />
                {!locked && (
                  <div className="flex shrink-0 items-center gap-0.5 opacity-60 transition-opacity group-hover:opacity-100">
                    {!readonlyRoutes && route && (
                      <Popover
                        open={moveRouteId === id}
                        onOpenChange={(open) => {
                          setMoveRouteId(open ? id : null)
                          if (!open) setMoveNewFolder('')
                        }}
                      >
                        <PopoverTrigger asChild>
                          <button
                            type="button"
                            title={curFolder ? `移动文件夹（当前：${curFolder}）` : '移动到文件夹'}
                            className="rounded p-0.5 text-muted-foreground hover:bg-muted hover:text-foreground"
                          >
                            <FolderInput className="size-3" />
                          </button>
                        </PopoverTrigger>
                        <PopoverContent align="end" className="w-56 space-y-1.5 p-2">
                          <div className="px-1 text-[11px] font-medium text-muted-foreground">移动到文件夹</div>
                          <div className="flex max-h-40 flex-col gap-0.5 overflow-y-auto">
                            <button
                              type="button"
                              disabled={!curFolder || folderBusy}
                              onClick={() => void handleAssignRouteFolder(id, '')}
                              className={cn(
                                'flex items-center justify-between rounded-md px-2 py-1 text-left text-xs transition-colors',
                                !curFolder ? 'bg-primary/10 font-medium text-primary' : 'hover:bg-muted',
                              )}
                            >
                              <span>默认（未分组）</span>
                              {!curFolder && <span className="text-[10px]">当前</span>}
                            </button>
                            {folders.map((fname) => (
                              <button
                                key={fname}
                                type="button"
                                disabled={curFolder === fname || folderBusy}
                                onClick={() => void handleAssignRouteFolder(id, fname)}
                                className={cn(
                                  'flex items-center justify-between gap-2 rounded-md px-2 py-1 text-left text-xs transition-colors',
                                  curFolder === fname ? 'bg-primary/10 font-medium text-primary' : 'hover:bg-muted',
                                )}
                              >
                                <span className="truncate">{fname}</span>
                                {curFolder === fname && <span className="shrink-0 text-[10px]">当前</span>}
                              </button>
                            ))}
                          </div>
                          <div className="flex items-center gap-1 border-t pt-1.5">
                            <Input
                              value={moveNewFolder}
                              onChange={(e) => setMoveNewFolder(e.target.value)}
                              onKeyDown={(e) => {
                                if (e.key === 'Enter' && moveNewFolder.trim()) {
                                  void handleAssignRouteFolder(id, moveNewFolder.trim())
                                }
                              }}
                              maxLength={60}
                              placeholder="新建并移入…"
                              className="h-6 min-w-0 flex-1 text-[11px]"
                            />
                            <Button
                              size="sm"
                              className="h-6 shrink-0 px-2 text-[11px]"
                              disabled={!moveNewFolder.trim() || folderBusy}
                              onClick={() => void handleAssignRouteFolder(id, moveNewFolder.trim())}
                            >
                              移入
                            </Button>
                          </div>
                        </PopoverContent>
                      </Popover>
                    )}
                    <button
                      type="button"
                      title="上移"
                      disabled={idx === 0}
                      onClick={() => moveRoute(id, -1, scopeList)}
                      className="rounded p-0.5 text-muted-foreground hover:bg-muted hover:text-foreground disabled:opacity-25"
                    >
                      <ArrowUp className="size-3" />
                    </button>
                    <button
                      type="button"
                      title="下移"
                      disabled={idx === scopeList.length - 1}
                      onClick={() => moveRoute(id, 1, scopeList)}
                      className="rounded p-0.5 text-muted-foreground hover:bg-muted hover:text-foreground disabled:opacity-25"
                    >
                      <ArrowDown className="size-3" />
                    </button>
                    <button
                      type="button"
                      title="隐藏此航线"
                      onClick={() => hideRoute(id)}
                      className="rounded p-0.5 text-muted-foreground hover:bg-muted hover:text-foreground"
                    >
                      <EyeOff className="size-3" />
                    </button>
                  </div>
                )}
              </div>
              <div className="flex items-center gap-1.5 pl-6 text-[11px] text-muted-foreground tabular-nums">
                <span title={`完整编号：${id}`} className="rounded bg-muted/80 px-1.5 py-px font-mono text-[10px] text-muted-foreground">
                  {shortId}
                </span>
                {route?.fingerprint && (
                  <span
                    title={`路线内容指纹：#${route.fingerprint}（与 APAP线路库一致即表示同一版本）`}
                    className="rounded bg-primary/10 px-1.5 py-px font-mono text-[10px] font-medium text-primary"
                  >
                    #{route.fingerprint}
                  </span>
                )}
                <span>·</span>
                <span>{route ? `${route.waypoints.length} 点` : '—'}</span>
                {typeof duration === 'number' && duration > 0 && (
                  <>
                    <span>·</span>
                    <span>{duration >= 60 ? `${Math.floor(duration / 60)}分${Math.round(duration % 60)}秒` : `${Math.round(duration)}秒`}</span>
                  </>
                )}
              </div>
            </div>
          )
        }

        const shouldGroupByFolders = folders.length > 0
        if (!shouldGroupByFolders) {
          if (!visibleOptions.length) {
            return (
              <p className="rounded-xl border border-dashed border-border/60 bg-muted/20 px-3 py-4 text-center text-xs text-muted-foreground">
                {purpose === 'gather' ? '暂无采集线路' : '暂无符合筛选条件的线路'}
              </p>
            )
          }
          return (
            <div className="flex flex-col gap-1.5" onMouseLeave={() => setHoverRoute(null)}>
              {visibleOptions.map((id, idx) => renderRouteCard(id, idx, visibleOptions))}
            </div>
          )
        }

        // 存在文件夹时按文件夹分组折叠展示（默认未分组 + 各自定义文件夹）
        const groups: { key: string; label: string; isCustom: boolean; ids: string[] }[] = []
        if (effectiveActiveFolder === '__all__' || effectiveActiveFolder === DEFAULT_FOLDER_KEY) {
          const defIds = typeFilteredOptions.filter((id) => !folderOf(id))
          if (defIds.length > 0 || effectiveActiveFolder === DEFAULT_FOLDER_KEY) {
            groups.push({ key: DEFAULT_FOLDER_KEY, label: '默认（未分组）', isCustom: false, ids: defIds })
          }
        }
        const targetFolders =
          effectiveActiveFolder === '__all__'
            ? folders
            : effectiveActiveFolder === DEFAULT_FOLDER_KEY
              ? []
              : [effectiveActiveFolder]
        for (const fname of targetFolders) {
          const fids = typeFilteredOptions.filter((id) => folderOf(id) === fname)
          groups.push({ key: fname, label: fname, isCustom: true, ids: fids })
        }

        if (!groups.length) {
          return (
            <p className="rounded-xl border border-dashed border-border/60 bg-muted/20 px-3 py-4 text-center text-xs text-muted-foreground">
              {purpose === 'gather' ? '暂无采集线路' : '暂无符合筛选条件的线路'}
            </p>
          )
        }

        return (
          <div className="flex flex-col gap-2" onMouseLeave={() => setHoverRoute(null)}>
            {groups.map((grp) => {
              const isCollapsed = collapsedSet.has(grp.key) && effectiveActiveFolder === '__all__'
              const selectedInGrp = grp.ids.filter((id) => selected.has(id)).length
              const allInGrpSelected = grp.ids.length > 0 && selectedInGrp === grp.ids.length
              const isRenaming = grp.isCustom && renamingFolder === grp.label
              return (
                <div key={grp.key} className="rounded-xl border border-border/60 bg-muted/15 p-1.5">
                  <div className="flex items-center gap-1 px-1 py-0.5">
                    <button
                      type="button"
                      onClick={() => toggleCollapseFolder(grp.key)}
                      className="flex min-w-0 flex-1 items-center gap-1.5 text-left text-xs font-medium text-foreground"
                    >
                      {isCollapsed ? (
                        <ChevronRight className="size-3.5 shrink-0 text-muted-foreground" />
                      ) : (
                        <ChevronDown className="size-3.5 shrink-0 text-muted-foreground" />
                      )}
                      {isCollapsed ? (
                        <Folder className="size-3.5 shrink-0 text-primary/80" />
                      ) : (
                        <FolderOpen className="size-3.5 shrink-0 text-primary" />
                      )}
                      {!isRenaming && <span className="truncate">{grp.label}</span>}
                    </button>
                    {isRenaming ? (
                      <div className="flex flex-1 items-center gap-1">
                        <Input
                          value={renameValue}
                          onChange={(e) => setRenameValue(e.target.value)}
                          onKeyDown={(e) => {
                            if (e.key === 'Enter') void handleRenameFolder(grp.label)
                            if (e.key === 'Escape') setRenamingFolder(null)
                          }}
                          maxLength={60}
                          className="h-6 min-w-0 flex-1 text-xs"
                        />
                        <Button size="sm" className="h-6 px-2 text-[11px]" onClick={() => void handleRenameFolder(grp.label)}>
                          保存
                        </Button>
                        <Button size="sm" variant="ghost" className="h-6 px-1.5 text-[11px]" onClick={() => setRenamingFolder(null)}>
                          取消
                        </Button>
                      </div>
                    ) : (
                      <>
                        <span className="shrink-0 rounded bg-muted/80 px-1.5 py-px text-[10px] text-muted-foreground tabular-nums">
                          {selectedInGrp}/{grp.ids.length}
                        </span>
                        {!locked && grp.ids.length > 0 && (
                          <button
                            type="button"
                            onClick={() => {
                              const next = new Set(selected)
                              if (allInGrpSelected) {
                                grp.ids.forEach((id) => next.delete(id))
                              } else {
                                grp.ids.forEach((id) => next.add(id))
                              }
                              save(next)
                            }}
                            className="shrink-0 rounded px-1.5 py-0.5 text-[10px] font-medium text-primary hover:bg-primary/10"
                          >
                            {allInGrpSelected ? '取消本夹' : '全选本夹'}
                          </button>
                        )}
                        {grp.isCustom && !locked && !readonlyRoutes && (
                          <Popover>
                            <PopoverTrigger asChild>
                              <button
                                type="button"
                                title="管理文件夹"
                                className="shrink-0 rounded p-0.5 text-muted-foreground hover:bg-muted hover:text-foreground"
                              >
                                <Ellipsis className="size-3.5" />
                              </button>
                            </PopoverTrigger>
                            <PopoverContent align="end" className="w-48 space-y-0.5 p-1.5">
                              <Button
                                size="sm"
                                variant="ghost"
                                className="h-7 w-full justify-start gap-1.5 px-2 text-xs"
                                onClick={() => {
                                  setRenamingFolder(grp.label)
                                  setRenameValue(grp.label)
                                }}
                              >
                                <Pencil className="size-3" />
                                重命名文件夹
                              </Button>
                              <Button
                                size="sm"
                                variant="ghost"
                                className="h-7 w-full justify-start gap-1.5 px-2 text-xs"
                                onClick={() => void handleDeleteFolder(grp.label, false)}
                              >
                                <Trash2 className="size-3 text-muted-foreground" />
                                仅删除文件夹
                              </Button>
                              <Button
                                size="sm"
                                variant="ghost"
                                className="h-7 w-full justify-start gap-1.5 px-2 text-xs text-destructive hover:bg-destructive/10 hover:text-destructive"
                                onClick={() => void handleDeleteFolder(grp.label, true)}
                              >
                                <Trash2 className="size-3" />
                                删除文件夹及夹内线路
                              </Button>
                            </PopoverContent>
                          </Popover>
                        )}
                      </>
                    )}
                  </div>
                  {!isCollapsed && (
                    <div className="mt-1.5 flex flex-col gap-1.5">
                      {grp.ids.length === 0 ? (
                        <p className="rounded-lg border border-dashed border-border/50 px-2.5 py-2 text-center text-[11px] text-muted-foreground">
                          文件夹暂无匹配线路（可在线路右侧点击移动图标加入）
                        </p>
                      ) : (
                        grp.ids.map((id, idx) => renderRouteCard(id, idx, grp.ids))
                      )}
                    </div>
                  )}
                </div>
              )
            })}
          </div>
        )
      })()}

      {hiddenTabOptions.length > 0 && (
        <div className="mt-2.5 rounded-xl border border-border/50 bg-muted/20 px-2.5 py-2 text-xs">
          <div className="flex items-center justify-between gap-2">
            <button
              type="button"
              onClick={() => setShowHidden((v) => !v)}
              className="flex items-center gap-1.5 text-[11px] font-medium text-muted-foreground hover:text-foreground"
            >
              <Eye className="size-3" />
              <span>已隐藏 {hiddenTabOptions.length} 条航线（{showHidden ? '收起' : '展开'}）</span>
            </button>
            {!locked && (
              <button
                type="button"
                onClick={unhideAllInTab}
                className="text-[11px] text-primary hover:underline"
              >
                全部恢复
              </button>
            )}
          </div>
          {showHidden && (
            <div className="mt-2 flex flex-col gap-1">
              {hiddenTabOptions.map((id) => {
                const route = byId.get(id)
                const name = route?.name.replace(/^\d+\s*·\s*/, '') ?? id
                return (
                  <div key={id} className="flex items-center justify-between gap-2 rounded-lg bg-card/50 px-2 py-1 text-[11px]">
                    <span className="truncate text-muted-foreground">{name}</span>
                    {!locked && (
                      <button
                        type="button"
                        onClick={() => unhideRoute(id)}
                        className="shrink-0 rounded px-1.5 py-0.5 text-primary hover:bg-primary/10"
                      >
                        恢复
                      </button>
                    )}
                  </div>
                )
              })}
            </div>
          )}
        </div>
      )}
      {purpose === 'farm' && (
        <div className="mt-2.5 space-y-2 rounded-xl border border-amber-500/25 bg-amber-500/[0.05] px-3 py-2 text-xs">
          <label className="flex cursor-pointer items-center justify-between gap-2">
            <span>
              <span className="block font-medium text-foreground">跨线循环刷怪（TP1 → TP2 → …）</span>
              <span className="text-[11px] text-muted-foreground">跑完本轮勾选线路后按刷新周期自动重开（遇闪确认仍停机）</span>
            </span>
            <Checkbox
              aria-label="跨线循环刷怪"
              checked={farmLoopOn}
              disabled={locked || !farmLoopItem}
              onCheckedChange={(checked) => set.mutate({ key: '刷怪多线循环', value: checked === true })}
            />
          </label>
          {farmLoopOn && (
            <div className="flex items-center justify-between gap-2 border-t border-border/50 pt-1.5 text-[11px]">
              <span className="text-muted-foreground">每轮奇波刷新冷却（分钟）</span>
              <Input
                type="number"
                aria-label="每轮刷新冷却分钟"
                min={0}
                max={120}
                step={1}
                disabled={locked || !farmCooldownItem}
                className="h-6.5 w-16 px-1.5 text-center font-mono text-xs"
                value={farmCooldownMin}
                onChange={(e) => {
                  const v = Math.max(0, Math.min(120, Number(e.target.value) || 0))
                  set.mutate({ key: '刷怪刷新冷却(分钟)', value: v })
                }}
              />
            </div>
          )}
        </div>
      )}
    </section>
  )
}
