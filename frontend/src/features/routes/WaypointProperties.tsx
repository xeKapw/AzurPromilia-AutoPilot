import { useRouteDraft } from '@/stores/routeDraft'
import { WaypointNumber } from './WaypointNumber'
import { Checkbox } from '@/components/ui/checkbox'
import { Input } from '@/components/ui/input'
import type { Waypoint } from '@/lib/types'

type PointPatch = Partial<Pick<Waypoint, 'name' | 'x' | 'y' | 'altitude_seconds' | 'must_reach'>>

/** 选点即就地修改，升降仍为引擎的秒数，不伪造Z高度。 */
export function WaypointProperties({
  point,
  index,
  change,
}: {
  point: Waypoint
  index: number
  change: (patch: PointPatch, groupKey?: string) => void
}) {
  return (
    <div
      role="group"
      aria-label={`航点 ${index + 1} 的属性`}
      data-waypoint-properties={point.id}
      className="space-y-2 pb-3 pl-[38px] pr-2"
    >
      <Input
        aria-label="航点名称"
        className="h-7 text-xs"
        value={point.name}
        maxLength={160}
        placeholder="航点名称"
        onFocus={() => useRouteDraft.getState().beginEdit(`name:${point.id}`)}
        onBlur={() => useRouteDraft.getState().endEdit(`name:${point.id}`)}
        onChange={(event) => change({ name: event.target.value }, `name:${point.id}`)}
      />
      <div className="grid grid-cols-3 gap-2">
        {(['x', 'y', 'altitude_seconds'] as const).map((key) => (
          <label key={key} className="min-w-0 text-[10px] text-muted-foreground">
            {key === 'altitude_seconds' ? '升降秒数' : key.toUpperCase()}
            <WaypointNumber pointId={point.id} field={key} value={point[key]} />
          </label>
        ))}
      </div>
      <div className="flex items-center justify-between gap-2 text-[11px]">
        <label className="flex items-center gap-2">
          <Checkbox checked={point.must_reach} onCheckedChange={(value) => change({ must_reach: value === true })} />
          必须到达
        </label>
        <span
          className="text-muted-foreground"
          title={
            index === 0 ? '起点没有入段；下一条连接线决定从起点出发的方式。' : '方式由上一航点到当前点的连接线控制。'
          }
        >
          {index === 0 ? '起点 · 无前段' : `到达：${point.ground_arrival ? '陆行' : '飞行'}`}
        </span>
      </div>
    </div>
  )
}
