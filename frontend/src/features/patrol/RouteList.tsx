import { useState } from 'react'
import { Checkbox } from '@/components/ui/checkbox'
import { Button } from '@/components/ui/button'
import { Section } from '@/components/shell/Panel'
import { isRecordedRoute, RecordedRouteBadge, shortRouteId } from '@/features/routes/RecordedRouteBadge'
import { useConfigItem, useConfigSchema, useConfigSet, useRoutes } from '@/lib/queries'
import { cn } from '@/lib/utils'
import { useUi } from '@/stores/ui'

export const ROUTE_KEY = '巡航航线'

type RouteFilter = 'all' | 'ordinary' | 'recorded'

/** 航线勾选：突出自定义名称，压缩长编号并悬停显示完整串，按颜色区分普通线段与录制航线。 */
export function RouteList({ locked, following = false }: { locked: boolean; following?: boolean }) {
  const item = useConfigItem(ROUTE_KEY)
  const schema = useConfigSchema()
  const set = useConfigSet()
  const { mapId, setHoverRoute } = useUi()
  const library = useRoutes(schema.data?.map_id ?? mapId)
  const [filter, setFilter] = useState<RouteFilter>('all')
  if (!item) return null

  const byId = new Map((library.data?.route_store?.routes ?? []).map((r) => [r.id, r]))
  const selected = new Set(Array.isArray(item.value) ? (item.value as string[]) : [])
  const save = (next: Set<string>) => set.mutate({ key: item.key, value: item.options.filter((o) => next.has(o)) })
  const toggle = (id: string, on: boolean) => {
    set.mutate({
      key: item.key,
      value: (current: unknown) => {
        const next = new Set(Array.isArray(current) ? current : [])
        if (on) next.add(id)
        else next.delete(id)
        return item.options.filter((option) => next.has(option))
      },
    })
  }

  let ordinaryCount = 0
  let recordedCount = 0
  for (const id of item.options) {
    const r = byId.get(id)
    if (r && isRecordedRoute(r)) recordedCount += 1
    else ordinaryCount += 1
  }
  const showFilter = !following && ordinaryCount > 0 && recordedCount > 0
  const visibleOptions = showFilter && filter !== 'all'
    ? item.options.filter((id) => {
        const r = byId.get(id)
        const rec = Boolean(r && isRecordedRoute(r))
        return filter === 'recorded' ? rec : !rec
      })
    : item.options

  return (
    <Section
      title={!following && Array.isArray(item.value) && !selected.size ? '巡航线路 · 全部' : `巡航线路 · ${selected.size}/${item.options.length}`}
      aside={
        !locked && !following && (
          <>
            <Button size="sm" variant="ghost" className="h-7 px-2" onClick={() => save(new Set(item.options))}>
              全选
            </Button>
            <Button size="sm" variant="ghost" className="h-7 px-2" onClick={() => save(new Set())}>
              运行全部
            </Button>
          </>
        )
      }
    >
      <p className="mb-2.5 text-xs text-muted-foreground">勾选指定线路，不勾选则运行全部；选中单条录制线路时自动按录制轨迹跟飞。</p>
      {showFilter && (
        <div className="mb-2.5 flex items-center gap-1 rounded-xl bg-muted/60 p-1 text-xs" role="group" aria-label="按类型筛选航线">
          {([
            ['all', `全部 ${item.options.length}`],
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
      <div className="flex flex-col gap-1.5" onMouseLeave={() => setHoverRoute(null)}>
        {visibleOptions.map((id) => {
          const route = byId.get(id)
          const on = selected.has(id)
          const name = route?.name.replace(/^\d+\s*·\s*/, '') ?? '未保存的航线'
          const shortId = shortRouteId(id)
          const duration = route?.input_track?.duration
          return (
            <label
              key={id}
              onMouseEnter={() => setHoverRoute(id)}
              className={cn(
                'flex flex-col gap-1 rounded-xl border px-3 py-2 transition-all',
                locked ? 'cursor-default' : 'cursor-pointer',
                on
                  ? 'border-primary/35 bg-primary/[0.06] shadow-[0_1px_2px_rgba(0,0,0,0.03)]'
                  : 'border-border/50 bg-card/40 hover:border-border hover:bg-muted/50',
              )}
            >
              <div className="flex min-w-0 items-center gap-2.5">
                <Checkbox checked={on} disabled={locked} onCheckedChange={(v) => toggle(id, v === true)} />
                <span className={cn('min-w-0 flex-1 truncate text-[13px] font-medium', !route && 'text-muted-foreground')}>{name}</span>
                <RecordedRouteBadge route={route} />
              </div>
              <div className="flex items-center gap-1.5 pl-6 text-[11px] text-muted-foreground tabular-nums">
                <span title={`完整编号：${id}`} className="rounded bg-muted/80 px-1.5 py-px font-mono text-[10px] text-muted-foreground">
                  {shortId}
                </span>
                <span>·</span>
                <span>{route ? `${route.waypoints.length} 点` : '—'}</span>
                {typeof duration === 'number' && duration > 0 && (
                  <>
                    <span>·</span>
                    <span>{duration >= 60 ? `${Math.floor(duration / 60)}分${Math.round(duration % 60)}秒` : `${Math.round(duration)}秒`}</span>
                  </>
                )}
              </div>
            </label>
          )
        })}
      </div>
    </Section>
  )
}
