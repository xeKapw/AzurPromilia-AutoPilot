import { ArrowDown, ArrowUp, Plus, Trash2 } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { Select } from '@/components/ui/select'
import { Segmented } from '@/components/ui/segmented'
import { WaypointNumber } from './WaypointNumber'
import { actionNames, upgradeRouteActions } from '@/lib/route-departure'
import type { Route, WaypointAction } from '@/lib/types'
import { newId, useRouteDraft } from '@/stores/routeDraft'
import { useState } from 'react'

/** 起飞与升降分开建模；第一次修改统一迁移整条旧路线，撤销能完整还原。 */
export function WaypointActions({ route, pointId }: { route: Route; pointId: string }) {
  const draft = useRouteDraft()
  const departure = route.waypoints[0]?.id === pointId
  const displayed = upgradeRouteActions(route).waypoints.find(p => p.id === pointId)?.actions ?? []
  const [kind, setKind] = useState<WaypointAction['kind']>('ascend')
  const edit = (change: (actions: WaypointAction[]) => void) => draft.editActions(pointId, change)
  return <section aria-label="航点动作" className="space-y-1.5 border-t pt-2">
    <div className="flex items-center justify-between gap-2"><h3 className="text-xs font-medium">{departure ? '出发动作' : '到达后动作'}</h3><span className="text-[10px] text-muted-foreground">依次执行，再前往下一点</span></div>
    {departure && displayed.some(a => a.kind === 'takeoff') && <p className="text-[10px] text-muted-foreground">首个起飞从 TP 实测落点执行，再前往绘制起点。</p>}
    {route.actions_version !== 1 && <p className="text-[10px] text-muted-foreground">旧动作已按顺序预览；修改时一次升级，可撤销。</p>}
    <ol className="space-y-1" aria-label="航点动作顺序">{displayed.map((action, index) => {
      const vertical = action.kind === 'ascend' || action.kind === 'descend'
      const group = `action:${pointId}:${action.id}`
      return <li key={action.id} data-waypoint-action={action.kind} className="rounded-md border px-2 py-1.5">
        <div className="flex items-center gap-1">
          <span className="font-mono text-[10px] text-muted-foreground">{index + 1}</span><b className="min-w-0 flex-1 text-xs">{actionNames[action.kind]}</b>
          {(vertical || action.kind === 'land') && <label className="flex items-center gap-1 text-[10px] text-muted-foreground">
            {action.kind === 'land' ? '等待' : '持续'}
            <WaypointNumber pointId={pointId} field={`action:${action.id}:seconds`} value={action.seconds ?? 0} className="mt-0 h-6 w-16 px-1 text-xs" label={`${actionNames[action.kind]}秒数`} />秒
          </label>}
          <Button size="icon-sm" variant="ghost" className="size-6" aria-label={`上移动作 ${index + 1}`} disabled={!index} onClick={() => edit(actions => { const [item] = actions.splice(index, 1); actions.splice(index - 1, 0, item) })}><ArrowUp /></Button>
          <Button size="icon-sm" variant="ghost" className="size-6" aria-label={`下移动作 ${index + 1}`} disabled={index === displayed.length - 1} onClick={() => edit(actions => { const [item] = actions.splice(index, 1); actions.splice(index + 1, 0, item) })}><ArrowDown /></Button>
          <Button size="icon-sm" variant="ghost" className="size-6 text-destructive" aria-label={`删除动作 ${index + 1}`} onClick={() => edit(actions => { actions.splice(index, 1) })}><Trash2 /></Button>
        </div>
        {vertical && <Segmented aria-label={`动作 ${index + 1} 升降方式`} className="mt-1 w-fit p-0.5 [&_button]:h-5 [&_button]:px-2 [&_button]:text-[10px]" value={action.mode ?? ((action.seconds ?? 0) <= 3 ? 'smooth' : 'stop')} options={[{ value: 'smooth', label: '不停' }, { value: 'stop', label: '停车' }]} onValueChange={mode => draft.editActions(pointId, actions => { const target = actions.find(a => a.id === action.id); if (target) target.mode = mode === 'smooth' ? 'smooth' : 'stop' }, group)} />}
      </li>
    })}</ol>
    {!displayed.length && <p className="text-xs text-muted-foreground">无到达后动作</p>}
    <div className="flex items-center gap-1.5">
      <Select aria-label="新增动作类型" className="h-7 min-w-0 flex-1 text-xs" value={kind} onValueChange={value => setKind(value as WaypointAction['kind'])} options={(['takeoff', 'land', 'ascend', 'descend'] as const).map(value => ({ value, label: actionNames[value] }))} />
      <Button size="sm" variant="outline" className="h-7 text-xs" disabled={displayed.length >= 64} onClick={() => edit(actions => actions.push({ id: newId('action'), kind, ...(kind === 'land' ? { seconds: 0 } : kind === 'ascend' || kind === 'descend' ? { seconds: 1, mode: 'smooth' as const } : {}) }))}><Plus />添加动作</Button>
    </div>
    <details className="text-[10px] text-muted-foreground"><summary className="cursor-pointer">采集与战斗</summary><p className="mt-1">扩展动作尚未启用，当前路线只执行起飞、落地和升降。</p></details>
  </section>
}
