import { ApiError } from '@/lib/api'
import { RouteProblems } from './RouteProblems'
import { numericKey, type NumericField } from '@/lib/numeric-edit'
import { departureAltitudeWarnings } from '@/lib/route-departure'
import { hasDialog, confirmAction } from '@/lib/dialogs'
import { MapReadinessPanel } from '@/components/shell/MapReadinessPanel'
import { useMapReadiness } from '@/lib/queries'
import { useEffect, useMemo, useRef, useState } from 'react'
import {
  Download,
  Ellipsis,
  Footprints,
  LocateFixed,
  ListChecks,
  Plane,
  Plus,
  RotateCcw,
  Save,
  Trash2,
  Upload,
} from 'lucide-react'
import { Panel, Section } from '@/components/shell/Panel'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Select } from '@/components/ui/select'
import { Popover, PopoverContent, PopoverTrigger } from '@/components/ui/popover'
import { Segmented } from '@/components/ui/segmented'
import { WaypointTimeline } from './WaypointTimeline'
import { WaypointProperties } from './WaypointProperties'
import { mapController } from '@/features/map/controller'
import { useGeometry, useHealth, useRouteImport, useRoutes, useRouteWrite, useRouteCheck } from '@/lib/queries'
import type { RouteDocument, Route } from '@/lib/types'
import { confirmRouteLeave, newId, numericProblems, useRouteDraft, type MapTool } from '@/stores/routeDraft'
import { useUi } from '@/stores/ui'
import { WaypointTools } from './WaypointTools'
import { RouteSources } from './RouteSources'

/** 起飞点升降提醒最多列出的可点击航点号；其余只计数。 */
const DEPARTURE_WARNING_LINKS = 8

export function RoutesPanel() {
  const mid = useUi((s) => s.mapId)
  const mapContext = useMapReadiness(mid)
  const routes = useRoutes(mid)
  const health = useHealth()
  const geometry = useGeometry(mid)
  const write = useRouteWrite(mid)
  const importer = useRouteImport(mid)
  const inspection = useRouteCheck(mid)
  const draft = useRouteDraft()
  const file = useRef<HTMLInputElement>(null)
  const [message, setMessage] = useState('')
  const [moreOpen, setMoreOpen] = useState(false)
  const library = useMemo(() => routes.data?.route_store?.routes ?? [], [routes.data])
  const inputProblems = numericProblems(draft.numericEdits)
  const route = draft.route
  // 起飞点升降提醒：不阻止保存，但只要草稿里还有就一直红字显示。
  const departureWarnings = useMemo(() => departureAltitudeWarnings(route?.waypoints ?? []), [route])
  const point = route?.waypoints.find((p) => p.id === draft.selected)
  const busy = write.isPending || importer.isPending || inspection.isPending || draft.saving
  const fingerprint = useMemo(() => JSON.stringify(route), [route])
  const saveError =
    write.variables?.action === 'save' && JSON.stringify(write.variables.route) !== fingerprint ? null : write.error
  const checkError =
    inspection.variables && JSON.stringify(inspection.variables) !== fingerprint ? null : inspection.error
  const error = saveError ?? importer.error ?? checkError ?? routes.error
  const validation =
    draft.validation?.mapId === mid && draft.validation.revision === geometry.data?.revision ? draft.validation : null
  const validate = async (current: Route) => {
    draft.clearValidation()
    const fingerprint = JSON.stringify(current)
    const result = await inspection.mutateAsync(current)
    if (!draft.setValidation({ mapId: mid, revision: result.map_revision, fingerprint, issues: result.issues }))
      throw new Error('航线已变化，本次检查结果已过期。')
    return result.valid
  }
  const inspect = async () => {
    if (busy || !draft.commitNumeric()) return
    const current = useRouteDraft.getState().route
    if (!current) return
    draft.setSaving(true)
    setMessage('')
    try {
      await validate(current)
    } catch (error) {
      setMessage(error instanceof Error ? error.message : '检查未完成，请重试。')
    } finally {
      draft.setSaving(false)
    }
  }
  const visibleMessage =
    message ||
    (validation
      ? validation.issues.length
        ? '检查发现首个阻断问题；修正后可继续检查，尚未保存。'
        : '几何与动作校验通过；未验证实际通行，也未保存。'
      : '')
  const locateProblem = (id: string, field?: string) => {
    const point = useRouteDraft.getState().route?.waypoints.find((item) => item.id === id)
    if (!point) return
    draft.select(id)
    if (Number.isFinite(point.x) && Number.isFinite(point.y)) mapController.flyTo(point.x, point.y)
    // 选中后属性区要等下一次渲染才展开；最多等几帧，找到目标输入框再聚焦。
    const focusField = (frames: number) => {
      const candidates = [...document.querySelectorAll<HTMLInputElement>('input[data-waypoint-input]')]
      const input = candidates.find(
        (item) =>
          item.dataset.waypointInput ===
          numericKey(
            id,
            field && ['x', 'y', 'altitude_seconds', 'landing_seconds'].includes(field) ? (field as NumericField) : 'x',
          ),
      )
      if (input) input.focus({ preventScroll: true })
      else if (frames > 0) window.requestAnimationFrame(() => focusField(frames - 1))
    }
    window.requestAnimationFrame(() => focusField(5))
  }

  useEffect(() => {
    if (!useRouteDraft.getState().route && !useRouteDraft.getState().saving) {
      const initial = library.find((r) => r.id === routes.data?.route_store?.active_route_id) ?? library[0]
      if (initial) useRouteDraft.getState().install(initial)
    }
  }, [library, routes.data, draft.saving])
  useEffect(() => {
    if (route) return mapController.onReady(() => mapController.fitPoints(route.waypoints.map((p) => [p.x, p.y])))
    // 只在切换航线时聚焦；拖动航点不抢占视口。
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [route?.id])
  useEffect(() => {
    const leave = (event: BeforeUnloadEvent) => {
      if (useRouteDraft.getState().dirty || useRouteDraft.getState().saving) {
        event.preventDefault()
        event.returnValue = ''
      }
    }
    const keydown = (event: KeyboardEvent) => {
      if (event.defaultPrevented || hasDialog()) return
      const target = event.target as HTMLElement
      if (target?.isContentEditable || target?.closest('input, textarea, select')) return
      if (event.key === 'Delete' && useRouteDraft.getState().mapEditing) {
        event.preventDefault()
        useRouteDraft.getState().removeSelected()
      }
      if ((event.ctrlKey || event.metaKey) && !event.altKey && !event.isComposing) {
        const key = event.key.toLowerCase()
        if (key === 'z' || (key === 'y' && !event.shiftKey)) {
          event.preventDefault()
          if (event.shiftKey || key === 'y') useRouteDraft.getState().redo()
          else useRouteDraft.getState().undo()
        }
      }
    }
    window.addEventListener('beforeunload', leave)
    window.addEventListener('keydown', keydown)
    return () => {
      window.removeEventListener('beforeunload', leave)
      window.removeEventListener('keydown', keydown)
    }
  }, [])
  const choose = async (id: string) => {
    const target = library.find((r) => r.id === id)
    if (target && (await confirmRouteLeave())) draft.install(target)
  }
  const create = async (copy = false) => {
    const original = route
    if (!(await confirmRouteLeave())) return
    draft.install(
      {
        id: newId('custom'),
        name: copy && original ? `${original.name} · 副本` : '新建航线',
        waypoints: copy && original ? original.waypoints.map((p) => ({ ...p, id: newId('wp') })) : [],
      },
      true,
    )
    if (!copy) draft.setAdding(true)
    setMessage(copy ? '副本尚未保存。' : '点击地图添加航点，至少需要两个点。')
  }
  const run = async (operation: Parameters<typeof write.mutateAsync>[0]) => {
    if (operation.action === 'save') {
      if (!draft.commitNumeric()) return
      const current = useRouteDraft.getState().route
      if (!current) return
      operation = { ...operation, route: current }
    }
    const currentId = useRouteDraft.getState().route?.id
    if (operation.action === 'reset' || operation.action === 'delete') {
      if (!(await confirmAction('确认执行？当前草稿修改将被丢弃，原始运行记录不会被改写。'))) return
    }
    draft.setSaving(true)
    try {
      if (operation.action === 'save' && !(await validate(operation.route))) {
        setMessage('')
        return
      }
      const result = await write.mutateAsync(operation)
      if (result.readonly) {
        setMessage('演示模式：未写盘，草稿仍未保存。')
        return
      }
      const saved = result.route_store?.routes.find((r) => r.id === currentId) ?? result.route_store?.routes[0]
      if (saved) {
        const selected = useRouteDraft.getState().selected
        draft.install(saved)
        if (operation.action === 'save' && saved.waypoints.some((point) => point.id === selected))
          draft.select(selected)
      } else draft.clear()
      setMessage(
        operation.action === 'save'
          ? departureAltitudeWarnings(operation.route.waypoints).length
            ? '航线已保存，但起飞点升降未填写，见下方红字。'
            : '航线已保存。'
          : '航线库已更新。',
      )
    } catch (error) {
      if (error instanceof ApiError && error.issues.length && operation.action === 'save')
        draft.setValidation({
          mapId: mid,
          revision: geometry.data?.revision ?? '',
          fingerprint: JSON.stringify(operation.route),
          issues: error.issues,
        })
      /* mutation错误显示在面板，不清除草稿。 */
    } finally {
      draft.setSaving(false)
    }
  }
  const importFile = async (selected: File | undefined) => {
    if (!selected || useRouteDraft.getState().saving) return
    draft.setSaving(true)
    setMessage('')
    try {
      if (selected.size > 512 * 1024) throw new Error('路线 JSON 不能超过 512 KiB。')
      const result = await importer.mutateAsync(JSON.parse(await selected.text()))
      draft.setSaving(false)
      if (!(await confirmRouteLeave(false))) return
      draft.install(result.route, true)
      setMessage('已导入并校验草稿，尚未保存。')
      setMoreOpen(false)
    } catch (error) {
      setMessage(`导入失败，原草稿已保留：${error instanceof Error ? error.message : '未知错误'}`)
    } finally {
      draft.setSaving(false)
      if (file.current) file.current.value = ''
    }
  }
  const exportFile = async () => {
    if (draft.saving || !draft.commitNumeric()) return
    const route = useRouteDraft.getState().route
    if (!route) return
    draft.setSaving(true)
    try {
      const checked = await importer.mutateAsync({ schema_version: 1, map_id: mid, route })
      const document: RouteDocument = { schema_version: 1, map_id: mid, route: checked.route }
      const url = URL.createObjectURL(new Blob([JSON.stringify(document, null, 2)], { type: 'application/json' }))
      const anchor = window.document.createElement('a')
      anchor.href = url
      anchor.download = `patrol-route-${route.id}.json`
      anchor.click()
      setTimeout(() => URL.revokeObjectURL(url), 1000)
      setMessage('航线已校验并导出，草稿未改写。')
    } catch (error) {
      setMessage(`导出失败，草稿已保留：${error instanceof Error ? error.message : '未知错误'}`)
    } finally {
      draft.setSaving(false)
    }
  }
  const reorder = (from: number, to: number) =>
    draft.edit((r) => {
      if (to < 0 || to >= r.waypoints.length || from === to) return
      const [p] = r.waypoints.splice(from, 1)
      r.waypoints.splice(to, 0, p)
    })
  const tool: MapTool = !draft.mapEditing ? 'browse' : draft.adding ? 'add' : draft.inserting ? 'insert' : 'drag'
  const selectedIndex = route?.waypoints.findIndex((item) => item.id === draft.selected) ?? -1
  const tools = [
    { value: 'browse', label: '浏览', hint: '浏览/选点，不拖动航点或点击加点。' },
    { value: 'drag', label: '拖点', hint: '在地图上拖动航点；Delete删除当前点，Ctrl+Z撤销。' },
    { value: 'add', label: '加点', hint: '点击地图向航线末尾追加航点。' },
    {
      value: 'insert',
      label: '插点',
      hint: '在线段附近出现＋后点击，在航段内部插入。',
      disabled: !route || route.waypoints.length < 2,
    },
  ]
  if (!mapContext.ready)
    return (
      <MapReadinessPanel title="航线" context={mapContext}>
        {draft.dirty && <p className="mt-3 text-xs text-warning">未保存草稿仍保留；恢复目录后可以继续编辑。</p>}
      </MapReadinessPanel>
    )

  return (
    <div data-route-workbench className="h-full">
      <Panel
        title="航线"
        subtitle={draft.dirty ? '草稿 · 未保存' : '航线库'}
        scrollBody={false}
        headerClassName="px-4 pt-3 pb-2"
        footerClassName="p-0"
        actions={
          <Popover open={moreOpen} onOpenChange={setMoreOpen}>
            <PopoverTrigger asChild>
              <Button
                size="icon-sm"
                variant="ghost"
                aria-label="航线更多操作"
                title="航线设置、来源与管理"
                disabled={busy}
              >
                <Ellipsis />
              </Button>
            </PopoverTrigger>
            <PopoverContent
              aria-label="航线管理"
              onInteractOutside={(event) => {
                if (hasDialog()) event.preventDefault()
              }}
              className="max-h-[75vh] w-[360px] overflow-y-auto p-4"
            >
              <h2 className="mb-3 text-sm font-semibold">航线管理</h2>
              <fieldset disabled={busy}>
                <label className="text-xs text-muted-foreground">
                  航线名称
                  <Input
                    aria-label="航线名称"
                    className="mt-1.5"
                    maxLength={160}
                    value={route?.name ?? ''}
                    disabled={!route}
                    onFocus={() => draft.beginEdit('route:name')}
                    onBlur={() => draft.endEdit('route:name')}
                    onChange={(event) =>
                      draft.edit((current) => {
                        current.name = event.target.value
                      }, 'route:name')
                    }
                  />
                </label>
                {route && (
                  <p className="mt-2 truncate font-mono text-[10px] text-muted-foreground" title={route.id}>
                    ID：{route.id}
                  </p>
                )}
                <div className="mt-3 grid grid-cols-2 gap-2">
                  <Button
                    size="sm"
                    variant="outline"
                    disabled={!route || route.waypoints.length < 2}
                    onClick={() => {
                      draft.setAllLegs(false)
                      setMoreOpen(false)
                    }}
                  >
                    <Plane />
                    整条飞行
                  </Button>
                  <Button
                    size="sm"
                    variant="outline"
                    disabled={!route || route.waypoints.length < 2}
                    onClick={() => {
                      draft.setAllLegs(true)
                      setMoreOpen(false)
                    }}
                  >
                    <Footprints />
                    整条陆行
                  </Button>
                </div>
                <p className="mt-2 text-[11px] text-muted-foreground">只改移动方式，不改坐标/升降/必达，支持撤销。</p>
                <RouteSources key={mid} mid={mid} onAdopt={() => setMoreOpen(false)} />
                <Section title="导入导出" className="border-t pt-3">
                  <div className="flex flex-wrap gap-2">
                    <Button size="sm" variant="outline" onClick={() => file.current?.click()}>
                      <Upload />
                      导入
                    </Button>
                    <Button
                      size="sm"
                      variant="outline"
                      disabled={!route || route.waypoints.length < 2 || inputProblems.length > 0}
                      onClick={() => void exportFile()}
                    >
                      <Download />
                      导出
                    </Button>
                    <input
                      ref={file}
                      type="file"
                      accept=".json,application/json"
                      aria-label="导入航线 JSON"
                      className="hidden"
                      onChange={(event) => void importFile(event.target.files?.[0])}
                    />
                  </div>
                </Section>
                <Section title="清空与重置" className="border-t pt-3">
                  <div className="flex flex-wrap gap-2">
                    <Button
                      size="sm"
                      variant="ghost"
                      disabled={!route?.waypoints.length}
                      onClick={async () => {
                        if (await confirmAction('清空当前草稿的全部航点？可撤销，保存前不影响航线库。')) {
                          draft.clearPoints()
                          setMoreOpen(false)
                        }
                      }}
                    >
                      清空航点
                    </Button>
                    <Button
                      size="sm"
                      variant="ghost"
                      disabled={!route?.is_default}
                      onClick={() => route && void run({ action: 'reset', rid: route.id })}
                    >
                      重置本条
                    </Button>
                    <Button size="sm" variant="ghost" onClick={() => void run({ action: 'reset', rid: null })}>
                      <RotateCcw />
                      恢复出厂
                    </Button>
                    <Button
                      size="sm"
                      variant="ghost"
                      className="text-destructive"
                      disabled={!route || route.is_default || !library.some((item) => item.id === route.id)}
                      onClick={() => route && void run({ action: 'delete', rid: route.id })}
                    >
                      删除航线
                    </Button>
                  </div>
                </Section>
              </fieldset>
            </PopoverContent>
          </Popover>
        }
        footer={
          <fieldset disabled={busy} data-route-edit-dock data-map-tool={tool} className="space-y-2 px-4 py-3">
            <div className="flex items-center gap-2">
              <Segmented
                aria-label="地图工具"
                className="min-w-0 flex-1 gap-0.5 p-0.5 [&_button]:h-7 [&_button]:px-2 [&_button]:text-xs"
                value={tool}
                onValueChange={(value) => draft.setMapTool(value as MapTool)}
                options={tools.map((item) => ({ ...item, disabled: !route || item.disabled }))}
              />
              <WaypointTools key={mid} geometry={geometry.data} disabled={busy} />
            </div>
            <div
              role="group"
              aria-label="当前航点操作"
              data-selected-waypoint={point?.id ?? ''}
              data-selected-index={selectedIndex + 1}
              className="flex min-w-0 items-center gap-1"
            >
              <span className="min-w-0 flex-1 truncate text-xs text-muted-foreground" title={point?.name}>
                {point ? (
                  <>
                    已选 <span className="font-mono text-primary">{selectedIndex + 1}</span> ·{' '}
                    {point.name || '未命名航点'}
                  </>
                ) : (
                  '未选择航点'
                )}
              </span>
              <Button
                size="icon-sm"
                variant="ghost"
                aria-label="定位选中航点"
                disabled={!point}
                onClick={() => {
                  if (point) {
                    draft.select(point.id)
                    mapController.flyTo(point.x, point.y)
                  }
                }}
              >
                <LocateFixed />
              </Button>
              <Button
                size="sm"
                variant="ghost"
                className="h-7 px-2 text-xs text-destructive"
                aria-label="删除选中航点"
                disabled={!point}
                onClick={draft.removeSelected}
              >
                <Trash2 />
                删除
              </Button>
            </div>
            <div className="flex items-center gap-3 border-t pt-2">
              <p className="min-w-0 flex-1 text-[11px] text-muted-foreground">
                {route?.waypoints.length ?? 0} 个航点 ·{' '}
                {inputProblems.length
                  ? '输入待修正'
                  : health.data?.readonly
                    ? '演示模式不写盘'
                    : draft.dirty
                      ? '未保存'
                      : '已保存'}
              </p>
              <Button
                size="sm"
                disabled={busy || !route || route.waypoints.length < 2 || !draft.dirty || inputProblems.length > 0}
                onClick={() => route && void run({ action: 'save', route })}
              >
                <Save />
                保存航线
              </Button>
            </div>
          </fieldset>
        }
      >
        {(error || visibleMessage || departureWarnings.length > 0) && (
          <div className="max-h-28 shrink-0 overflow-y-auto px-4 pb-2">
            {error && (
              <p role="alert" className="text-xs text-destructive">
                {error.message}
              </p>
            )}
            {departureWarnings.length === 1 && (
              <p role="alert" data-route-warning="departure_altitude" className="text-xs text-destructive">
                <button
                  type="button"
                  className="text-left underline-offset-2 hover:underline"
                  onClick={() => locateProblem(departureWarnings[0].pointId, 'altitude_seconds')}
                >
                  {departureWarnings[0].message}
                </button>
              </p>
            )}
            {departureWarnings.length > 1 && (
              // 多个起飞点合并成一行：逐条整句会把提示区撑出第二个滚动条（30点合成航线有10条）。
              <p role="alert" data-route-warning="departure_altitude" className="text-xs text-destructive">
                {departureWarnings.length} 个起飞点升降为 0，起飞后不爬升，请填写爬升秒数：航点
                {departureWarnings.slice(0, DEPARTURE_WARNING_LINKS).map((warning) => (
                  <button
                    key={warning.pointId}
                    type="button"
                    title={warning.message}
                    aria-label={`定位航点 ${warning.index + 1} 的升降`}
                    className="ml-1 underline underline-offset-2"
                    onClick={() => locateProblem(warning.pointId, 'altitude_seconds')}
                  >
                    {warning.index + 1}
                  </button>
                ))}
                {departureWarnings.length > DEPARTURE_WARNING_LINKS &&
                  ` 等（另 ${departureWarnings.length - DEPARTURE_WARNING_LINKS} 个）`}
              </p>
            )}
            {visibleMessage && (
              <p role="status" className="text-xs text-primary">
                {visibleMessage}
              </p>
            )}
          </div>
        )}
        <fieldset disabled={busy} className="flex min-h-0 min-w-0 flex-1 flex-col">
          <div className="flex shrink-0 items-center gap-2 px-4 pb-2">
            <Select
              aria-label="航线库"
              className="min-w-0 flex-1"
              value={route?.id ?? ''}
              onValueChange={choose}
              disabled={busy}
              options={[
                ...library.map((item) => ({ value: item.id, label: item.name || item.id })),
                ...(route && !library.some((item) => item.id === route.id)
                  ? [{ value: route.id, label: `${route.name}（草稿）` }]
                  : []),
              ]}
            />
            <Button size="sm" variant="outline" className="px-2" onClick={() => create()}>
              <Plus />
              新建
            </Button>
            <Button size="sm" variant="ghost" className="px-2" disabled={!route} onClick={() => create(true)}>
              复制
            </Button>
          </div>
          <div className="flex shrink-0 items-center justify-between border-t px-4 py-1.5">
            <RouteProblems route={route} issues={validation?.issues ?? []} locate={locateProblem} />
            <Button
              size="icon-sm"
              variant="ghost"
              className={validation && !validation.issues.length ? 'size-7 text-primary' : 'size-7'}
              aria-label="检查航线"
              title="检查几何边界与动作字段，不代表实际地形可通行"
              disabled={busy || !route || inputProblems.length > 0}
              onClick={() => void inspect()}
            >
              <ListChecks />
            </Button>
            <h2 className="text-xs text-muted-foreground">
              航点与移动方式 <span className="ml-1 font-mono">{route?.waypoints.length ?? 0}</span>
            </h2>
            <Button
              size="sm"
              variant="ghost"
              className="h-7 px-2 text-xs"
              disabled={!draft.history.length && !Object.keys(draft.numericEdits).length}
              onClick={draft.undo}
            >
              撤销
            </Button>
            <Button
              size="sm"
              variant="ghost"
              className="h-7 px-2 text-xs"
              disabled={!draft.future.length || Object.keys(draft.numericEdits).length > 0}
              onClick={draft.redo}
            >
              重做
            </Button>
          </div>
          {route ? (
            <WaypointTimeline
              route={route}
              selected={draft.selected}
              selectionRevision={draft.selectionRevision}
              select={(selected) => {
                draft.select(selected.id)
                mapController.flyTo(selected.x, selected.y)
              }}
              reorder={reorder}
              insert={(before) => draft.insertBetween(before)}
              mode={draft.setLegMode}
              properties={(selected, index) => (
                <WaypointProperties
                  point={selected}
                  index={index}
                  change={(patch, groupKey) =>
                    draft.edit((current) => {
                      const target = current.waypoints.find((item) => item.id === selected.id)
                      if (target) Object.assign(target, patch)
                    }, groupKey)
                  }
                />
              )}
            />
          ) : (
            <p className="px-4 py-6 text-sm text-muted-foreground">尚无航线，可新建或从更多操作载入。</p>
          )}
          {route?.waypoints.length === 0 && (
            <p className="shrink-0 px-4 py-3 text-xs text-muted-foreground">
              点击下方加点工具后在地图追加，或从更多地图工具输入坐标。
            </p>
          )}
        </fieldset>
      </Panel>
    </div>
  )
}
