import { useEffect, useMemo, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Check, Compass, Layers, MapPin, Navigation, RefreshCw, Save, Search, Sparkles, Zap } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { Badge } from '@/components/ui/badge'
import { Segmented } from '@/components/ui/segmented'
import { Select } from '@/components/ui/select'
import { api, type ShinyPlusPlanResponse, type ShinyPlusSegment } from '@/lib/api'
import { useShinyPlusStatus } from '@/lib/queries'
import { cn } from '@/lib/utils'
import { useUi } from '@/stores/ui'

const SEG_COLORS = [
  { fill: 'rgba(16, 185, 129, 0.22)', stroke: '#10b981', badge: 'bg-emerald-500/15 text-emerald-600 border-emerald-500/30' },
  { fill: 'rgba(14, 165, 233, 0.22)', stroke: '#0ea5e9', badge: 'bg-sky-500/15 text-sky-600 border-sky-500/30' },
  { fill: 'rgba(139, 92, 246, 0.22)', stroke: '#8b5cf6', badge: 'bg-violet-500/15 text-violet-600 border-violet-500/30' },
  { fill: 'rgba(245, 158, 11, 0.22)', stroke: '#f59e0b', badge: 'bg-amber-500/15 text-amber-600 border-amber-500/30' },
]

const MAP_LABELS: Record<string, string> = {
  sprout_valley: '新芽山谷',
  felis: '弗利斯高原',
}

export function ShinyPlusPage() {
  const qc = useQueryClient()
  const { mapId: globalMapId, setMapId: setGlobalMapId, setPage } = useUi()
  const status = useShinyPlusStatus()
  const availableMaps = status.data?.maps ?? []

  const [selectedMap, setSelectedMap] = useState<string>(() =>
    availableMaps.includes(globalMapId) ? globalMapId : (availableMaps[0] ?? 'sprout_valley'),
  )
  useEffect(() => {
    if (availableMaps.length > 0 && !availableMaps.includes(selectedMap)) {
      setSelectedMap(availableMaps[0])
    }
  }, [availableMaps, selectedMap])

  const catalog = useQuery({
    queryKey: ['shiny-plus-catalog', selectedMap],
    queryFn: () => api.shinyPlusCatalog(selectedMap),
    enabled: Boolean(selectedMap) && status.data?.available === true,
    staleTime: 60_000,
  })

  const [speciesQuery, setSpeciesQuery] = useState('')
  const [selectedSpawnIds, setSelectedSpawnIds] = useState<Set<string>>(new Set())
  const [radiusM, setRadiusM] = useState(26)
  const [maxSegDistM, setMaxSegDistM] = useState(110)
  const [maxSegments, setMaxSegments] = useState(2)
  const [combatPreset, setCombatPreset] = useState<'single_basic' | 'basic_e' | 'smart_mash'>('single_basic')
  const [rangedChar, setRangedChar] = useState<number>(1)
  const [routePrefix, setRoutePrefix] = useState('')
  const [plan, setPlan] = useState<ShinyPlusPlanResponse | null>(null)
  const [savedBanner, setSavedBanner] = useState<string>('')
  const [errorMsg, setErrorMsg] = useState<string>('')

  useEffect(() => {
    setSelectedSpawnIds(new Set())
    setPlan(null)
    setSavedBanner('')
    setErrorMsg('')
  }, [selectedMap])

  const spawns = catalog.data?.spawns ?? []
  const speciesList = catalog.data?.species ?? []
  const filteredSpecies = useMemo(() => {
    const q = speciesQuery.trim().toLowerCase()
    if (!q) return speciesList
    return speciesList.filter((s) => s.name.toLowerCase().includes(q) || s.category.toLowerCase().includes(q))
  }, [speciesList, speciesQuery])

  const bounds = catalog.data?.nav_bounds
  const viewBox = useMemo(() => {
    if (!bounds) return { x: 0, y: 0, w: 1000, h: 1000 }
    const padX = (bounds.max_x - bounds.min_x) * 0.04
    const padY = (bounds.max_y - bounds.min_y) * 0.04
    return {
      x: bounds.min_x - padX,
      y: bounds.min_y - padY,
      w: bounds.max_x - bounds.min_x + padX * 2,
      h: bounds.max_y - bounds.min_y + padY * 2,
    }
  }, [bounds])

  const toggleSpecies = (spawnIds: string[]) => {
    setSelectedSpawnIds((prev) => {
      const next = new Set(prev)
      const allSelected = spawnIds.every((id) => next.has(id))
      for (const id of spawnIds) {
        if (allSelected) next.delete(id)
        else next.add(id)
      }
      return next
    })
    setSavedBanner('')
  }

  const toggleSingleSpawn = (pid: string) => {
    setSelectedSpawnIds((prev) => {
      const next = new Set(prev)
      if (next.has(pid)) next.delete(pid)
      else next.add(pid)
      return next
    })
    setSavedBanner('')
  }

  const planMut = useMutation({
    mutationFn: (opts: { save: boolean; activate?: boolean }) =>
      api.shinyPlusPlan({
        map_id: selectedMap,
        spawn_ids: Array.from(selectedSpawnIds),
        radius_m: radiusM,
        max_seg_dist_m: maxSegDistM,
        max_segments: maxSegments,
        combat_preset: combatPreset,
        ranged_char: rangedChar,
        loop_mode: 'infinite',
        loop_value: 10,
        route_prefix: routePrefix.trim(),
        save: opts.save,
        activate: opts.activate,
      }),
    onSuccess: async (res, vars) => {
      setErrorMsg('')
      setPlan(res)
      if (vars.save && res.saved) {
        await qc.invalidateQueries({ queryKey: ['routes', selectedMap] })
        await qc.invalidateQueries({ queryKey: ['routes'] })
        const names = (res.saved_names ?? []).join('、')
        setSavedBanner(`已保存 ${res.saved_ids?.length ?? res.segment_count} 条刷闪+线路（分组：刷闪+）：${names}`)
      }
    },
    onError: (err) => {
      setErrorMsg(err instanceof Error ? err.message : '规划生成失败')
    },
  })

  if (status.isPending) {
    return <div className="grid h-full place-items-center text-sm text-muted-foreground">正在检测导航网格模型…</div>
  }

  if (!status.data?.available) {
    return (
      <div className="flex h-full flex-col items-center justify-center gap-3 p-6 text-center">
        <Zap className="size-8 text-muted-foreground/50" />
        <h2 className="text-base font-semibold">刷闪+ 暂不可用</h2>
        <p className="max-w-md text-xs leading-relaxed text-muted-foreground">
          当前环境未检测到地面导航网格模型，已自动隐藏刷闪+工作台。旧版刷闪线路不受影响，可在「线路」页面继续使用。
        </p>
        <Button variant="outline" size="sm" onClick={() => void setPage('patrol')}>返回巡航</Button>
      </div>
    )
  }

  return (
    <div className="flex h-full flex-col overflow-hidden bg-background">
      {/* 顶部栏 */}
      <header className="flex shrink-0 flex-wrap items-center justify-between gap-3 border-b px-5 py-3">
        <div className="flex items-center gap-2.5">
          <div className="grid size-8 place-items-center rounded-lg bg-primary/10 text-primary">
            <Zap className="size-4" />
          </div>
          <div>
            <div className="flex items-center gap-2">
              <h1 className="text-base font-semibold tracking-tight">刷闪+ 工作台</h1>
              <Badge className="border-warning/40 bg-warning/10 text-[11px] text-warning">实验性 · A* 导航网格</Badge>
            </div>
            <p className="text-xs text-muted-foreground">
              勾选目标奇波自动划定可走活动区、生成 A* 避障巡逻与散点自动分段；旧版刷闪线路保持独立不受影响。
            </p>
          </div>
        </div>
        <div className="flex items-center gap-2">
          <Select
            aria-label="选择地图"
            value={selectedMap}
            options={availableMaps.map((m) => ({ value: m, label: MAP_LABELS[m] ?? m }))}
            onValueChange={(v) => setSelectedMap(v)}
          />
          {catalog.data?.nav_grid_size && (
            <Badge className="font-mono text-[11px]">
              {catalog.data.nav_cell_m ?? 2}m · {catalog.data.nav_grid_size}×{catalog.data.nav_grid_size}
            </Badge>
          )}
        </div>
      </header>

      {/* 主体两栏 */}
      <div className="flex min-h-0 flex-1 overflow-hidden">
        {/* 左栏：选怪 + 参数 + 保存 */}
        <aside className="flex w-[370px] shrink-0 flex-col border-r bg-background">
          <div className="flex-1 space-y-4 overflow-y-auto p-4">
            {/* 1. 目标奇波勾选 */}
            <section className="space-y-2">
              <div className="flex items-center justify-between">
                <h2 className="flex items-center gap-1.5 text-xs font-semibold uppercase tracking-wide text-muted-foreground">
                  <Sparkles className="size-3.5 text-primary" />
                  1. 勾选目标奇波（已选 {selectedSpawnIds.size} 点）
                </h2>
                <button
                  type="button"
                  onClick={() => setSelectedSpawnIds(new Set())}
                  className="text-[11px] text-muted-foreground hover:text-foreground"
                >
                  清空
                </button>
              </div>
              <div className="relative">
                <Search className="pointer-events-none absolute top-2.5 left-2.5 size-3.5 text-muted-foreground" />
                <input
                  type="text"
                  value={speciesQuery}
                  onChange={(e) => setSpeciesQuery(e.target.value)}
                  placeholder="搜索网格覆盖范围内的奇波…"
                  className="h-8 w-full rounded-lg border bg-background pr-3 pl-8 text-xs outline-none focus:ring-2 focus:ring-ring"
                />
              </div>
              {catalog.isPending ? (
                <p className="py-4 text-center text-xs text-muted-foreground">正在加载刷新点目录…</p>
              ) : filteredSpecies.length === 0 ? (
                <p className="py-4 text-center text-xs text-muted-foreground">网格覆盖范围内暂无匹配的奇波刷新点</p>
              ) : (
                <div className="flex max-h-44 flex-wrap gap-1.5 overflow-y-auto rounded-lg border bg-muted/20 p-2">
                  {filteredSpecies.map((sp) => {
                    const hitCount = sp.spawn_ids.filter((id) => selectedSpawnIds.has(id)).length
                    const allOn = hitCount === sp.count && sp.count > 0
                    const partial = hitCount > 0 && !allOn
                    return (
                      <button
                        key={sp.name}
                        type="button"
                        onClick={() => toggleSpecies(sp.spawn_ids)}
                        className={cn(
                          'inline-flex items-center gap-1 rounded-full border px-2.5 py-1 text-xs transition-colors',
                          allOn
                            ? 'border-primary bg-primary text-primary-foreground'
                            : partial
                              ? 'border-primary/60 bg-primary/15 text-primary'
                              : 'border-border bg-card text-foreground hover:bg-accent',
                        )}
                      >
                        {allOn && <Check className="size-3" />}
                        <span>{sp.name}</span>
                        <span className={cn('font-mono text-[10px]', allOn ? 'text-primary-foreground/80' : 'text-muted-foreground')}>
                          {hitCount > 0 ? `${hitCount}/${sp.count}` : sp.count}
                        </span>
                      </button>
                    )
                  })}
                </div>
              )}
              <p className="text-[11px] text-muted-foreground">
                提示：也可直接点击右侧地图上的任意刷新点圆点进行单点增减。
              </p>
            </section>

            {/* 2. 活动区与自动分段 */}
            <section className="space-y-3 border-t pt-3">
              <h2 className="flex items-center gap-1.5 text-xs font-semibold uppercase tracking-wide text-muted-foreground">
                <Layers className="size-3.5 text-primary" />
                2. 活动区与自动分段
              </h2>
              <div className="space-y-1">
                <div className="flex items-center justify-between text-xs">
                  <span>单点可走活动半径</span>
                  <span className="font-mono font-medium">{radiusM} m</span>
                </div>
                <input
                  type="range"
                  min={12}
                  max={50}
                  step={2}
                  value={radiusM}
                  onChange={(e) => setRadiusM(Number(e.target.value))}
                  className="w-full accent-primary"
                />
              </div>
              <div className="space-y-1">
                <div className="flex items-center justify-between text-xs">
                  <span>散点自动拆分距离（A* 地面路程）</span>
                  <span className="font-mono font-medium">{maxSegDistM} m</span>
                </div>
                <input
                  type="range"
                  min={50}
                  max={260}
                  step={10}
                  value={maxSegDistM}
                  onChange={(e) => setMaxSegDistM(Number(e.target.value))}
                  className="w-full accent-primary"
                />
              </div>
              <div className="flex items-center justify-between gap-2">
                <span className="text-xs">最大分段数</span>
                <Segmented
                  aria-label="最大分段数"
                  value={String(maxSegments)}
                  options={[
                    { value: '1', label: '1段' },
                    { value: '2', label: '2段' },
                    { value: '3', label: '3段' },
                    { value: '4', label: '4段' },
                  ]}
                  onValueChange={(v) => setMaxSegments(Number(v))}
                />
              </div>
            </section>

            {/* 3. 战斗与拉怪预设 */}
            <section className="space-y-3 border-t pt-3">
              <h2 className="flex items-center gap-1.5 text-xs font-semibold uppercase tracking-wide text-muted-foreground">
                <Navigation className="size-3.5 text-primary" />
                3. 打轴与线路名称
              </h2>
              <Segmented
                aria-label="打轴预设"
                className="w-full"
                value={combatPreset}
                options={[
                  { value: 'single_basic', label: '单人纯平A' },
                  { value: 'basic_e', label: 'E + 平A' },
                  { value: 'smart_mash', label: '智能连招' },
                ]}
                onValueChange={(v) => setCombatPreset(v as 'single_basic' | 'basic_e' | 'smart_mash')}
              />
              <div className="flex items-center justify-between gap-2">
                <span className="text-xs">主输出 / 远程拉怪角色</span>
                <Segmented
                  aria-label="角色位"
                  value={String(rangedChar)}
                  options={[
                    { value: '1', label: '1号位' },
                    { value: '2', label: '2号位' },
                    { value: '3', label: '3号位' },
                  ]}
                  onValueChange={(v) => setRangedChar(Number(v))}
                />
              </div>
              <input
                type="text"
                value={routePrefix}
                onChange={(e) => setRoutePrefix(e.target.value)}
                placeholder="线路名前缀（留空则按奇波名自动命名）"
                className="h-8 w-full rounded-lg border bg-background px-2.5 text-xs outline-none focus:ring-2 focus:ring-ring"
              />
            </section>

            {errorMsg && (
              <p role="alert" className="rounded-lg border border-destructive/40 bg-destructive/10 px-3 py-2 text-xs text-destructive">
                {errorMsg}
              </p>
            )}
            {savedBanner && (
              <div className="space-y-2 rounded-lg border border-emerald-500/40 bg-emerald-500/10 px-3 py-2 text-xs text-emerald-700 dark:text-emerald-300">
                <p>{savedBanner}</p>
                <div className="flex gap-2">
                  <Button
                    size="sm"
                    variant="outline"
                    className="h-7 text-xs"
                    onClick={async () => {
                      await setGlobalMapId(selectedMap)
                      await setPage('patrol')
                    }}
                  >
                    <Compass className="mr-1 size-3.5" />
                    前往巡航运行
                  </Button>
                </div>
              </div>
            )}
          </div>

          {/* 底部操作按钮 */}
          <div className="flex shrink-0 gap-2 border-t p-3">
            <Button
              variant="outline"
              className="flex-1 gap-1.5"
              disabled={selectedSpawnIds.size === 0 || planMut.isPending}
              onClick={() => planMut.mutate({ save: false })}
            >
              <RefreshCw className={cn('size-3.5', planMut.isPending && 'animate-spin')} />
              生成规划
            </Button>
            <Button
              className="flex-1 gap-1.5"
              disabled={selectedSpawnIds.size === 0 || planMut.isPending}
              onClick={() => planMut.mutate({ save: true, activate: true })}
            >
              <Save className="size-3.5" />
              保存为刷闪+线路
            </Button>
          </div>
        </aside>

        {/* 右栏：导航网格 2D 画布 + 分段卡片 */}
        <main className="flex min-w-0 flex-1 flex-col overflow-hidden bg-muted/20">
          <div className="relative flex-1 overflow-hidden p-3">
            {bounds ? (
              <svg
                viewBox={`${viewBox.x} ${viewBox.y} ${viewBox.w} ${viewBox.h}`}
                className="h-full w-full rounded-xl border bg-slate-950/90 shadow-inner"
                preserveAspectRatio="xMidYMid meet"
              >
                {/* 地面导航网格预览掩膜（绿=可走，红=建筑/悬崖障碍，蓝=水域） */}
                {catalog.data?.nav_mask_png && (
                  <image
                    href={catalog.data.nav_mask_png}
                    x={bounds.min_x}
                    y={bounds.min_y}
                    width={bounds.max_x - bounds.min_x}
                    height={bounds.max_y - bounds.min_y}
                    preserveAspectRatio="none"
                    style={{ imageRendering: 'pixelated' }}
                  />
                )}

                {/* 导航网格边界框 */}
                <rect
                  x={bounds.min_x}
                  y={bounds.min_y}
                  width={bounds.max_x - bounds.min_x}
                  height={bounds.max_y - bounds.min_y}
                  fill="none"
                  stroke="rgba(148,163,184,0.35)"
                  strokeWidth={Math.max(2, viewBox.w * 0.002)}
                  strokeDasharray={`${viewBox.w * 0.01} ${viewBox.w * 0.008}`}
                />

                {/* 规划生成的各段活动区多边形 + A* 巡逻路径 */}
                {plan?.segments.map((seg: ShinyPlusSegment, idx: number) => {
                  const style = SEG_COLORS[idx % SEG_COLORS.length]
                  const polyPoints = seg.activity_polygon.map(([x, y]) => `${x},${y}`).join(' ')
                  const pathPoints = seg.astar_path.map(([x, y]) => `${x},${y}`).join(' ')
                  return (
                    <g key={seg.index}>
                      {seg.activity_polygon.length >= 3 && (
                        <polygon
                          points={polyPoints}
                          fill={style.fill}
                          stroke={style.stroke}
                          strokeWidth={Math.max(2.5, viewBox.w * 0.003)}
                          strokeDasharray={`${viewBox.w * 0.01} ${viewBox.w * 0.006}`}
                        />
                      )}
                      {seg.astar_path.length >= 2 && (
                        <polyline
                          points={pathPoints}
                          fill="none"
                          stroke={style.stroke}
                          strokeWidth={Math.max(3, viewBox.w * 0.0035)}
                          strokeLinecap="round"
                          strokeLinejoin="round"
                        />
                      )}
                    </g>
                  )
                })}

                {/* 传送点 */}
                {(catalog.data?.teleports ?? [])
                  .filter((tp) => tp.in_nav)
                  .map((tp) => {
                    const r = Math.max(6, viewBox.w * 0.007)
                    return (
                      <g key={`${tp.name}-${tp.x}-${tp.y}`}>
                        <polygon
                          points={`${tp.x},${tp.y - r} ${tp.x + r},${tp.y} ${tp.x},${tp.y + r} ${tp.x - r},${tp.y}`}
                          fill="#22d3ee"
                          stroke="#083344"
                          strokeWidth={Math.max(1.5, viewBox.w * 0.002)}
                        >
                          <title>传送点：{tp.name}</title>
                        </polygon>
                      </g>
                    )
                  })}

                {/* 刷新点（可点击单选） */}
                {spawns.map((sp) => {
                  const isSel = selectedSpawnIds.has(sp.point_id)
                  const r = isSel ? Math.max(7, viewBox.w * 0.0075) : Math.max(4.5, viewBox.w * 0.0048)
                  return (
                    <circle
                      key={sp.point_id}
                      cx={sp.nav_x}
                      cy={sp.nav_y}
                      r={r}
                      fill={isSel ? '#fbbf24' : 'rgba(226,232,240,0.45)'}
                      stroke={isSel ? '#78350f' : 'rgba(15,23,42,0.7)'}
                      strokeWidth={Math.max(1.5, viewBox.w * 0.0018)}
                      className="cursor-pointer transition-opacity hover:opacity-100"
                      onClick={() => toggleSingleSpawn(sp.point_id)}
                    >
                      <title>{`${sp.name} (${sp.nav_x}, ${sp.nav_y}) - 点击切换选中`}</title>
                    </circle>
                  )
                })}
              </svg>
            ) : (
              <div className="grid h-full place-items-center rounded-xl border text-xs text-muted-foreground">
                正在加载导航网格视图…
              </div>
            )}

            {/* 图例浮层 */}
            <div className="pointer-events-none absolute top-5 right-5 flex flex-wrap items-center gap-3 rounded-lg border border-white/10 bg-slate-950/75 px-3 py-1.5 text-[11px] text-slate-200 backdrop-blur-xs">
              <span className="flex items-center gap-1"><span className="size-2.5 rounded-xs bg-emerald-400/70" />可走地面</span>
              <span className="flex items-center gap-1"><span className="size-2.5 rounded-xs bg-red-500/80" />建筑/悬崖障碍</span>
              <span className="flex items-center gap-1"><span className="size-2.5 rounded-xs bg-sky-400/80" />水域</span>
              <span className="flex items-center gap-1"><span className="size-2.5 rounded-full bg-amber-400" />已选刷新点</span>
              <span className="flex items-center gap-1"><span className="size-2.5 rotate-45 bg-cyan-400" />传送点</span>
            </div>
          </div>

          {/* 底部规划分段摘要栏 */}
          <div className="shrink-0 border-t bg-background px-4 py-3">
            {!plan ? (
              <p className="text-xs text-muted-foreground">
                在左侧勾选目标奇波或点击画布上的刷新点，点击「生成规划」即可预览 A* 活动区与自动分段结果。
              </p>
            ) : (
              <div className="flex flex-wrap gap-2.5">
                {plan.segments.map((seg, idx) => {
                  const style = SEG_COLORS[idx % SEG_COLORS.length]
                  return (
                    <div key={seg.index} className="min-w-[230px] flex-1 rounded-xl border bg-card p-2.5 text-xs">
                      <div className="flex items-center justify-between gap-2">
                        <span className="truncate font-medium">{seg.name}</span>
                        <Badge className={cn('shrink-0 text-[10px]', style.badge)}>
                          段 {seg.index}/{plan.segment_count}
                        </Badge>
                      </div>
                      <div className="mt-1.5 flex flex-wrap gap-x-3 gap-y-1 text-[11px] text-muted-foreground">
                        <span>点位：{seg.spawn_count} 个</span>
                        <span>可走区：{Math.round(seg.walkable_area_m2)} m²</span>
                        <span>A* 巡逻：{seg.path_length_m} m</span>
                      </div>
                      {seg.teleport && (
                        <div className="mt-1 flex items-center gap-1 text-[11px] text-muted-foreground">
                          <MapPin className="size-3 text-cyan-500" />
                          <span>起点 TP：{seg.teleport.name}{seg.teleport.in_nav ? '' : '（网格外最近）'}</span>
                        </div>
                      )}
                    </div>
                  )
                })}
              </div>
            )}
          </div>
        </main>
      </div>
    </div>
  )
}
