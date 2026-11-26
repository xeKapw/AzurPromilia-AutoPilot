import { LAYER_GROUPS, PAGE_TITLES } from '@/lib/layer-profiles'
import { Layers, LocateFixed, Maximize, Minus, Plus } from 'lucide-react'
import { useEffect, useRef, useState } from 'react'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Popover, PopoverContent, PopoverTrigger } from '@/components/ui/popover'
import { Select } from '@/components/ui/select'
import { Switch } from '@/components/ui/switch'
import { Segmented } from '@/components/ui/segmented'
import { Tip } from '@/components/ui/tooltip'
import {
  useMapPending,
  useConfigItem,
  useConfigPending,
  useConfigSet,
  useHealth,
  useLayerDefs,
  useMaps,
  useManualObservation,
  useUiPreferences,
  useUiPreferencesSet,
} from '@/lib/queries'
import { useUi } from '@/stores/ui'
import { useEngine } from '@/stores/engine'
import { confirmAllRouteLeave } from '@/stores/routeDraft'
import { isTaskActive } from '@/lib/patrol-state'
import { mapController } from './controller'
import { glass, pill } from './overlay-style'
import { MapSearch } from './MapSearch'
import { MapLegend } from './MapLegend'
import { Input } from '@/components/ui/input'
import { Checkbox } from '@/components/ui/checkbox'
import { useGeometry } from '@/lib/queries'
import { SpeciesPortrait } from './portraits'

/* 地图四角的浮动控件（DESIGN.md §4）：
 *   左上 地图切换 + 演示模式徽标   右上 图层
 *   左下 光标坐标                 右下 缩放 / 适应全图 */

export { glass, pill } from './overlay-style'

export function MapOverlay() {
  return (
    <div className="pointer-events-none absolute inset-0 z-[500] [&>*]:pointer-events-auto">
      <div data-map-name-occluder className="absolute top-3 left-3 flex items-center gap-2">
        <MapSwitcher />
        <ReadonlyBadge />
        <MapSearch />
      </div>
      <div data-map-name-occluder className="absolute top-3 right-3">
        <LayersButton />
      </div>
      <CursorReadout />
      <div
        data-map-name-occluder
        className={`absolute right-3 bottom-3 flex flex-col p-1 ${pill} [&_button]:rounded-full`}
      >
        <Tip content="放大" side="left">
          <Button variant="ghost" size="icon-sm" aria-label="放大" onClick={() => mapController.zoom(1)}>
            <Plus />
          </Button>
        </Tip>
        <Tip content="缩小" side="left">
          <Button variant="ghost" size="icon-sm" aria-label="缩小" onClick={() => mapController.zoom(-1)}>
            <Minus />
          </Button>
        </Tip>
        <div className="mx-1.5 my-0.5 h-px bg-border" />
        <Tip content="适应全图" side="left">
          <Button variant="ghost" size="icon-sm" aria-label="适应全图" onClick={() => mapController.fitWorld()}>
            <Maximize />
          </Button>
        </Tip>
        <FollowButton />
      </div>
    </div>
  )
}

/** 游戏坐标显示是稳定偏好；关闭时释放后台观察，地图光标读数不受影响。 */
export function CoordinatesPreference() {
  const query = useUiPreferences(), write = useUiPreferencesSet(), health = useHealth()
  const mid = useUi(s => s.mapId)
  const manual = useManualObservation(mid)
  const checked = useUi(s => s.persistentCoordinates)
  const active = useEngine(s => isTaskActive(s.snapshot) || s.snapshot.recording_active === true)
  const connected = useEngine(s => s.connected)
  const disabled = active || write.isPending || !connected || !health.data || !query.data
  return <footer className="flex min-h-8 shrink-0 items-center gap-3 border-t bg-chrome px-4 py-1 text-[11px] text-muted-foreground">
    <label className="flex shrink-0 cursor-pointer items-center gap-2 font-medium text-foreground/90"><Checkbox aria-label="常驻坐标" checked={checked} disabled={disabled} onCheckedChange={value => write.mutate({ persistent_coordinates: value === true })} />常驻坐标</label>
    <span className="h-3 w-px shrink-0 bg-border" aria-hidden />
    <span role="status" aria-label="常驻坐标状态" className="flex min-w-0 items-center gap-1.5 truncate">
      <span aria-hidden className={checked ? (manual.current ? 'size-1.5 shrink-0 rounded-full bg-primary' : 'size-1.5 shrink-0 animate-pulse rounded-full bg-warning') : 'size-1.5 shrink-0 rounded-full bg-muted-foreground/35'} />
      <span className={checked && manual.current ? 'font-mono font-medium text-foreground tabular-nums' : 'truncate'}>
        {checked ? manual.current ? `X ${manual.current.x.toFixed(1)} · Y ${manual.current.y.toFixed(1)}${manual.current.heading === null ? ' · 朝向未确认' : ''}` : manual.stage : '开启后在游戏和地图中显示实测位置'}{query.data?.readonly ? ' · 仅本次会话' : ''}
      </span>
    </span>
    {(write.error || query.error) && <span role="alert" className="truncate text-destructive">{write.error?.message ?? query.error?.message}</span>}
  </footer>
}

/** 巡航跟随开关：开启后地图视图中心自动追着玩家走；拖动地图会临时关闭。 */
function FollowButton() {
  const follow = useUi((s) => s.followPlayer)
  const setFollow = useUi((s) => s.setFollowPlayer)
  const active = useEngine((state) => isTaskActive(state.snapshot))
  return (
    <Tip content={follow ? '跟随玩家：开（拖动地图可暂停）' : '跟随玩家：关'} side="left">
      <Button
        variant="ghost"
        size="icon-sm"
        aria-label="跟随玩家"
        aria-pressed={follow}
        className={follow && active ? 'text-primary' : undefined}
        onClick={() => setFollow(!follow)}
      >
        <LocateFixed />
      </Button>
    </Tip>
  )
}

function MapSwitcher() {
  const { mapId } = useUi()
  const maps = useMaps()
  const active = useEngine(state => isTaskActive(state.snapshot) || state.snapshot.recording_active === true)
  const taskMap = useConfigItem('地图')
  const write = useConfigSet()
  const pending = useConfigPending()
  const mapPending = useMapPending()
  const preferences = useUiPreferencesSet()
  const health = useHealth()
  const select = async (mid: string) => {
    if (active || useEngine.getState().snapshot.recording_active) return
    const map = maps.data?.find(item => item.id === mid)
    if (!map || !(await confirmAllRouteLeave(false))) return
    useUi.setState({ mapTouched: true })
    try {
      await write.mutateAsync({ key: '地图', value: map.name })
      if (health.data) await preferences.mutateAsync({ last_map_id: mid })
    } catch { /* 错误在地图切换控件下显示。 */ }
  }
  const mapOrder = ['sprout_valley', 'felis']
  const sortedMaps = [...(maps.data ?? [])].sort((a, b) => {
    const ai = mapOrder.indexOf(a.id)
    const bi = mapOrder.indexOf(b.id)
    if (ai !== -1 || bi !== -1) return (ai === -1 ? 99 : ai) - (bi === -1 ? 99 : bi)
    return a.name.localeCompare(b.name, 'zh-CN')
  })
  return (
    <div className={`p-0.5 ${glass}`}>
      <Select
        aria-label="地图"
        className="h-9 w-40 rounded-xl border-0 bg-transparent font-medium"
        value={mapId}
        disabled={active || pending || mapPending || preferences.isPending}
        onValueChange={select}
        options={sortedMaps.map((m) => ({ value: m.id, label: m.name }))}
      />
      {!active &&
        taskMap &&
        taskMap.value !== mapId &&
        taskMap.value !== maps.data?.find((map) => map.id === mapId)?.name && (
          <Button
            size="sm"
            variant="ghost"
            className="h-7 w-full text-xs"
            disabled={active || pending || mapPending || preferences.isPending}
            onClick={() => select(mapId)}
          >
            设为执行地图
          </Button>
        )}
      {active && (
        <p className="px-2 pb-1 text-[10px] text-muted-foreground">
          执行：{String(taskMap?.value ?? '未知')} · 停止后可切图
        </p>
      )}
      {(write.error || preferences.error) && (
        <p role="alert" className="max-w-60 px-2 pb-1 text-xs text-destructive">
          切换失败：{write.error?.message ?? preferences.error?.message}
        </p>
      )}
    </div>
  )
}

function ReadonlyBadge() {
  const health = useHealth()
  if (!health.data || (!health.data.readonly && !health.data.simulate)) return null
  return (
    <Tip
      content={
        health.data.simulate
          ? health.data.readonly
            ? '替身引擎不发送游戏输入；任务配置只在本次会话生效，航线写入被禁用。'
            : '替身引擎不发送游戏输入；当前允许写入所配置的数据目录。'
          : '只读会话：写操作被禁用。'
      }
    >
      <Badge tone="warning" className="h-8 border border-warning/25 bg-card/90 px-3 backdrop-blur-md">
        {health.data.simulate ? (health.data.readonly ? '演示模式 · 不写盘' : '替身演示 · 可写') : '只读会话'}
      </Badge>
    </Tip>
  )
}

/** 图层由 MapView 统一实现与开关。 */
function LayersButton() {
  const defs = useLayerDefs()
  const [section, setSection] = useState('layers')
  const { layers, setLayer, layerProfilePage, resetPageLayers } = useUi()
  const rainbow = defs.data?.rainbow ?? []
  const locked = (key: string) => layerProfilePage === 'routes' && key === 'planned'
  const label = (key: string, fallback: string) =>
    key === 'planned'
      ? { patrol: '巡航航线', discoveries: '航线参考', routes: '当前编辑航线', history: '报告计划' }[layerProfilePage]
      : fallback.split(' · ')[0]
  const on = (defs.data?.layers ?? []).filter((l) => locked(l.key) || (layers[l.key] ?? l.default)).length
  return (
    <Popover>
      <PopoverTrigger asChild>
        <Button variant="ghost" className={`h-10 gap-2 pr-2.5 pl-4 ${pill}`}>
          <Layers /> 图层
          <span className="min-w-6 rounded-full bg-muted px-1.5 py-0.5 text-[11px] text-muted-foreground tabular-nums">
            {on}
          </span>
        </Button>
      </PopoverTrigger>
      <PopoverContent
        aria-label="地图图层与图例"
        className="flex max-h-[75vh] w-[340px] flex-col overflow-hidden p-1.5"
      >
        <Segmented
          aria-label="地图浮层内容"
          className="shrink-0"
          value={section}
          onValueChange={setSection}
          options={[
            { value: 'layers', label: '图层开关' },
            { value: 'legend', label: '图例与坐标' },
          ]}
        />
        {section === 'legend' ? (
          <div className="min-h-0 overflow-y-auto">
            <MapLegend
              colors={Object.fromEntries((defs.data?.layers ?? []).map((layer) => [layer.key, layer.color]))}
              rainbow={rainbow}
            />
          </div>
        ) : (
          <>
            <div className="flex items-center justify-between px-2.5 pt-3 pb-2 text-xs text-muted-foreground">
              <span>{PAGE_TITLES[layerProfilePage]}页图层 · 独立记忆</span>
              <Button variant="ghost" size="sm" className="h-6 text-[11px]" onClick={resetPageLayers}>
                恢复本页
              </Button>
            </div>
            <div className="min-h-0 overflow-y-auto">
              {LAYER_GROUPS[layerProfilePage].map((group) => (
                <section key={group.title} className="border-t first:border-t-0">
                  <h3 className="px-2.5 pt-3 pb-1 text-[11px] font-medium text-muted-foreground">{group.title}</h3>
                  {group.keys
                    .map((key) => defs.data?.layers.find((layer) => layer.key === key))
                    .filter((layer) => layer !== undefined)
                    .map((l) => (
                      <label
                        key={l.key}
                        data-layer-key={l.key}
                        title={locked(l.key) ? '当前编辑航线保持可见；其他航线参考可单独开关。' : undefined}
                        className="flex cursor-pointer items-center gap-3 rounded-lg px-2.5 py-2 hover:bg-muted"
                      >
                        <span
                          className="h-2.5 w-4 shrink-0 rounded-sm"
                          style={{
                            background:
                              l.swatch === 'rainbow' ? `linear-gradient(90deg, ${rainbow.join(',')})` : l.color,
                          }}
                        />
                        <span className="min-w-0 flex-1 text-[13px] leading-snug">{label(l.key, l.label)}</span>
                        <Switch
                          aria-label={label(l.key, l.label)}
                          disabled={locked(l.key)}
                          checked={locked(l.key) || (layers[l.key] ?? l.default)}
                          onCheckedChange={(v) => setLayer(l.key, v)}
                        />
                      </label>
                    ))}
                </section>
              ))}
              <SpeciesFilters />
            </div>
            <p className="shrink-0 px-2.5 py-2 text-[11px] text-muted-foreground">
              网格为世界单位，不是米；原点只是参考。图例与业务含义见上方分段。
            </p>
          </>
        )}
      </PopoverContent>
    </Popover>
  )
}

function SpeciesFilters() {
  const mid = useUi((state) => state.mapId)
  const selected = useUi((state) => state.portraitSpecies[mid]) ?? []
  const setSelected = useUi((state) => state.setPortraitSpecies)
  const geometry = useGeometry(mid)
  const [query, setQuery] = useState('')
  const species = geometry.data?.habitat_catalog?.species ?? []
  const trimmed = query.trim().toLocaleLowerCase()
  const matches = trimmed
    ? species.filter((item) => `${item.name} ${item.species_id} ${item.iconography_num ?? ''}`.toLocaleLowerCase().includes(trimmed))
    : species
  const selectedSet = new Set(selected)
  const allMatchedSelected = matches.length > 0 && matches.every((item) => selectedSet.has(item.species_id))
  const selectAllMatches = () => {
    const merged = new Set(selected)
    for (const item of matches) merged.add(item.species_id)
    setSelected(mid, [...merged])
  }
  return (
    <section className="border-t px-2.5 py-3">
      <div className="flex items-center justify-between gap-1">
        <h3 className="text-xs font-medium">奇波头像筛选</h3>
        <div className="flex items-center gap-0.5">
          <Button variant="ghost" size="sm" className="h-6 px-2 text-[11px]" disabled={!matches.length || allMatchedSelected} onClick={selectAllMatches}>
            {trimmed ? '全选匹配' : '全选'}
          </Button>
          <Button variant="ghost" size="sm" className="h-6 px-2 text-[11px]" disabled={!selected.length} onClick={() => setSelected(mid, [])}>
            恢复圆点
          </Button>
        </div>
      </div>
      <p className="my-2 text-[11px] leading-relaxed text-muted-foreground">默认圆点；勾选后对应栖息地换为奇波头像，支持全选或按名称、编号筛选。</p>
      <Input aria-label="搜索奇波物种" placeholder="名称、图鉴编号或物种ID" value={query} onChange={(event) => setQuery(event.target.value)} />
      <p className="mt-2 text-[11px] text-muted-foreground tabular-nums">已选 {selected.length}/{species.length} 种{trimmed ? ` · 匹配 ${matches.length} 种` : ''}</p>
      <div className="mt-1.5 max-h-64 space-y-0.5 overflow-y-auto pr-0.5">
        {matches.map((item) => <label key={item.species_id} className="flex cursor-pointer items-center gap-2 rounded-lg px-1.5 py-1 hover:bg-muted">
          <Checkbox aria-label={`显示${item.name}头像`} checked={selectedSet.has(item.species_id)} onCheckedChange={(checked) => setSelected(mid, checked ? [...selected, item.species_id] : selected.filter((id) => id !== item.species_id))} />
          <SpeciesPortrait icon={item.portrait_key} name={item.name} className="size-6 shrink-0" />
          <span className="min-w-0 flex-1 truncate text-xs">{item.name}</span><span className="shrink-0 font-mono text-[10px] text-muted-foreground tabular-nums">{item.iconography_num ? `No.${item.iconography_num}` : ''}</span>
        </label>)}
        {!species.length && <p className="py-2 text-xs text-muted-foreground">当前数据目录未安装物种详情，保留原圆点。</p>}
      </div>
    </section>
  )
}

function CursorReadout() {
  const ref = useRef<HTMLSpanElement>(null)
  useEffect(
    () =>
      mapController.onCursor((c) => {
        if (ref.current) ref.current.textContent = c ? `${c.x.toFixed(0)}, ${c.y.toFixed(0)}` : '—'
      }),
    [],
  )
  return (
    <div data-map-name-occluder className={`absolute bottom-3 left-3 flex h-9 items-center gap-2 px-4 text-xs ${pill}`}>
      <span className="text-muted-foreground">坐标</span>
      <span ref={ref} className="min-w-20 font-mono tabular-nums">
        —
      </span>
    </div>
  )
}
