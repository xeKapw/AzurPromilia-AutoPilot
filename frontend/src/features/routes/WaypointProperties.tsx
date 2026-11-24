import { useRouteDraft } from '@/stores/routeDraft'
import { WaypointNumber } from './WaypointNumber'
import { SprintEditor } from './SprintEditor'
import { WaypointActions } from './WaypointActions'
import { Checkbox } from '@/components/ui/checkbox'
import { Input } from '@/components/ui/input'
import type { Route, Waypoint } from '@/lib/types'

type PointPatch = Partial<Pick<Waypoint, 'name' | 'x' | 'y' | 'must_reach'>>

/** 选点就地修改；动作独立排序，不把起飞解释成高度。 */
export function WaypointProperties({ point, index, route, change }: {
  point: Waypoint; index: number; route: Route
  change: (patch: PointPatch, groupKey?: string) => void
}) {
  return <div role="group" aria-label={`航点 ${index + 1} 的属性`} data-waypoint-properties={point.id} className="space-y-2 pb-2 pl-9 pr-2">
    <div className="grid grid-cols-[minmax(0,1.5fr)_repeat(2,minmax(0,1fr))] items-end gap-1.5">
      <label className="min-w-0 text-[10px] text-muted-foreground">名称
        <Input aria-label="航点名称" className="h-7 text-xs" value={point.name} maxLength={160} placeholder="航点名称"
          onFocus={() => useRouteDraft.getState().beginEdit(`name:${point.id}`)} onBlur={() => useRouteDraft.getState().endEdit(`name:${point.id}`)}
          onChange={event => change({ name: event.target.value }, `name:${point.id}`)} />
      </label>
      {(['x', 'y'] as const).map(key => <label key={key} className="min-w-0 text-[10px] text-muted-foreground">{key.toUpperCase()}<WaypointNumber pointId={point.id} field={key} value={point[key]} /></label>)}
    </div>
    <div className="flex items-center justify-between gap-2 text-[11px]">
      <label className="flex items-center gap-2"><Checkbox checked={point.must_reach} onCheckedChange={value => change({ must_reach: value === true })} />必须到达</label>
      <span className="text-muted-foreground">{point.departure_ref ? '传送出发点' : index === 0 ? '起点 · 无前段' : `到达：${point.ground_arrival ? '陆行' : '飞行'}`}</span>
    </div>
    <WaypointActions route={route} pointId={point.id} />
    <SprintEditor key={point.id} point={point} />
  </div>
}
