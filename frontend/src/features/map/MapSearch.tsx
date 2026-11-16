import { useMemo, useState } from 'react'
import { Search } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Popover, PopoverContent, PopoverTrigger } from '@/components/ui/popover'
import { useGeometry } from '@/lib/queries'
import { useUi } from '@/stores/ui'
import { filterMapPoints, searchableMapPoints } from './data'
import { mapController } from './controller'
import { pill } from './overlay-style'
import { SpeciesPortrait } from './portraits'
import { probabilityText } from './habitat-species'

const kindNames = {
  spawn: '刷新点',
  teleport: '传送点',
  boss: 'Boss',
  'tp-observation': 'TP缓存观测',
  'motion-error': '报告实测端点',
  'egg-site': '蛋巢穴目录参考（非实测）',
}
export function MapSearch() {
  const { mapId, mapPoint, mapSearchOpen, setMapSearchOpen, selectMapPoint } = useUi()
  const geometry = useGeometry(mapId)
  const [query, setQuery] = useState('')
  const [message, setMessage] = useState('')
  const points = useMemo(() => (geometry.data ? searchableMapPoints(geometry.data) : []), [geometry.data])
  const results = useMemo(() => filterMapPoints(points, query), [points, query])
  const point = mapPoint?.mapId === mapId ? mapPoint : null
  return (
    <Popover open={mapSearchOpen} onOpenChange={setMapSearchOpen}>
      <PopoverTrigger asChild>
        <Button aria-label="搜索地图" variant="ghost" size="sm" className={`h-10 px-4 ${pill}`}>
          <Search />
          搜索
        </Button>
      </PopoverTrigger>
      <PopoverContent align="start" className="max-h-[80vh] w-80 overflow-y-auto">
        <Input
          aria-label="搜索地图点位"
          placeholder="物种、地点名称或点位ID"
          value={query}
          onChange={(event) => setQuery(event.target.value)}
        />
        {geometry.error && (
          <p role="alert" className="mt-2 text-xs text-destructive">
            {geometry.error.message}
          </p>
        )}
        {query.trim() && (
          <p className="mt-2 text-xs text-muted-foreground">
            {results.length}条结果{results.length > 20 ? '，显示前20条，请细化搜索' : ''}
          </p>
        )}
        <div className={`mt-2 overflow-auto ${point ? 'max-h-28' : 'max-h-60'}`}>
          {results.slice(0, 20).map((item) => (
            <button
              key={`${item.kind}:${item.id}`}
              className="flex w-full flex-col rounded-md px-2 py-2 text-left text-xs hover:bg-muted focus-visible:ring-[3px] focus-visible:ring-ring"
              onClick={() => {
                selectMapPoint(item)
                mapController.flyTo(item.x, item.y)
                setMessage('')
              }}
            >
              <span className="font-medium">{item.name || item.id}</span>
              <span className="text-muted-foreground">
                {kindNames[item.kind]} · {item.id}
              </span>
            </button>
          ))}
        </div>
        {point && (
          <div className="mt-3 border-t pt-3 text-xs">
            <h3 className="font-semibold">{point.name || point.id}</h3>
            <dl className="mt-2 grid grid-cols-[auto_1fr] gap-x-3 gap-y-1">
              <dt>类型</dt>
              <dd>{kindNames[point.kind]}</dd>
              <dt>ID</dt>
              <dd className="break-all">{point.id}</dd>
              <dt>分类</dt>
              <dd>{point.category || '未提供'}</dd>
              <dt>世界X/Y</dt>
              <dd className="font-mono">
                {point.x.toFixed(1)}, {point.y.toFixed(1)}
              </dd>
              <dt>来源</dt>
              <dd>{point.source ?? '当前地图静态点位目录'}</dd>
            </dl>
            {point.habitat && (
              <section className="mt-3 border-t pt-3">
                <h4 className="font-medium">栖息地候选奇波</h4>
                <p className="mt-1 text-[11px] leading-relaxed text-muted-foreground">同时最多3只；下列为可能出现的物种，不表示同时全部刷新。概率按网站原值和时段显示，不归一化，也不是特殊变异概率。</p>
                <ul className="mt-2 space-y-2">
                  {point.habitat.species.map((species, index) => (
                    <li key={`${species.species_id}:${species.source_id ?? index}`} className="flex items-center gap-2 rounded-lg bg-muted/40 p-2">
                      <SpeciesPortrait icon={species.portrait_key} name={species.name} />
                      <div className="min-w-0 flex-1"><p className="font-medium">{species.name}</p><p className="mt-0.5 text-[11px] text-muted-foreground">{probabilityText(species.probability_percent)} · {species.time_label ?? '时段未知'}</p></div>
                    </li>
                  ))}
                </ul>
              </section>
            )}
            {point.details && (
              <dl className="mt-2 grid grid-cols-[auto_1fr] gap-x-3 gap-y-1">
                {Object.entries(point.details).map(([key, value]) => (
                  <div key={key} className="contents">
                    <dt>{key}</dt>
                    <dd className="break-all">{value}</dd>
                  </div>
                ))}
              </dl>
            )}
            <Button
              size="sm"
              variant="outline"
              className="mt-3"
              onClick={async () => {
                try {
                  await navigator.clipboard.writeText(`${point.x}, ${point.y}`)
                  setMessage('坐标已复制。')
                } catch {
                  setMessage('复制失败，请选择坐标文本手动复制。')
                }
              }}
            >
              复制点位坐标
            </Button>
            {message && (
              <p role="status" className="mt-2 text-xs text-muted-foreground">
                {message}
              </p>
            )}
          </div>
        )}
        {!query.trim() && !point && (
          <p className="mt-2 text-xs text-muted-foreground">
            输入名称搜索，或点击地图上的刷新点、传送点、Boss查看详情。
          </p>
        )}
      </PopoverContent>
    </Popover>
  )
}
