import { useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { Panel, Section } from '@/components/shell/Panel'
import { Button } from '@/components/ui/button'
import { Checkbox } from '@/components/ui/checkbox'
import { Input } from '@/components/ui/input'
import { Segmented } from '@/components/ui/segmented'
import { useConfigItem, useHealth, useRecording, useRecordingCommand, useRecordingDraft } from '@/lib/queries'
import { recordingAllowed, signedSeconds } from '@/lib/recording'
import { confirmAction } from '@/lib/dialogs'
import { isTaskActive, TAKEOFF_MODE_KEY } from '@/lib/patrol-state'
import { parseNumeric } from '@/lib/numeric-edit'
import type { Route, TakeoffMode } from '@/lib/types'
import { useEngine } from '@/stores/engine'
import { confirmRouteLeave, useRouteDraft } from '@/stores/routeDraft'
import { useUi } from '@/stores/ui'

const kinds: Record<string, string> = { horizontal: '平移', ascend: '上升', descend: '下降', takeoff: '起飞', takeoff_tap: '起飞轻按', space: '空格', vertical_unknown: '未辨明升降', sprint: '冲刺记录', shift: '冲刺记录' }

/** 关闭时不挂载列表；再长的原始记录也只展示当前页。 */
function ReviewList<T>({ title, items, row }: { title: string; items: T[]; row: (item: T) => ReactNode }) {
  const [open, setOpen] = useState(false)
  const [page, setPage] = useState(0)
  const pages = Math.max(1, Math.ceil(items.length / 12)), current = Math.min(page, pages - 1)
  return <details className="mt-2 text-xs" onToggle={e => setOpen(e.currentTarget.open)}>
    <summary className="cursor-pointer py-1 font-medium">{title}（{items.length}）</summary>
    {open && <>
      {!items.length && <p className="text-muted-foreground">没有记录。</p>}
      <ol start={current * 12 + 1} className="divide-y">{items.slice(current * 12, current * 12 + 12).map((item, i) => <li className="py-1.5" key={current * 12 + i}>{row(item)}</li>)}</ol>
      {pages > 1 && <div className="flex items-center gap-2"><Button size="sm" variant="outline" disabled={!current} onClick={() => setPage(current - 1)}>上一页</Button>{current + 1} / {pages}<Button size="sm" variant="outline" disabled={current + 1 >= pages} onClick={() => setPage(current + 1)}>下一页</Button></div>}
    </>}
  </details>
}

export function RecordingPanel({ mid, ready, modeSwitch, adopt }: {
  mid: string; ready: boolean; modeSwitch: ReactNode; adopt: (route: Route, issues: string[]) => void
}) {
  const health = useHealth()
  const allowed = recordingAllowed(health.data)
  const query = useRecording(allowed)
  const state = allowed ? query.data : undefined
  const command = useRecordingCommand()
  const review = useRecordingDraft(state, mid, ready)
  const { result, smoothing, climb } = review
  const numbers = useMemo(() => new Map(result?.route.waypoints.map((point, index) => [point.id, index + 1])), [result])
  const [pending, setPending] = useState(false)
  const lock = useRef(false)
  const mounted = useRef(false)
  useEffect(() => { mounted.current = true; return () => { mounted.current = false } }, [])
  const [error, setError] = useState('')
  const savedMode = useConfigItem(TAKEOFF_MODE_KEY)?.value
  const [override, setMode] = useState<TakeoffMode>()
  const mode = override ?? (savedMode === '长按空格' ? '长按空格' : '双击空格')
  const dirty = useRouteDraft(s => s.dirty)
  const leased = useEngine(s => s.snapshot.recording_active === true)
  const activeTask = useEngine(s => isTaskActive(s.snapshot))
  const follow = useUi(s => s.followPlayer)
  const session = state?.session_id ?? null
  const recording = state?.status === 'recording'
  const finishing = recording && state.guide?.phase === 'finishing'
  const stopped = state?.status === 'stopped'
  const sameMap = state?.map_id === mid
  const parsed = parseNumeric(climb, 'altitude_seconds')
  const validClimb = !!result?.route.input_track || !climb.trim() || (parsed.ok && parsed.value >= 0)
  const current = () => mounted.current && useUi.getState().page === 'routes' && useUi.getState().mapId === mid && useUi.getState().recordingGuide
  const run = async (action: () => Promise<void>) => {
    if (!allowed || lock.current) return
    lock.current = true; setPending(true); setError('')
    try { await action() } catch (e) { if (current()) setError(e instanceof Error ? e.message : '录制操作失败，请重试。') }
    finally { lock.current = false; if (mounted.current) setPending(false) }
  }
  const generate = async () => {
    if (!result || !validClimb || !review.isCurrent() || query.isError || !ready || !sameMap || leased || activeTask) return
    if (!(await confirmRouteLeave(false)) || !current() || !review.isCurrent()) return
    const route = structuredClone(result.route)
    if (!route.input_track && climb.trim() && parsed.ok && route.waypoints.length) route.waypoints[0].altitude_seconds = parsed.value
    adopt(route, result.issues)
  }
  return <Panel title="新建手动录制" subtitle={dirty ? '录制编辑草稿已保留 · 未保存' : '按引导采集一次完整操作'} actions={modeSwitch} headerClassName="px-4 pt-3 pb-2"
    footer={<div className="flex flex-wrap gap-2">
      {!recording && !stopped && <Button size="sm" disabled={!allowed || !ready || activeTask || leased || query.isError || state?.status !== 'idle' || pending}
        onClick={() => void run(async () => {
          await command.mutateAsync({ action: 'start', mid, mode }); if (current()) { setMode(undefined); useUi.getState().setFollowPlayer(true) }
        })}>开始录制</Button>}
      {recording && <Button size="sm" disabled={!allowed || !session || pending || finishing} onClick={() => void run(async () => {
        if (session) await command.mutateAsync({ action: 'stop', session })
      })}>{finishing ? '正在收尾…' : '停止录制'}</Button>}
      {stopped && <Button size="sm" disabled={!result || query.isError || !validClimb || pending || leased || activeTask} onClick={() => void run(generate)}>采用预览，进入编辑</Button>}
      {session && <Button size="sm" variant="outline" disabled={!allowed || pending} onClick={() => void run(async () => {
        if (await confirmAction('丢弃本次录制的所有采样和按键记录？编辑草稿不会改变。', { confirmText: '丢弃录制' }) && current()) await command.mutateAsync({ action: 'cancel', session })
      })}>丢弃录制</Button>}
    </div>}>
    <section aria-label="录制下一步" className="space-y-1 rounded-lg bg-accent px-3 py-2 text-sm">
      <h2 className="font-semibold">下一步</h2>
      <p role={finishing ? 'status' : undefined}>{!allowed ? '录制不可用；此处不会监听游戏按键。' : finishing ?
        (state.guide?.text || '停录收尾中：保持游戏前台，松开按键并保持鼠标静止。') : !ready ? '先准备当前地图目录。' : session && !sameMap ? '切回本次录制的地图。' : recording ?
        (state.guide?.text || ({ anchor:'按 M 打开所选冒险地图，等待确认玩家锚点。', origin:'按 Esc 关闭大地图，松开按键并保持鼠标静止，等原点就绪。',
          ready:`核对${state.guide?.phase_name==='air'?'空中':state.guide?.phase_name==='ground'?'地面':'移动'}状态后开始手动操作。`,
          recording:'继续手动操作；收尾时松开所有按键，等待末次定位。', gap:'重新打开同一冒险地图定位；缺口不是实测轨迹。', review:'查看下方原因，停止并复核本段或重新录制。',
          finishing:'等待末次定位。', idle:'等待录制状态同步。', stopped:'等待停止回执。' }[state.guide?.phase ?? 'idle'])) : stopped ? '核对预览后采用，可继续手动编辑，再用工作台的「保存」保存。' : activeTask ? '先停止巡航任务。' : '在预期出发 TP 附近准备好，再点「开始录制」。'}</p>
      {finishing && <p className="text-xs text-muted-foreground">留在游戏前台；切出或超时将保留警告，也可以直接丢弃。</p>}
      {recording && !finishing && <><p className="text-xs text-muted-foreground">{state.stage}</p>
        {state.guide && state.guide.end_state !== 'none' && <p className="text-xs">{{ held:'收尾：先松开所有按键。', settling:'收尾：保持鼠标静止。', pending_fix:'收尾：等待下一次定位覆盖最近输入。', covered:'最近输入已有后续定位；不代表整轨可以复播。' }[state.guide.end_state]}</p>}</>}
    </section>
    {!stopped && <details className="mt-3 text-xs"><summary className="cursor-pointer font-medium">完整录制步骤</summary><ol className="list-decimal space-y-1 pl-5 text-sm">
      <li>从预期的传送点（TP）附近开始；草稿不能把角色传送到任意录制起点。开始后切回游戏，手动打开顶部显示所选地名的「冒险地图」，不要切到世界地图选区页。等到确认玩家锚点。</li>
      <li>手动关闭大地图，松开移动键、空格、Ctrl 和 Shift，暂时不要移动鼠标。等 HUD 提示「原点已就绪」，并确认显示的地面／空中状态和实际一致，再开始移动或起飞；仅看到第一个位置还不够。结束时建议留在游戏前台，在 HUD 点「停录」，松开全部按键、保持鼠标静止，等收尾完成再切回录制页。</li>
      <li>失去定位后重新打开同一冒险地图定位。地图上实线为实测轨迹，点线只连接缺口两端，不代表实际飞行路径。含缺口的轨迹可编辑查看，但不能连续按键回放。</li>
    </ol></details>}
    {!allowed && <p role="status" className="mt-3 text-sm text-warning">{health.data?.readonly || health.data?.simulate ? '只读或模拟模式不能录制，不会监听游戏按键。' : '尚未确认运行环境，录制不可用。'}</p>}
    {!ready && <p className="mt-2 text-sm text-warning">当前地图目录未就绪。</p>}
    {leased && !session && <p className="mt-2 text-sm text-warning">录制会话占用中，请等待状态同步。</p>}
    {activeTask && !session && <p className="mt-2 text-sm text-warning">请先停止巡航任务。</p>}
    {session && !sameMap && <p role="alert" className="mt-2 text-sm text-warning">此会话属于地图 {state?.map_id}；请切回该地图查看草稿。</p>}
    {!stopped && <Section title="起飞方式">{session ? <p className="text-sm">{state?.takeoff_mode}</p> : <Segmented aria-label="录制起飞方式" value={mode} onValueChange={v => setMode(v as TakeoffMode)} options={(['双击空格', '长按空格'] as const).map(value => ({ value, label: value, disabled: pending || !allowed }))}/>}</Section>}
    {state && <Section title={finishing ? '停录收尾' : recording ? '录制中' : stopped ? '录制已停止' : '等待开始'} aside={recording && sameMap && <Button size="sm" variant="outline" aria-pressed={follow} onClick={() => useUi.getState().setFollowPlayer(!follow)}>跟随录制位置</Button>}>
      {!recording && <p role="status" className="text-sm">{state.stage}</p>}
      {session && <p className="mt-1 text-xs text-muted-foreground">{state.elapsed.toFixed(1)} 秒 · {state.points.length} 个采样点 · {state.heading === null ? '朝向未确认' : `朝向 ${state.heading.toFixed(0)}°（东 0° / 北 90°）`}</p>}
    </Section>}
    {stopped && sameMap && <Section title="整次录制预览">
      <label className="flex items-center justify-between text-sm font-medium" htmlFor="recording-strength">平滑与抽稀强度 <span className="tabular-nums">{smoothing} / 100</span></label>
      <input id="recording-strength" type="range" className="mt-2 w-full accent-primary" min={0} max={100} step={1} value={smoothing} disabled={pending} onChange={e => review.configure({ strength: e.target.valueAsNumber })}/>
      <p className="text-xs text-muted-foreground">向右减少细节和航点。实线是草稿路线；点线连接未采样缺口，请核对后采用。</p>
      <div aria-live="polite" className="my-2 rounded-lg bg-accent px-3 py-2 text-sm font-medium">
        {result ? `${result.stats.samples} 个采样点 → ${result.stats.waypoints} 个航点 · ${result.stats.gaps} 处缺口` : state!.points.length < 2 ? '至少需要两个实测位置。' : !ready ? '等待地图目录就绪。' : review.query.isError ? '预览生成失败。' : '正在生成预览…'}
      </div>
      {review.query.isError && <p role="alert" className="text-xs text-destructive">{review.query.error.message} <Button size="sm" variant="outline" disabled={pending} onClick={() => void review.query.refetch()}>重试预览</Button></p>}
      <label className="flex items-center gap-2 text-xs"><Checkbox checked={review.raw} onCheckedChange={v => review.configure({ raw: v === true })}/>叠加原始采样轨迹</label>
      {result && <ReviewList key={`${session}/${smoothing}`} title={result.route.input_track ? "几何摘要（不改变原始升降）" : "升降合并明细"} items={result.altitude_groups} row={g => <>
        <strong>航点 {numbers.get(g.waypoint_id) ?? g.waypoint_id} · 净时长 {signedSeconds(g.net_seconds)}</strong> · {g.mode === 'smooth' ? '不停' : g.mode === 'stop' ? '停车' : '无指定方式'}
        <ReviewList title="带符号的输入" items={g.inputs} row={a => <>{a.id} · {signedSeconds(a.seconds)} · {a.start.toFixed(2)}–{a.end.toFixed(2)} 秒</>}/>
      </>}/>}
      {result?.route.input_track ? <p className="mt-2 text-xs">输入轨：按键按原时刻保留；进入编辑后核对首个空格的用途。区间精简和升降编辑在采用草稿后进行。</p> : <><label className="mt-3 block text-sm">手动修正起点爬升秒数（可选）<Input aria-label="手动修正起点爬升秒数" inputMode="decimal" value={climb} disabled={pending} aria-invalid={!validClimb} placeholder="留空保留草稿原值" onChange={e => review.configure({ climb: e.target.value })}/></label>
      <p className="mt-1 text-xs text-muted-foreground">{result && `草稿首点：${signedSeconds(result.route.waypoints[0]?.altitude_seconds ?? 0)}。`}若空格兼作起飞和爬升，仅填写起飞后的爬升时长。采用时只修正首点，不改原始记录。</p></>}
      {!validClimb && <p role="alert" className="text-xs text-destructive">请输入 0～15 之间的秒数，或留空。</p>}
      <p className="mt-2 text-xs">采用后仍需在编辑页保存；{result?.route.input_track && <>保存后可用「按路线跟飞」，预览不会启动跟飞。</>}本次录制会保留，直到你明确丢弃或退出。</p>
    </Section>}
    {session && state && <ReviewList key={session} title="原始动作时间线" items={state.actions} row={a => <>第 {a.segment} 段 · {a.keys.join('+')} · {kinds[a.kind] ?? a.kind} · {a.confirmed ? '已确认' : '待确认'}<br/>{a.start.toFixed(2)}–{a.end.toFixed(2)} 秒（持续 {a.seconds.toFixed(2)} 秒）</>}/>}
    {!!state?.issues.length && <ul className="mt-3 list-disc pl-5 text-xs text-warning">{state.issues.map((issue, i) => <li key={i}>{issue}</li>)}</ul>}
    {!!result?.issues.length && <ReviewList title="草稿复核提示" items={result.issues} row={issue => issue}/>}
    {(error || (allowed && query.error) || health.error) && <p role="alert" className="mt-3 text-xs text-destructive">{error || query.error?.message || health.error?.message}</p>}
  </Panel>
}
