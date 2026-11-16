import { Checkbox } from '@/components/ui/checkbox'
import { Button } from '@/components/ui/button'
import { Section } from '@/components/shell/Panel'
import { useConfigItem, useConfigSchema, useConfigSet, useViewer } from '@/lib/queries'
import { cn } from '@/lib/utils'
import { useUi } from '@/stores/ui'

export const ROUTE_KEY = '巡航航线'

/** 航线勾选：旧版只有一格格数字，这里带上航线名和航点数，悬停时地图高亮该航线。 */
export function RouteList({ locked }: { locked: boolean }) {
  const item = useConfigItem(ROUTE_KEY)
  const schema = useConfigSchema()
  const set = useConfigSet()
  const { mapId, runId, setHoverRoute } = useUi()
  const viewer = useViewer(schema.data?.map_id ?? mapId, runId)
  if (!item) return null

  const byId = new Map((viewer.data?.route_store.routes ?? []).map((r) => [r.id, r]))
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

  return (
    <Section
      title={`巡航航线 · ${selected.size}/${item.options.length}`}
      aside={
        !locked && (
          <>
            <Button size="sm" variant="ghost" className="h-7 px-2" onClick={() => save(new Set(item.options))}>
              全选
            </Button>
            <Button size="sm" variant="ghost" className="h-7 px-2" onClick={() => save(new Set())}>
              清空
            </Button>
          </>
        )
      }
    >
      <p className="mb-2 text-xs text-muted-foreground">勾选要执行的航线；全部不勾选表示执行库内全部航线。</p>
      {schema.data?.route_options_error && (
        <p role="alert" className="mb-2 text-xs text-destructive">
          航线选项读取失败：{schema.data.route_options_error}
        </p>
      )}
      {[...selected].some((id) => !item.options.includes(id)) && (
        <p role="alert" className="mb-2 text-xs text-warning">
          已选航线不在当前库中，请清空后重新选择。
        </p>
      )}
      {set.error && (
        <p role="alert" className="mb-2 text-xs text-destructive">
          航线选择保存失败：{set.error.message}
        </p>
      )}
      <div className="flex flex-col gap-0.5" onMouseLeave={() => setHoverRoute(null)}>
        {item.options.map((id) => {
          const route = byId.get(id)
          const on = selected.has(id)
          const name = route?.name.replace(/^\d+\s*·\s*/, '') ?? '未保存的航线'
          return (
            <label
              key={id}
              onMouseEnter={() => setHoverRoute(id)}
              className={cn(
                'flex h-10 items-center gap-3 rounded-lg px-2.5 transition-colors',
                locked ? 'cursor-default' : 'cursor-pointer hover:bg-muted',
                on && 'bg-accent/50',
              )}
            >
              <Checkbox checked={on} disabled={locked} onCheckedChange={(v) => toggle(id, v === true)} />
              <span className="w-8 font-mono text-xs text-muted-foreground tabular-nums">{id}</span>
              <span className={cn('min-w-0 flex-1 truncate text-sm', !route && 'text-muted-foreground')}>{name}</span>
              <span className="text-xs text-muted-foreground tabular-nums">
                {route ? `${route.waypoints.length} 点` : '—'}
              </span>
            </label>
          )
        })}
      </div>
    </Section>
  )
}
