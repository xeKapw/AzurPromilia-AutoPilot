import { useEffect, useMemo, useState } from 'react'
import { Button } from '@/components/ui/button'
import { checkPlayback, useConfigPending, useConfigSchema } from '@/lib/queries'
import { routeKind } from '@/lib/route-departure'
import type { PlaybackCheck, Route } from '@/lib/types'

const fmt = (n: number) => Number(n.toFixed(3)).toString()

/** 只保留本次请求身份；切图/改速度/数字输入/撤销后均不能复用上一次绿灯。 */
export function PlaybackStatus({ mid, revision, route, editing }: { mid: string; revision?: string; route: Route; editing: boolean }) {
  const config = useConfigSchema(), pending = useConfigPending()
  const items = config.data?.categories?.flatMap(c => c.items)
  const air = items?.find(i => i.key === '飞行速度(单位)')?.value
  const ground = items?.find(i => i.key === '地面速度(单位)')?.value
  const scale = items?.find(i => i.key === '米↔单位换算')?.value
  const background = items?.find(i => i.key === '后台运行（实验）')?.value
  const taskMap = config.data?.map_id
  const ready = !!revision && !editing && !pending && !config.isError && config.data?.ready
  const request = useMemo(() => ({ mid, route, revision, air, ground, scale, background, taskMap, ready }), [mid, route, revision, air, ground, scale, background, taskMap, ready])
  const [run, start] = useState<{ request: typeof request }>()
  const [reply, setReply] = useState<{ request: typeof request; data?: PlaybackCheck; error?: string }>()
  useEffect(() => {
    if (!request.ready || run?.request !== request) return
    const ctl = new AbortController()
    const timer = setTimeout(async () => {
      try {
        const data = await checkPlayback(request.mid, request.route, ctl.signal)
        if (ctl.signal.aborted) return
        if (data.ok !== true || data.map_revision !== request.revision || data.mode !== routeKind(request.route) || typeof data.valid !== 'boolean' || !Array.isArray(data.issues))
          throw new Error('检查回执与当前地图或航线不符。')
        setReply({ request, data })
      } catch (e) { if (!ctl.signal.aborted) setReply({ request, error: e instanceof Error ? e.message : '无法读取检查结果。' }) }
    }, 120)
    return () => { clearTimeout(timer); ctl.abort() }
  }, [request, run])
  const current = reply?.request === request ? reply : undefined, data = current?.data
  const checking = run?.request === request && !current
  const title = data ? (data.valid ? '检查通过 · 现场待核' : '暂不能执行') : current?.error ? '检查未完成' : checking ? '正在检查…' : ready ? (run ? '已变化，需重新检查' : '尚未检查') : editing ? '待提交输入' : '等待地图与速度配置'
  return <div className="min-w-0 px-4 pb-2 text-xs">
    <details className="rounded-md bg-muted/60 px-2 py-1.5"><summary className="cursor-pointer font-medium" aria-live="polite">执行准备 · {title}{data && !data.valid && data.issues[0] ? `：${data.issues[0]}` : ''}</summary>
      <div className="mt-1 max-h-32 space-y-1 overflow-y-auto break-words">
        <p className="text-muted-foreground">只检查当前草稿和配置，不启动、不保存，不验证实机通行。</p>
        {data && <><p>当前速度：空中 {data.air_speed ?? '未知'} · 地面 {data.ground_speed ?? '未知'}</p>
          <p>{data.departure ?? '未提供出发说明'}{data.duration != null && ` · 时长 ${fmt(data.duration)} 秒`}</p>
          {data.first_input && <p>首键 {data.first_input.key} · {fmt(data.first_input.at)} 秒开始 · 持续 {fmt(data.first_input.duration)} 秒 · 与 W 重叠 {fmt(data.first_input.w_overlap)} 秒</p>}
          {!!data.issues.length && <ul className="list-disc pl-4 text-warning">{data.issues.map((issue,i)=><li key={i}>{issue}</li>)}</ul>}</>}
        {current?.error && <p role="alert" className="text-destructive">{current.error}</p>}
        <Button size="sm" variant="ghost" disabled={!ready || checking} onClick={()=>{setReply(undefined); start({request})}}>检查执行准备</Button>
      </div></details>
  </div>
}
