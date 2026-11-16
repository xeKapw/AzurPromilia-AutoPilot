import { useState } from 'react'
import { Section } from '@/components/shell/Panel'
import { Button } from '@/components/ui/button'
import { mapController } from '@/features/map/controller'
import { useUi } from '@/stores/ui'
import type { FixedEggCatalog } from '@/lib/types'
import { FIXED_EGG_NOTE, fixedEggPoint, fixedEggSites } from './fixed-egg-catalog'

/** 复用发现页已有eggs响应；目录不参与正式发现、隐藏或计数。 */
export function FixedEggCatalogSection({ mid, catalog, loading, failed }: {
  mid: string
  catalog?: FixedEggCatalog
  loading: boolean
  failed: boolean
}) {
  const [expanded, setExpanded] = useState(false)
  const sites = fixedEggSites(catalog)
  const ready = catalog?.status === 'ready' && sites === catalog.egg_sites
  return (
    <Section title="巢穴参考目录">
      <details onToggle={(event) => setExpanded(event.currentTarget.open)}>
        <summary className="cursor-pointer rounded-sm text-xs focus-visible:ring-[3px] focus-visible:ring-ring">
          {ready ? `已知蛋巢穴 · ${sites.length}个参考点` : '已知蛋巢穴 · 目录未就绪'}
        </summary>
        {expanded && <div className="mt-3 space-y-3">
          <p className="text-xs leading-relaxed text-muted-foreground">{FIXED_EGG_NOTE} 空心虚线圆随奇波蛋图层显示。</p>
          {loading && <p className="text-xs text-muted-foreground">读取参考目录…</p>}
          {failed && <p role="status" className="text-xs text-warning">目录读取失败{ready ? '，下方为上次读取的参考目录' : ''}。</p>}
          {!loading && !ready && <p className="text-xs text-muted-foreground">
            {catalog?.status === 'invalid' || catalog?.status === 'ready' ? '来源目录无效，未显示参考点。' : catalog?.status === 'missing' ? '当前数据目录没有巢穴参考表。' : '当前后端尚未提供巢穴参考目录。'}
          </p>}
          {catalog?.reason && !ready && <p className="break-all text-xs text-muted-foreground">{catalog.reason}</p>}
          {ready && <>
            <p className="break-all text-[11px] text-muted-foreground">来源：{catalog.source_url || '未提供网址'}</p>
            {!sites.length && <p className="text-xs text-muted-foreground">此来源目录没有当前地图的巢穴参考点。</p>}
            <div className="divide-y" role="list" aria-label="已知蛋巢穴参考点">
              {sites.map((site) => <div key={site.site_id} role="listitem" className="flex items-center gap-2 py-2">
                <div className="min-w-0 flex-1 text-xs">
                  <p className="break-all">{site.name || site.site_id}</p>
                  <p className="mt-1 font-mono text-[11px] text-muted-foreground tabular-nums">{site.position[0].toFixed(1)}, {site.position[1].toFixed(1)} · 目录坐标</p>
                </div>
                <Button size="sm" variant="ghost" aria-label={`查看巢穴参考点 ${site.name || site.site_id}`}
                  onClick={() => {
                    const ui = useUi.getState()
                    if (ui.mapId !== mid) return
                    ui.setFollowPlayer(false)
                    ui.selectMapPoint(fixedEggPoint(mid, site, catalog.source_url))
                    mapController.flyTo(...site.position)
                  }}>查看</Button>
              </div>)}
            </div>
          </>}
        </div>}
      </details>
    </Section>
  )
}
