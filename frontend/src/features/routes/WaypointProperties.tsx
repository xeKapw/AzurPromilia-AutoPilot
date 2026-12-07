import { useRouteDraft } from '@/stores/routeDraft'
import { WaypointNumber } from './WaypointNumber'
import { WaypointActions } from './WaypointActions'
import { Checkbox } from '@/components/ui/checkbox'
import { Input } from '@/components/ui/input'
import type { Route, Waypoint } from '@/lib/types'

type PointPatch = Partial<Pick<Waypoint, 'name' | 'x' | 'y' | 'must_reach' | 'gather_seconds' | 'gather_item' | 'farm_seconds' | 'farm_mode' | 'farm_actions' | 'farm_target' | 'farm_fence_radius_m' | 'farm_idle_leave_s' | 'sprint_intervals'>>

/** 精致紧凑的航点属性区：基础坐标 + 选项 + 统一动作列表（含起飞/落地/升降/采集/战斗）。 */
export function WaypointProperties({ point, index, route, change }: {
  point: Waypoint; index: number; route: Route
  change: (patch: PointPatch, groupKey?: string) => void
}) {
  const sprintOn = Boolean(point.sprint_intervals?.length)
  const next = route.waypoints[index + 1]
  const canSprint = Boolean(next && !next.ground_arrival)

  return (
    <div role="group" aria-label={`航点 ${index + 1} 的属性`} data-waypoint-properties={point.id} className="space-y-1.5 pb-2 pl-9 pr-2">
      <div className="grid grid-cols-[minmax(0,1.4fr)_repeat(2,minmax(0,1fr))] items-end gap-1.5">
        <label className="min-w-0 text-[10px] text-muted-foreground">名称
          <Input
            aria-label="航点名称"
            className="mt-0.5 h-6.5 px-2 text-xs"
            value={point.name}
            maxLength={160}
            placeholder="航点名称"
            onFocus={() => useRouteDraft.getState().beginEdit(`name:${point.id}`)}
            onBlur={() => useRouteDraft.getState().endEdit(`name:${point.id}`)}
            onChange={event => change({ name: event.target.value }, `name:${point.id}`)}
          />
        </label>
        {(['x', 'y'] as const).map(key => (
          <label key={key} className="min-w-0 text-[10px] text-muted-foreground">
            {key.toUpperCase()}
            <WaypointNumber pointId={point.id} field={key} value={point[key]} className="mt-0.5 h-6.5 px-1.5 text-xs" />
          </label>
        ))}
      </div>
      <div className="flex flex-wrap items-center gap-x-3 gap-y-1 text-[11px]">
        <label className="flex cursor-pointer items-center gap-1.5">
          <Checkbox checked={point.must_reach} onCheckedChange={value => change({ must_reach: value === true })} />
          <span>必须到达</span>
        </label>
        {canSprint && (
          <label
            className="flex cursor-pointer items-center gap-1.5"
            title="长直线飞行中段自动触发 Shift 冲刺；冲刺时长与冷却请在「设置 → 巡航与标定」统一调整"
          >
            <Checkbox
              checked={sprintOn}
              onCheckedChange={value => change({
                sprint_intervals: value === true ? [{ offset_seconds: 0, duration_seconds: 1, keys: [] }] : undefined,
              })}
            />
            <span>下段 Shift 冲刺</span>
          </label>
        )}
        <span className="ml-auto text-[10px] text-muted-foreground">
          {point.departure_ref ? 'TP 出发点' : index === 0 ? '起点' : point.ground_arrival ? '陆行到达' : '飞行到达'}
        </span>
      </div>
      {route.farm_profile && index > 0 && (
        <div className="space-y-1.5 rounded-lg border border-amber-500/30 bg-amber-500/5 p-2 text-[11px]">
          <label className="flex cursor-pointer items-center justify-between gap-2">
            <span className="inline-flex items-center gap-1.5 font-medium text-foreground">
              <Checkbox
                checked={(point.farm_fence_radius_m ?? 0) > 0}
                onCheckedChange={(checked) =>
                  change(
                    checked === true
                      ? {
                          farm_fence_radius_m: route.farm_profile?.fence_radius_m ?? 25,
                          farm_seconds: point.farm_seconds && point.farm_seconds > 0 ? point.farm_seconds : 45,
                          farm_idle_leave_s: point.farm_idle_leave_s && point.farm_idle_leave_s > 0 ? point.farm_idle_leave_s : 8,
                        }
                      : { farm_fence_radius_m: 0, farm_seconds: 0, farm_idle_leave_s: 0 },
                  )
                }
              />
              <span>设为电子围栏刷怪据点</span>
            </span>
            {(point.farm_fence_radius_m ?? 0) > 0 && (
              <span className="font-mono text-[10px] text-amber-600 dark:text-amber-400">
                R={point.farm_fence_radius_m}m
              </span>
            )}
          </label>
          {(point.farm_fence_radius_m ?? 0) > 0 && (
            <div className="space-y-1.5 pt-0.5">
              <div className="flex items-center gap-2">
                <input
                  type="range"
                  aria-label="本点电子围栏半径"
                  min={10}
                  max={120}
                  step={1}
                  value={point.farm_fence_radius_m ?? 25}
                  onChange={(e) => change({ farm_fence_radius_m: Number(e.target.value) || 25 }, `fence:${point.id}`)}
                  className="h-1.5 flex-1 cursor-pointer accent-amber-500"
                />
                <Input
                  type="number"
                  aria-label="本点电子围栏半径数值"
                  min={10}
                  max={120}
                  className="h-6 w-14 px-1 text-center font-mono text-xs"
                  value={point.farm_fence_radius_m ?? 25}
                  onChange={(e) => {
                    const n = Math.max(10, Math.min(120, Math.round(Number(e.target.value) || 25)))
                    change({ farm_fence_radius_m: n }, `fence:${point.id}`)
                  }}
                />
                <span className="text-[10px] text-muted-foreground">m</span>
              </div>
              <div className="grid grid-cols-2 gap-1.5">
                <label className="text-[10px] text-muted-foreground">
                  驻留上限 (秒)
                  <Input
                    type="number"
                    min={5}
                    max={180}
                    className="mt-0.5 h-6 px-1.5 font-mono text-xs"
                    value={point.farm_seconds ?? 45}
                    onChange={(e) => change({ farm_seconds: Math.max(5, Math.min(180, Number(e.target.value) || 45)) }, `fsec:${point.id}`)}
                  />
                </label>
                <label className="text-[10px] text-muted-foreground">
                  无怪提前走 (秒,0关)
                  <Input
                    type="number"
                    min={0}
                    max={60}
                    className="mt-0.5 h-6 px-1.5 font-mono text-xs"
                    value={point.farm_idle_leave_s ?? 8}
                    onChange={(e) => change({ farm_idle_leave_s: Math.max(0, Math.min(60, Number(e.target.value) || 0)) }, `fidle:${point.id}`)}
                  />
                </label>
              </div>
            </div>
          )}
        </div>
      )}
      <WaypointActions route={route} point={point} change={change} />
    </div>
  )
}
