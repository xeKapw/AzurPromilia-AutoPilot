import L from 'leaflet'
import { useEffect, useMemo, useRef } from 'react'
import { api } from '@/lib/api'
import { Button } from '@/components/ui/button'
import {
  useConfigSchema,
  useEggs,
  useGeometry,
  useLayerDefs,
  useMaps,
  useSightings,
  useTiles,
  useViewer,
} from '@/lib/queries'
import type { MapGeometry, MapPointDetails, PlannedWaypoint, TilesMeta, WorldPoint } from '@/lib/types'
import { useUi } from '@/stores/ui'
import { useRouteDraft } from '@/stores/routeDraft'
import { useEngine } from '@/stores/engine'
import {
  headingRotation,
  isFresh,
  located,
  plannedRouteIds,
  playerPose,
  trajectorySegments,
  routeLegs,
  nearestRouteSegment,
  tpDiagnostics,
  motionDiagnostics,
} from './data'
import { mapController, motionOptions } from './controller'
import { makeWorldCrs, toLatLng, worldBounds } from './crs'
import { CoverageLayer } from './CoverageLayer'
import { LifecycleCanvas } from './LifecycleCanvas'
import { CoordinateGuideLayer } from './CoordinateGuideLayer'
import { NameLabelLayer } from './NameLabelLayer'
import { landmarkSymbol, bindLandmarkKeys } from './landmarks'
import { displaySpawns, habitatForSpawn, selectedPortrait } from './habitat-species'
import { portraitSource } from './portraits'
import type { CoverageSpec } from './coverage-mask'
import { useRefreshCycle } from '@/lib/useRefreshCycle'

/* 2D 全景视口。Leaflet 以命令式方式管理，React 只负责把数据灌进各图层。
 * 渲染器统一用 Canvas（preferCanvas），上千个点位也能保持流畅拖拽缩放。
 * 所有图层均由独立 LayerGroup 管理，开关不重建地图。 */

// 所有图层共用安全文本与编辑命中规则，避免静态目录闭包依赖每次任务刷新。
const tooltip = (text: string) => {
  const element = document.createElement('span')
  element.textContent = text
  return element
}
const inspectPoint = (point: MapPointDetails) => {
  const state = useRouteDraft.getState()
  if (useUi.getState().page === 'routes' && state.mapEditing && (state.adding || state.inserting)) return
  useUi.getState().selectMapPoint(point)
}

export function MapView() {
  const mapId = useUi((s) => s.mapId)
  const maps = useMaps()
  const tiles = useTiles(mapId)
  const geometry = useGeometry(mapId)
  const setMapId = useUi((s) => s.setMapId)
  useEffect(() => {
    if (maps.isSuccess && maps.data?.length && !maps.data.some((m) => m.id === mapId)) setMapId(maps.data[0].id)
  }, [maps.data, maps.isSuccess, mapId, setMapId])
  if (maps.error)
    return (
      <div role="alert" className="grid h-full place-items-center p-8 text-sm">
        <div className="max-w-md text-center">
          <p className="text-destructive">地图列表读取失败：{maps.error.message}</p>
          <Button variant="outline" size="sm" className="mt-3" onClick={() => void maps.refetch()}>
            重试地图列表
          </Button>
        </div>
      </div>
    )
  if (maps.data?.length === 0)
    return (
      <div className="grid h-full place-items-center p-10 text-center text-sm text-muted-foreground">
        <div>
          <p className="mb-3 font-medium text-foreground">尚未导入地图</p>
          <p>首次使用请先下载至少一张地图，完成后重启软件。</p>
          <p className="mt-2 text-xs">通用模板、图标和 OCR 已随包提供，无需另行下载。</p>
          <Button variant="outline" className="mt-4" onClick={async () => {
            await useUi.getState().setPage('settings')
            if (useUi.getState().page === 'settings') useUi.getState().setSettingsSection('resources')
          }}>下载地图</Button>
          <p className="mt-3 text-xs">已有本地地图也可通过左上角“地图”管理入口导入。</p>
        </div>
      </div>
    )
  if (tiles.error || geometry.error)
    return (
      <div role="alert" className="grid h-full place-items-center p-8 text-sm text-destructive">
        地图加载失败：{tiles.error?.message ?? geometry.error?.message}。可在地图管理中重新扫描。
      </div>
    )
  if (!tiles.data || !geometry.data) {
    return <div className="grid h-full place-items-center text-sm text-muted-foreground">加载地图…</div>
  }
  // CRS 不能热替换：换地图时用 key 重建整个 Leaflet 实例
  return <LeafletMap key={`${mapId}:${geometry.data.revision ?? ''}`} tiles={tiles.data} geometry={geometry.data} />
}

function LeafletMap({ tiles, geometry }: { tiles: TilesMeta; geometry: MapGeometry }) {
  const el = useRef<HTMLDivElement>(null)
  const mapRef = useRef<L.Map | null>(null)
  const coverageRef = useRef<CoverageLayer | null>(null)
  const guideRef = useRef<CoordinateGuideLayer | null>(null)
  const groups = useRef<Record<string, L.LayerGroup>>({})
  const followZoomSet = useRef(false)
  const wasRunning = useRef(false)
  const [W, H] = geometry.world_size
  const tile = tiles.tile ?? 512

  // ── 创建 / 销毁 ──
  useEffect(() => {
    if (!el.current) return
    const bounds = worldBounds(W, H)
    const map = L.map(el.current, {
      crs: makeWorldCrs(W, H, tile),
      preferCanvas: true,
      renderer: new LifecycleCanvas(),
      zoomControl: false,
      attributionControl: false,
      zoomSnap: 0.25,
      zoomDelta: 0.5,
      wheelPxPerZoomLevel: 90,
      minZoom: -1,
      maxZoom: 6,
      maxBounds: bounds.pad(0.25),
      maxBoundsViscosity: 0.8,
    })
    const basePane = map.createPane('baseImagePane')
    basePane.style.zIndex = '210'
    basePane.style.pointerEvents = 'none'
    if (tiles.available) {
      // 接缝由 leaflet.css 的 mix-blend-mode: plus-lighter 处理；不要再把瓦片放大 1px，
      // 重叠部分会被 plus-lighter 叠加成亮线
      L.tileLayer(api.tileUrl(geometry.id, geometry.revision), {
        tileSize: tile,
        minNativeZoom: tiles.min_z,
        maxNativeZoom: tiles.max_z,
        bounds,
        noWrap: true,
        keepBuffer: 4,
        updateWhenZooming: false,
      }).addTo(map)
    } else if (geometry.image_available !== false) {
      L.imageOverlay(api.imageUrl(geometry.id, 2048, geometry.revision), bounds, { pane: 'baseImagePane' }).addTo(map)
    }
    guideRef.current = new CoordinateGuideLayer([W, H]).addTo(map)
    coverageRef.current = new CoverageLayer().addTo(map)
    for (const key of [
      'diagnostics',
      'bounds',
      'target',
      'planned',
      'coverage',
      'otherRoutes',
      'estCoverage',
      'estimated',
      'spawns',
      'visited',
      'tp',
      'names',
      'sightings',
      'eggs',
      'eggCatalog',
      'player',
      'edit',
      'routeIssues',
    ])
      groups.current[key] = (key === 'names' ? new NameLabelLayer([]) : L.layerGroup()).addTo(map)
    map.setView([0, 0], 0) // 先给个视图，真正的 fitBounds 等容器有尺寸后再做
    mapRef.current = map

    map.on('mousemove', (e: L.LeafletMouseEvent) => mapController.emitCursor({ x: e.latlng.lng, y: e.latlng.lat }))
    map.on('mouseout', () => mapController.emitCursor(null))
    // 用户手动拖动地图 = 想自己看别处 → 自动关闭"跟随玩家"。
    // dragstart 只由指针拖动触发，跟随用的 setView/panTo 不会触发。
    map.on('dragstart', () => {
      const ui = useUi.getState()
      if (ui.followPlayer) ui.setFollowPlayer(false)
    })

    // 容器尺寸变化（导航切换、面板开合）时重新量尺寸；首次拿到非零尺寸时适配全图
    let fitted = false
    const ro = new ResizeObserver(([entry]) => {
      map.invalidateSize({ pan: false })
      if (!fitted && entry.contentRect.width > 0 && entry.contentRect.height > 0) {
        fitted = true
        map.fitBounds(bounds, { padding: [24, 24], animate: false })
        mapController.attach(map, bounds)
      }
    })
    ro.observe(el.current)
    return () => {
      ro.disconnect()
      mapController.detach(map)
      map.remove()
      mapRef.current = null
      coverageRef.current = null
      guideRef.current = null
      groups.current = {}
    }
  }, [geometry.id, geometry.revision, geometry.image_available, W, H, tile, tiles.available, tiles.min_z, tiles.max_z])

  const refreshCycle = useRefreshCycle()
  const historic = useUi((s) => s.page === 'history')
  const editing = useUi((s) => s.page === 'routes')
  const draftRoute = useRouteDraft((s) => s.route)
  const selectedWaypoint = useRouteDraft((s) => s.selected)
  const validation = useRouteDraft((s) => s.validation)
  const adding = useRouteDraft((s) => s.adding)
  const mapEditing = useRouteDraft((s) => s.mapEditing)
  const inserting = useRouteDraft((s) => s.inserting)
  const routeSaving = useRouteDraft((s) => s.saving)
  const layers = useUi((s) => s.layers)
  const initLayers = useUi((s) => s.initLayers)
  const defs = useLayerDefs()
  useEffect(() => {
    if (defs.data) initLayers(Object.fromEntries(defs.data.layers.map((l) => [l.key, l.default])))
  }, [defs.data, initLayers])
  useEffect(() => {
    const map = mapRef.current
    if (!map) return
    coverageRef.current?.setVisibility(layers)
    for (const [key, group] of Object.entries(groups.current)) {
      const layerKey = key === 'eggCatalog' ? 'eggs' : key
      if ((layers[layerKey] ?? layerKey !== 'diagnostics') === false && !(key === 'planned' && editing)) group.remove()
      else if (!map.hasLayer(group)) group.addTo(map)
    }
  }, [layers, editing])
  const runId = useUi((s) => s.runId)
  const hoverRoute = useUi((s) => s.hoverRoute)
  const viewer = useViewer(geometry.id, historic ? runId : null)
  const schema = useConfigSchema()
  const sightings = useSightings(geometry.id)
  const eggs = useEggs(geometry.id)
  const snapshot = useEngine((s) => s.snapshot)
  const taskMap = schema.data?.categories
    ?.flatMap((category) => category.items)
    .find((item) => item.key === '地图')?.value
  const selected = useMemo(() => {
    const items = schema.data?.categories?.flatMap((category) => category.items) ?? []
    const value = (key: string) => items.find((item) => item.key === key)?.value
    return plannedRouteIds(value('运行模式'), value('扫描方式'), value('巡航航线'), viewer.data?.route_store)
  }, [schema.data, viewer.data?.route_store])
  const colors = useMemo(() => Object.fromEntries((defs.data?.layers ?? []).map((d) => [d.key, d.color])), [defs.data])
  useEffect(
    () => guideRef.current?.setDisplay(layers, { grid: colors.grid ?? '#94a3b8', origin: colors.origin ?? '#e2e8f0' }),
    [layers, colors],
  )

  // 巢穴目录仍可在发现面板查看；地图只画实际检测到且允许定位的蛋。
  const portraitSelections = useUi((state) => state.portraitSpecies[geometry.id])
  const replacementKey = useMemo(() => (layers.sightings === false ? [] : sightings.data?.groups ?? [])
    .filter((item) => located(item) && isFresh(item, refreshCycle) && item.fixed_site_id)
    .map((item) => item.fixed_site_id).sort().join('|'), [layers.sightings, sightings.data, refreshCycle])
  const replacementSites = useMemo(() => new Set(replacementKey.split('|').filter(Boolean)), [replacementKey])

  // 目录/访问状态与实时目标分开更新；2秒目标轮询不拆5000个点和键盘监听器。
  useEffect(() => {
    const g = groups.current
    if (!mapRef.current || !g.spawns) return
    for (const key of ['bounds', 'tp']) g[key].clearLayers()
    const color = (key: string) => colors[key] ?? '#63b6ff'
    // 边界只画线、不响应鼠标：Canvas 渲染下 fill:false 的多边形内部仍算命中，
    // 鼠标在边界内任意位置都会在中心弹出“地图边界”气泡（用户实测）。
    if (geometry.boundary.length)
      L.polygon(
        geometry.boundary.map(([x, y]) => toLatLng(x, y)),
        { color: color('bounds'), weight: 1.5, fill: false, dashArray: '6 4', interactive: false },
      ).addTo(g.bounds)
    for (const hole of geometry.holes ?? [])
      L.polygon(
        hole.map(([x, y]) => toLatLng(x, y)),
        { color: '#ff5964', weight: 1.5, fillOpacity: 0.12 },
      )
        .bindTooltip('禁区：不可穿越')
        .addTo(g.bounds)
    for (const [points, label, kind] of [
      [geometry.teleports, '传送点', 'teleport'],
      [geometry.bosses, 'Boss', 'boss'],
    ] as const) {
      for (const [index, p] of points.entries()) {
        const marker = L.marker(toLatLng(p.x, p.y), {
          icon: L.divIcon({
            html: landmarkSymbol(kind, color('tp')),
            className: 'map-landmark',
            iconSize: [24, 24],
            iconAnchor: [12, 12],
          }),
          keyboard: true,
          bubblingMouseEvents: true,
          title: `${label} · ${p.name}`,
        })
        const point = { id: `${kind}:${index}`, mapId: geometry.id, kind, name: p.name, x: p.x, y: p.y }
        let unbindKeys: (() => void) | undefined
        marker
          .on('add', () => {
            unbindKeys?.()
            const element = marker.getElement()
            element?.setAttribute('aria-label', `${label} · ${p.name}`)
            if (element) unbindKeys = bindLandmarkKeys(element, () => inspectPoint(point))
          })
          .on('remove', () => {
            unbindKeys?.()
            unbindKeys = undefined
          })
          .bindTooltip(tooltip(`${label} · ${p.name}`))
          .on('click', () => inspectPoint(point))
          .addTo(g.tp)
      }
    }
    // 不可TP的小Boss：比刷新点（3.5px）大一圈的黄点；这些坐标的图标扫描时直接屏蔽。
    for (const [index, p] of (geometry.minor_bosses ?? []).entries()) {
      if (!Number.isFinite(p.x) || !Number.isFinite(p.y)) continue
      const point = {
        id: `minor-boss:${index}`,
        mapId: geometry.id,
        kind: 'boss' as const,
        category: '小Boss（不可TP）',
        name: p.name,
        x: p.x,
        y: p.y,
      }
      L.circleMarker(toLatLng(p.x, p.y), {
        radius: 6.5,
        weight: 1.5,
        color: '#0b0f14',
        fillColor: '#f5c542',
        fillOpacity: 0.95,
      })
        .bindTooltip(tooltip(`小Boss（不可TP，扫描屏蔽） · ${p.name}`))
        .on('click', () => inspectPoint(point))
        .addTo(g.tp)
    }
  }, [geometry, colors])

  useEffect(() => {
    const g = groups.current
    if (!mapRef.current || !g.spawns) return
    g.spawns.clearLayers()
    g.visited.clearLayers()
    const color = (key: string) => colors[key] ?? '#63b6ff'
    let cancelled = false
    for (const p of displaySpawns(geometry)) {
      const habitat = habitatForSpawn(p, geometry)
      if (habitat?.site_ids.some((id) => replacementSites.has(id))) continue
      const visited = p.point_id in (viewer.data?.visited ?? {})
      const portrait = selectedPortrait(habitat, portraitSelections ?? [])
      const name = habitat ? `奇波栖息地 · ${[...new Set(habitat.species.map((item) => item.name))].join('、')}` : p.name
      const marker = portrait ? (() => {
        const element = document.createElement('span')
        element.className = 'grid size-8 place-items-center rounded-full border border-border bg-card shadow-sm'
        element.textContent = portrait.name.slice(0, 1)
        void portraitSource(portrait.portrait_key).then((url) => {
          if (cancelled || !url) return
          const image = document.createElement('img')
          image.src = url; image.alt = portrait.name; image.className = 'size-7 object-contain'
          element.replaceChildren(image)
        })
        return L.marker(toLatLng(p.x, p.y), { icon: L.divIcon({ html: element, className: '', iconSize: [32, 32], iconAnchor: [16, 16] }) })
      })() : L.circleMarker(toLatLng(p.x, p.y), {
        radius: visited ? 4 : 3.5, weight: 1, color: '#0b0f14',
        fillColor: color(visited ? 'visited' : 'spawns'), fillOpacity: 0.9,
      })
      marker.bindTooltip(tooltip(`${name} · ${p.x.toFixed(0)}, ${p.y.toFixed(0)}`))
        .on('click', () => inspectPoint({ id: p.point_id, mapId: geometry.id, name,
          category: '奇波栖息地', kind: 'spawn', x: p.x, y: p.y, habitat }))
        .addTo(g[visited ? 'visited' : 'spawns'])
    }
    return () => { cancelled = true }
  }, [geometry, colors, viewer.data?.visited, portraitSelections, replacementSites])

  useEffect(() => {
    const g = groups.current
    if (!mapRef.current || !g.target) return
    g.target.clearLayers()
    const color = (key: string) => colors[key] ?? '#63b6ff'
    const target = viewer.data?.current_target
    if (!editing && target && Number.isFinite(target.x) && Number.isFinite(target.y))
      L.circleMarker(toLatLng(target.x, target.y), { radius: 8, color: color('target'), weight: 3, fillOpacity: 0.3 })
        .bindTooltip(historic ? '记录目标' : '当前目标')
        .addTo(g.target)
        .bringToBack()
  }, [viewer.data?.current_target, colors, editing, historic])

  useEffect(() => {
    const map = mapRef.current
    const g = groups.current
    if (!map || !g.spawns) return
    for (const key of [
      'diagnostics',
      'planned',
      'coverage',
      'estimated',
      'estCoverage',
      'otherRoutes',
      'sightings',
      'eggs',
    ])
      g[key].clearLayers()
    const color = (key: string) => colors[key] ?? '#63b6ff'
    const coverage: CoverageSpec[] = []
    const band = (points: L.LatLng[], radius: number, target: CoverageSpec['layer'], shade: string) => {
      if (!points.length || !Number.isFinite(radius) || radius <= 0) return
      const key = target === 'otherRoutes' ? `${target}:${coverage.length}` : target
      const existing = coverage.find((item) => item.id === key && item.radius === radius && item.color === shade)
      const path = points.map((point) => ({ x: point.lng, y: point.lat }))
      if (existing) existing.paths.push(path)
      else coverage.push({ id: key, layer: target, paths: [path], radius, color: shade })
    }
    const radius = historic
      ? (viewer.data?.report_coverage?.radius_units ?? 0)
      : (viewer.data?.coverage.radius_units ?? 0)
    const displayedRoutes = historic
      ? (viewer.data?.planned_routes.map((r) => ({ id: r.route_id, name: r.name, waypoints: r.waypoints })) ?? [])
      : editing
        ? draftRoute
          ? [draftRoute]
          : []
        : (viewer.data?.route_store.routes ?? [])
    for (const [i, r] of displayedRoutes.entries()) {
      const points = r.waypoints.map((p) => toLatLng(p.x, p.y))
      if (historic || editing || selected.has(r.id)) band(points, radius, 'coverage', color('coverage'))
      else
        band(
          points,
          radius,
          'otherRoutes',
          defs.data?.rainbow[i % (defs.data?.rainbow.length || 1)] ?? color('otherRoutes'),
        )
      if ((!historic && !editing && !selected.has(r.id) && r.id !== hoverRoute) || points.length < 2) continue
      for (const leg of routeLegs(r.waypoints as (WorldPoint & { ground_arrival?: boolean })[])) {
        const endWp = leg.points[leg.points.length - 1] as PlannedWaypoint | undefined
        const endReached = endWp?.reached ?? true
        L.polyline(
          leg.points.map((point) => toLatLng(point.x, point.y)),
          {
            color: r.id === hoverRoute ? '#ffffff' : historic && !endReached ? 'var(--destructive)' : color('planned'),
            weight: r.id === hoverRoute ? 4 : 3,
            dashArray: leg.ground ? '3 5' : historic && !endReached ? '4 4' : historic || editing || selected.has(r.id) ? undefined : '6 6',
          },
        )
          .bindTooltip(tooltip(`${r.name} · ${leg.ground ? '陆行到达段' : '飞行到达段'}${historic && !endReached ? '（未到达段）' : ''}`), { sticky: true })
          .addTo(g.planned)
      }
      if (historic)
        for (const [index, point] of (r.waypoints as PlannedWaypoint[]).entries()) {
          const reached = point.reached ?? (typeof viewer.data?.route_cursor === 'number' ? index < viewer.data.route_cursor : true)
          const status = point.status ?? (reached ? 'reached' : index === viewer.data?.route_cursor ? 'target' : 'unreached')
          const label = document.createElement('span')
          if (status === 'skipped') {
            label.className = 'map-waypoint map-waypoint-skipped'
          } else if (status === 'target') {
            label.className = 'map-waypoint map-waypoint-target'
          } else if (status === 'unreached' || !reached) {
            label.className = 'map-waypoint map-waypoint-unreached'
          } else {
            label.className = 'map-waypoint'
          }
          label.textContent = `${i + 1}.${index + 1}`
          const statusText = status === 'skipped'
            ? `【已跳过${point.skip_reason ? `: ${point.skip_reason}` : ''}】`
            : status === 'target'
              ? '【中断目标点·未到达】'
              : !reached || status === 'unreached'
                ? '【未到达】'
                : '【已到达】'
          const wpName = point.name ? ` (${point.name})` : ''
          L.marker(toLatLng(point.x, point.y), {
            icon: L.divIcon({ html: label, className: '', iconSize: [24, 24], iconAnchor: [12, 12] }),
          })
            .bindTooltip(tooltip(`${r.name} · 历史航点 ${index + 1}${wpName} ${statusText}`))
            .addTo(g.planned)
        }
    }
    if (editing)
      for (const [index, route] of (viewer.data?.route_store.routes ?? []).entries()) {
        if (route.id !== draftRoute?.id)
          band(
            route.waypoints.map((point) => toLatLng(point.x, point.y)),
            radius,
            'otherRoutes',
            defs.data?.rainbow[index % (defs.data?.rainbow.length || 1)] ?? color('otherRoutes'),
          )
      }
    for (const segment of trajectorySegments(editing ? [] : (viewer.data?.trajectory ?? []))) {
      const points = segment.map((p) => toLatLng(p.x, p.y))
      // 实际覆盖带直接沿实际航线（红线）扫一遍：用户 2026-10-27 定案——
      // "根据红色实际航线一整条显示半径覆盖范围不就好了"。红线本身是
      // 定位/盲推轨迹，形状是对的；覆盖带表达的是"这条路径扫过多少"，
      // 与单点误差档位无关。误差环（147u 大雾团）不再画——那是当时
      // 画成"终点莫名一圈"的根源；带子只用发现圈半径沿路径扫。
      const scanRadius = viewer.data?.report_coverage?.radius_units ?? 0
      if (scanRadius > 0 && points.length >= 1) band(points, scanRadius, 'estCoverage', color('estCoverage'))
      if (segment[0]?.kind === 'estimated' && points.length > 1)
        L.polyline(points, { color: color('estimated'), weight: 2, opacity: 0.8 })
          .bindTooltip(tooltip(viewer.data?.trajectory_note ?? '定位观测连线（非完整轨迹）'))
          .addTo(g.estimated)
      for (const p of segment)
        L.circleMarker(toLatLng(p.x, p.y), {
          radius: 2.5,
          weight: 1,
          color: p.kind === 'verified' ? '#4bd2ac' : color('estimated'),
          fillOpacity: p.kind === 'verified' ? 1 : 0.2,
        }).addTo(g.estimated)
    }
    coverageRef.current?.setData(coverage, geometry)
    // 历史不叠加当前TP缓存；只从相应报告绘制已接受的实测残差。
    if (!historic)
      for (const profile of tpDiagnostics(viewer.data?.tp_profiles, geometry)) {
        const label = document.createElement('span')
        label.className = 'grid size-6 place-items-center rounded-full border-2 border-white bg-background text-white'
        const arrow = document.createElement('span')
        arrow.textContent = profile.heading === null ? '?' : '▲'
        if (profile.heading !== null) arrow.style.transform = `rotate(${headingRotation(profile.heading)}deg)`
        label.append(arrow)
        const details = {
          来源: '当前TP缓存；不是当前会话的新定位证据',
          目录坐标: `${profile.catalog.x}, ${profile.catalog.y}`,
          实测方向: profile.heading === null ? '未确认，不画方向' : `${profile.heading}°（东0/北90）`,
          独立会话: profile.sessions,
          样本时间: new Date(profile.timestamp * 1000).toLocaleString('zh-CN'),
          方向质量标记: profile.qualityAccepted ? '源档通过' : '未通过',
          '方向评分（源样本）': profile.qualityScore ?? '未提供',
          '相机标识（源样本）': profile.cameraId ?? '未提供',
          '定位不确定度（世界单位）': profile.uncertainty ?? '未提供',
          离散度口径: '源档各会话统计，未按当前相机重算',
          位置离散度: profile.positionSpread ?? '未提供',
          方向离散度: profile.headingSpread ?? '未提供',
          源档一致性: profile.sourceConsistent ? '重复观测一致，非永久保证' : '未确认固定',
        }
        L.marker(toLatLng(profile.point.x, profile.point.y), {
          icon: L.divIcon({ html: label, className: '', iconSize: [24, 24], iconAnchor: [12, 12] }),
        })
          .bindTooltip(tooltip('TP缓存实测落点（非当前证据），点击看会话/质量'))
          .on('click', () =>
            inspectPoint({
              id: profile.id,
              mapId: geometry.id,
              name: 'TP缓存最近实测',
              kind: 'tp-observation',
              ...profile.point,
              source: '当前TP观测缓存（不叠加到历史）',
              details,
            }),
          )
          .addTo(g.diagnostics)
      }
    if (!editing)
      for (const error of motionDiagnostics(viewer.data?.estimation_errors, geometry.id)) {
        L.polyline([toLatLng(error.predicted.x, error.predicted.y), toLatLng(error.measured.x, error.measured.y)], {
          color: '#ff91ce',
          weight: 1.5,
          dashArray: '3 5',
          interactive: false,
        }).addTo(g.diagnostics)
        L.circleMarker(toLatLng(error.predicted.x, error.predicted.y), {
          radius: 3,
          color: '#ff5964',
          weight: 1,
          fillOpacity: 0.3,
        })
          .bindTooltip(tooltip('报告估计位置，非实测'))
          .addTo(g.diagnostics)
        L.circleMarker(toLatLng(error.measured.x, error.measured.y), {
          radius: 5,
          color: '#4bd2ac',
          weight: 2,
          fillOpacity: 0.2,
        })
          .bindTooltip(tooltip(`报告实测端点 · 残差${error.distance.toFixed(1)}世界单位`))
          .on('click', () =>
            inspectPoint({
              id: error.id,
              mapId: geometry.id,
              name: '估计与实测残差',
              kind: 'motion-error',
              ...error.measured,
              source: '选定报告中已接受的独立端点；非当前定位',
              details: {
                估计坐标: `${error.predicted.x}, ${error.predicted.y}`,
                残差X: error.dx,
                残差Y: error.dy,
                '残差距离（世界单位）': error.distance,
              },
            }),
          )
          .addTo(g.diagnostics)
      }
    let cancelledIcons = false
    for (const [data, key] of [
      [sightings.data, 'sightings'],
      [eggs.data, 'eggs'],
    ] as const) {
      const drawnSites = new Set<string>()
      for (const item of data?.groups ?? []) {
        const isLoc = located(item)
        if (!isLoc) continue
        const siteId = key === 'sightings' ? item.fixed_site_id : undefined
        if (siteId && drawnSites.has(siteId)) continue
        if (siteId) drawnSites.add(siteId)
        const siteCount = siteId ? (data?.groups ?? []).filter((other) => other.fixed_site_id === siteId && located(other)).length : 1
        const pos = item.position
        const nearBoss = key === 'sightings' ? item.boss_suspect : null
        const doubtful = Boolean(item.suspected || nearBoss || !isLoc)
        const el = document.createElement('span')
        el.className = `map-discovery ${key === 'eggs' ? 'map-egg' : ''} ${doubtful ? 'map-suspected' : ''}`
        el.style.borderColor =
          key === 'eggs' ? color('eggs') : isFresh(item, refreshCycle) ? color('sightings') : '#94a3b8'
        if (!isLoc) {
          el.style.opacity = '0.7'
          el.style.borderStyle = 'dashed'
        }
        if (key === 'sightings' && isFresh(item, refreshCycle))
          el.style.boxShadow = (defs.data?.rainbow ?? [])
            .slice(0, 3)
            .map((c, i) => `0 0 0 ${i + 1}px ${c}`)
            .join(',')
        el.textContent = key === 'eggs' ? '◇' : doubtful ? '?' : '!'
        void portraitSource(key === 'eggs' ? 'egg' : 'special').then((url) => {
          if (cancelledIcons || !url) return
          const image = document.createElement('img')
          image.src = url; image.alt = key === 'eggs' ? '奇波蛋' : '特殊奇波'
          image.className = 'size-7 object-contain'
          el.style.width = '32px'; el.style.height = '32px'
          el.replaceChildren(image)
          if (siteCount > 1) {
            const badge = document.createElement('span')
            badge.textContent = String(siteCount)
            badge.className = 'absolute -right-1 -top-1 rounded-full bg-primary px-1 text-[10px] text-primary-foreground'
            el.style.position = 'relative'; el.append(badge)
          }
        })
        const label = nearBoss
          ? `疑似特殊奇波（靠近Boss ${nearBoss.name ?? ''}，可能是Boss图标） · ${item.observations} 次观测`
          : `${key === 'eggs' ? '奇波蛋' : '特殊奇波'}${siteCount > 1 ? ` · 同站${siteCount}条个体记录` : ''} · ${item.observations} 次观测`
        L.marker(toLatLng(...pos), {
          icon: L.divIcon({ html: el, className: '', iconSize: [18, 18], iconAnchor: [9, 9] }),
        })
          .bindTooltip(tooltip(label))
          .on('click', () => useUi.getState().selectDiscovery(`${key}:${item.group_id ?? item.ref}`))
          .addTo(g[key])
      }
    }
    // 目录点位应可点击，不能被仅用于说明的航线宽线遮挡命中区域。
    for (const key of ['spawns', 'visited', 'tp'])
      g[key].eachLayer((layer) => {
        if (layer instanceof L.Path) layer.bringToFront()
      })
    return () => { cancelledIcons = true }
  }, [
    geometry,
    viewer.data?.coverage.radius_units,
    viewer.data?.report_coverage?.radius_units,
    viewer.data?.planned_routes,
    viewer.data?.route_store.routes,
    viewer.data?.trajectory,
    viewer.data?.tp_profiles,
    viewer.data?.estimation_errors,
    viewer.data?.trajectory_note,
    viewer.data?.route_cursor,
    selected,
    hoverRoute,
    colors,
    defs.data,
    sightings.data,
    refreshCycle,
    eggs.data,
    editing,
    draftRoute,
    historic,
  ])

  const selectedName = useUi((state) =>
    state.mapPoint?.kind === 'spawn' && state.mapPoint.mapId === geometry.id ? state.mapPoint.id : null,
  )
  useEffect(() => {
    const names = groups.current.names as NameLabelLayer | undefined
    names?.setPoints(geometry.spawns)
    names?.setDisplay(layers.names ?? false, selectedName)
  }, [geometry.spawns, layers.names, selectedName])

  useEffect(() => {
    const map = mapRef.current
    const group = groups.current.edit
    if (!map || !group) return
    group.clearLayers()
    if (!editing || !draftRoute) return
    for (const [index, p] of draftRoute.waypoints.entries()) {
      const el = document.createElement('span')
      el.className = `map-waypoint ${p.must_reach ? 'ring-2 ring-warning' : ''} ${selectedWaypoint === p.id ? 'map-waypoint-selected' : ''}`
      el.textContent = String(index + 1)
      el.dataset.mapWaypointId = p.id
      const marker = L.marker(toLatLng(p.x, p.y), {
        draggable: mapEditing && !adding && !inserting && !routeSaving,
        autoPan: true,
        icon: L.divIcon({ html: el, className: '', iconSize: [24, 24], iconAnchor: [12, 12] }),
      }).addTo(group)
      const hint = document.createElement('span')
      hint.textContent = `${index + 1} · ${p.name || '航点'} · ${p.ground_arrival ? '陆行' : '飞行'}${p.must_reach ? ' · 必达' : ''} · 升降${p.altitude_seconds}秒`
      marker.bindTooltip(hint)
      marker.on('click', () => useRouteDraft.getState().select(p.id))
      const element = marker.getElement()
      if (element) {
        element.setAttribute('aria-label', `航点 ${index + 1} · ${p.name || '未命名航点'}`)
        const unbindKeys = bindLandmarkKeys(element, () => useRouteDraft.getState().select(p.id))
        marker.on('remove', unbindKeys)
      }

      marker.on('dragend', () => {
        const state = useRouteDraft.getState()
        if (!state.mapEditing || state.adding || state.inserting || state.saving) return
        const position = marker.getLatLng()
        useRouteDraft.getState().edit((route) => {
          const point = route.waypoints.find((w) => w.id === p.id)
          if (point) {
            point.x = position.lng
            point.y = position.lat
          }
        })
        useRouteDraft.getState().select(p.id)
      })
    }
    let hint: L.Marker | null = null
    const project = (event: L.LeafletMouseEvent) => {
      const route = useRouteDraft.getState().route
      const scale = map.project(toLatLng(1, 0)).distanceTo(map.project(toLatLng(0, 0)))
      return route && scale > 0
        ? nearestRouteSegment(route.waypoints, { x: event.latlng.lng, y: event.latlng.lat }, 12 / scale)
        : null
    }
    const move = (event: L.LeafletMouseEvent) => {
      if (!inserting || !mapEditing) return
      const hit = project(event)
      if (!hit) {
        hint?.remove()
        hint = null
        return
      }
      if (hint) hint.setLatLng(toLatLng(hit.point.x, hit.point.y))
      else {
        const label = document.createElement('span')
        label.className = 'map-waypoint ring-2 ring-primary'
        label.textContent = '+'
        hint = L.marker(toLatLng(hit.point.x, hit.point.y), {
          interactive: false,
          icon: L.divIcon({ html: label, className: '', iconSize: [24, 24], iconAnchor: [12, 12] }),
        }).addTo(group)
      }
    }
    const leave = () => {
      hint?.remove()
      hint = null
    }
    const click = (event: L.LeafletMouseEvent) => {
      if (inserting && mapEditing) {
        const hit = project(event)
        if (hit) useRouteDraft.getState().insertPoint(hit.point, false, hit.index + 1)
        return
      }
      if (!adding || !mapEditing) return
      useRouteDraft.getState().insertPoint({ x: event.latlng.lng, y: event.latlng.lat })
    }
    map.on('click', click)
    map.on('mousemove', move)
    map.on('mouseout', leave)
    return () => {
      leave()
      map.off('click', click)
      map.off('mousemove', move)
      map.off('mouseout', leave)
    }
  }, [editing, draftRoute, selectedWaypoint, adding, mapEditing, inserting, routeSaving])

  useEffect(() => {
    const group = groups.current.routeIssues
    if (!group) return
    group.clearLayers()
    if (
      !editing ||
      !draftRoute ||
      !validation ||
      validation.mapId !== geometry.id ||
      validation.revision !== geometry.revision
    )
      return
    const color = window.getComputedStyle(document.documentElement).getPropertyValue('--destructive').trim()
    for (const issue of validation.issues) {
      const index = issue.segment_index
      if (index === undefined) continue
      const a = draftRoute.waypoints[index],
        b = draftRoute.waypoints[index + 1]
      if (!a || !b || ![a.x, a.y, b.x, b.y].every(Number.isFinite)) continue
      L.polyline([toLatLng(a.x, a.y), toLatLng(b.x, b.y)], {
        color,
        weight: 6,
        dashArray: '8 4',
        interactive: false,
      }).addTo(group)
      const label = document.createElement('span')
      label.className =
        'grid size-5 place-items-center rounded-full bg-destructive text-xs font-bold text-white shadow-md'
      label.textContent = '!'
      label.dataset.routeIssueCode = issue.code
      const marker = L.marker(toLatLng((a.x + b.x) / 2, (a.y + b.y) / 2), {
        icon: L.divIcon({ html: label, className: '', iconSize: [20, 20], iconAnchor: [10, 10] }),
      })
        .bindTooltip(tooltip(issue.message))
        .on('click', () => useRouteDraft.getState().select(b.id))
        .addTo(group)
      const element = marker.getElement()
      if (element) {
        element.setAttribute('aria-label', `异常航段 ${index + 1}`)
        const unbind = bindLandmarkKeys(element, () => useRouteDraft.getState().select(b.id))
        marker.on('remove', unbind)
      }
    }
  }, [editing, draftRoute, validation, geometry.id, geometry.revision])

  useEffect(() => {
    const group = groups.current.player
    if (!group) return
    group.clearLayers()
    // 新一次巡航开始：重新打开跟随并重新缩放（上一轮用户拖动地图关掉的跟随不延续到新任务）。
    const running = Boolean(snapshot.running)
    if (running && !wasRunning.current) {
      followZoomSet.current = false
      if (!historic) useUi.getState().setFollowPlayer(true)
    }
    wasRunning.current = running
    const pose = playerPose(snapshot, { mapId: geometry.id, mapName: geometry.name, taskMap })
    if (!pose || historic) {
      followZoomSet.current = false // 没有进行中的巡航：下一次巡航重新缩放到角色
      return
    }
    const el = document.createElement('span')
    el.className = 'map-player'
    // 用带明确尖端+尾翼的箭头替代等边三角形 ▲：等边三角形旋转 45°/135° 时
    // 视觉上几乎无法分辨指向（三个顶点对称）；改用 SVG 让尖端/尾翼不对称。
    el.innerHTML =
      '<svg viewBox="0 0 24 24" width="26" height="26">' +
      '<path d="M12 2 L19 21 L12 16.5 L5 21 Z" fill="#f59e0b" stroke="#0b0f14" stroke-width="1.4" stroke-linejoin="round"/></svg>'
    el.style.display = 'inline-block'
    if (pose.heading !== null) el.style.transform = `rotate(${headingRotation(pose.heading)}deg)`
    el.style.transformOrigin = '50% 50%'
    el.style.filter = 'drop-shadow(0 0 2px rgba(0,0,0,.8))'
    if (!pose.headingConfirmed) el.style.opacity = '0.65'
    L.marker(toLatLng(pose.x, pose.y), {
      icon: L.divIcon({ html: el, className: '', iconSize: [28, 28], iconAnchor: [14, 14] }),
    })
      .bindTooltip(
        pose.headingConfirmed
          ? '引擎估计位置（仅供参考）'
          : pose.heading === null
            ? '引擎估计位置；角色朝向未确认'
            : '引擎估计位置；箭头为镜头先验，角色朝向未确认',
      )
      .addTo(group)
    // 巡航时自动跟随：把视图中心平移到玩家位置。
    // 用户拖动地图会关闭跟随，点"跟随"按钮后恢复。
    const following = useUi.getState().followPlayer
    if (following && mapRef.current) {
      const map = mapRef.current
      const target = toLatLng(pose.x, pose.y)
      // 巡航中缩放到"合适比例"：世界坐标里 ~150 单位填满视口短边
      // （实测飞行速度 ~13 m/s ≈ 43 u/s，150u 视野 ≈ 3.5s 飞行量，
      // 既能看清周围刷新点又不会小到每秒跳屏）。只设一次，用户手动
      // 缩放后尊重用户的级别。
      if (!followZoomSet.current) {
        followZoomSet.current = true
        const size = map.getSize()
        // 世界 bounds 尺寸 -> 找到能容纳 ~150 世界单位的缩放级
        const targetSpan = Math.min(size.x, size.y)
        const worldPerPx = Math.max(W, H) / 2048 // 瓦片基准下每像素世界单位
        const wantZoom = Math.log2(targetSpan / (150 / worldPerPx))
        const clamped = Math.max(0, Math.min(tiles.max_z ?? 5, Math.round(wantZoom)))
        map.setView(target, clamped, motionOptions(0.5))
      } else {
        const px = map.latLngToContainerPoint(target)
        const size = map.getSize()
        // 玩家离开视口中心 18% 以上才平移，避免每帧抖动。
        const drift = Math.hypot(px.x - size.x / 2, px.y - size.y / 2)
        if (drift > Math.min(size.x, size.y) * 0.18) map.panTo(target, motionOptions(0.5))
      }
    } else if (!following) {
      followZoomSet.current = false // 关闭跟随后重置，下次开启重新定级
    }
  }, [snapshot, historic, geometry.id, geometry.name, taskMap, W, H, tiles.max_z])
  return <div ref={el} className="h-full w-full" />
}
