import { useEffect, type ReactNode } from 'react'
import { Button } from '@/components/ui/button'
import { Select } from '@/components/ui/select'
import { mapController } from '@/features/map/controller'
import { LocalizationProbePanel } from '@/features/routes/LocalizationProbePanel'
import { useMaps, useRoutes, useTiles } from '@/lib/queries'
import { useUi } from '@/stores/ui'

export function CSharpWorkbench({ children, localizationProbe = false }: { children: ReactNode; localizationProbe?: boolean }) {
  const { mapId, setMapId, hoverRoute, setHoverRoute } = useUi()
  const maps = useMaps()
  const library = useRoutes(mapId)
  const tiles = useTiles(mapId)
  const routes = library.data?.route_store?.routes
  const selected = routes?.find(route => route.id === hoverRoute) ?? routes?.[0]

  useEffect(() => {
    if (maps.data?.length && !maps.data.some(map => map.id === mapId)) void setMapId(maps.data[0].id)
  }, [maps.data, mapId, setMapId])
  useEffect(() => {
    if (!selected) return
    setHoverRoute(selected.id)
    return mapController.onReady(() => mapController.fitPoints(selected.waypoints.map(point => [point.x, point.y])))
  }, [selected, setHoverRoute])

  return (
    <main className="flex h-full min-w-0 flex-col bg-chrome p-3">
      <header className="mb-3 flex min-w-0 items-center justify-between gap-4 px-1">
        <div>
          <h1 className="text-base font-semibold">APAP 航线预览</h1>
          <p className="text-xs text-muted-foreground">可查看地图和航点，实机巡航仍在接入。</p>
        </div>
        <Select aria-label="地图" className="w-44" value={mapId} onValueChange={mid => void setMapId(mid)}
          options={maps.data?.map(map => ({ value: map.id, label: map.name })) ?? []} disabled={!maps.data?.length} />
      </header>
      <div className="flex min-h-0 flex-1 overflow-hidden rounded-xl border bg-background">
        <section className="relative min-w-0 flex-1" aria-label="地图">
          {children}
        </section>
        <aside className="flex w-80 shrink-0 flex-col overflow-y-auto border-l p-4">
          <h2 className="text-sm font-semibold">普通航线{routes ? ` · ${routes.length} 条` : ''}</h2>
          {tiles.data?.state === 'unavailable' && (
            <p className="mt-2 text-xs text-muted-foreground">有底图时，把 <code>{mapId}.png</code> 放到程序目录的 <code>assets/map</code> 即可查看叠加。</p>
          )}
          {library.error && <p role="alert" className="mt-2 text-sm text-destructive">读取航线失败：{library.error.message}</p>}
          {library.isLoading && <p role="status" className="mt-3 text-sm text-muted-foreground">正在读取航线…</p>}
          {routes?.length === 0 && <p className="mt-3 text-sm text-muted-foreground">这张地图还没有导入航线。</p>}
          <ul className="mt-3 space-y-1">
            {routes?.map(route => (
              <li key={route.id}>
                <Button variant={selected?.id === route.id ? 'secondary' : 'ghost'}
                  className="w-full justify-between gap-2" aria-pressed={selected?.id === route.id}
                  onClick={() => setHoverRoute(route.id)}>
                  <span className="min-w-0 truncate">{route.name}</span>
                  <span className="shrink-0 text-xs text-muted-foreground">{route.waypoints.length} 点</span>
                </Button>
              </li>
            ))}
          </ul>
          {localizationProbe && <LocalizationProbePanel mapId={mapId} routeId={selected?.id} />}
        </aside>
      </div>
    </main>
  )
}
