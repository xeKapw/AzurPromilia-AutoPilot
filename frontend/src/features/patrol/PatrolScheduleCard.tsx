import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { ChevronDown, Clock, Play, Plus, Trash2 } from 'lucide-react'
import { useState } from 'react'
import { Button } from '@/components/ui/button'
import { Checkbox } from '@/components/ui/checkbox'
import { Input } from '@/components/ui/input'
import { Select } from '@/components/ui/select'
import { api, type PatrolScheduleCreate, type ScheduleKind } from '@/lib/api'

type PlanPreset = 'current' | 'sv_all' | 'felis_all' | 'sv_then_felis'

const KIND_OPTIONS: Array<{ value: ScheduleKind; label: string }> = [
  { value: 'daily', label: '每天定时' },
  { value: 'once', label: '单次预约' },
  { value: 'interval', label: '间隔循环' },
]

const PLAN_PRESET_OPTIONS: Array<{ value: PlanPreset; label: string }> = [
  { value: 'current', label: '当前工作台勾选路线' },
  { value: 'sv_all', label: '新芽山谷全图 (qs)' },
  { value: 'felis_all', label: '弗利斯城邦全图 (qs)' },
  { value: 'sv_then_felis', label: '新芽山谷 → 弗利斯跨图全跑' },
]

function buildPlanPayload(preset: PlanPreset): Pick<PatrolScheduleCreate, 'plan_mode' | 'plan'> {
  if (preset === 'sv_all') return { plan_mode: 'explicit', plan: [{ map_id: 'sprout_valley' }] }
  if (preset === 'felis_all') return { plan_mode: 'explicit', plan: [{ map_id: 'felis' }] }
  if (preset === 'sv_then_felis') {
    return { plan_mode: 'explicit', plan: [{ map_id: 'sprout_valley' }, { map_id: 'felis' }] }
  }
  return { plan_mode: 'current', plan: [] }
}

function formatShortNext(nextRunAt?: string | null): string {
  if (!nextRunAt) return ''
  // "YYYY-MM-DD HH:MM" -> 如果是今天就只显示 "HH:MM"，否则 "MM-DD HH:MM"
  const today = new Date()
  const y = today.getFullYear()
  const m = String(today.getMonth() + 1).padStart(2, '0')
  const d = String(today.getDate()).padStart(2, '0')
  const todayPrefix = `${y}-${m}-${d} `
  if (nextRunAt.startsWith(todayPrefix)) return `今天 ${nextRunAt.slice(11, 16)}`
  return nextRunAt.slice(5, 16)
}

/** 巡航工作台紧凑型定时启动卡片（与 AI 助手共用同一套后端调度器）。 */
export function PatrolScheduleCard({ readonly }: { readonly: boolean }) {
  const qc = useQueryClient()
  const [open, setOpen] = useState(false)
  const [adding, setAdding] = useState(false)
  const [kind, setKind] = useState<ScheduleKind>('daily')
  const [timeOfDay, setTimeOfDay] = useState('04:05')
  const [onceTime, setOnceTime] = useState('18:00')
  const [intervalMinutes, setIntervalMinutes] = useState('120')
  const [planPreset, setPlanPreset] = useState<PlanPreset>('sv_then_felis')
  const [errMsg, setErrMsg] = useState('')

  const query = useQuery({
    queryKey: ['schedules'],
    queryFn: () => api.schedules(),
    refetchInterval: 15_000,
    staleTime: 5_000,
  })

  const schedules = query.data?.schedules ?? []
  const armed = schedules.filter((s) => s.enabled && s.next_run_at)
  const nextArmed = armed[0] ?? null

  const createMut = useMutation({
    mutationFn: (body: PatrolScheduleCreate) => api.createSchedule(body),
    onSuccess: (res) => {
      qc.setQueryData(['schedules'], (old: { ok: true; readonly: boolean; now: string; schedules: typeof res.schedules } | undefined) =>
        old ? { ...old, schedules: res.schedules } : old,
      )
      void qc.invalidateQueries({ queryKey: ['schedules'] })
      setAdding(false)
      setErrMsg('')
    },
    onError: (err) => setErrMsg(err instanceof Error ? err.message : '创建失败'),
  })

  const toggleMut = useMutation({
    mutationFn: ({ id, enabled }: { id: string; enabled: boolean }) => api.updateSchedule(id, { enabled }),
    onSuccess: () => void qc.invalidateQueries({ queryKey: ['schedules'] }),
    onError: (err) => setErrMsg(err instanceof Error ? err.message : '更新失败'),
  })

  const deleteMut = useMutation({
    mutationFn: (id: string) => api.deleteSchedule(id),
    onSuccess: () => void qc.invalidateQueries({ queryKey: ['schedules'] }),
    onError: (err) => setErrMsg(err instanceof Error ? err.message : '删除失败'),
  })

  const runNowMut = useMutation({
    mutationFn: (id: string) => api.runScheduleNow(id),
    onSuccess: (res) => {
      void qc.invalidateQueries({ queryKey: ['schedules'] })
      if (!res.ok) setErrMsg(res.result?.message || '触发失败')
      else setErrMsg('')
    },
    onError: (err) => setErrMsg(err instanceof Error ? err.message : '触发失败'),
  })

  const submitAdd = () => {
    setErrMsg('')
    const planPart = buildPlanPayload(planPreset)
    const body: PatrolScheduleCreate = { kind, ...planPart }
    if (kind === 'daily') {
      body.time_of_day = timeOfDay.trim() || '04:05'
    } else if (kind === 'once') {
      body.run_at = onceTime.trim()
    } else {
      body.interval_minutes = Math.max(5, Math.min(1440, Number.parseInt(intervalMinutes, 10) || 120))
    }
    createMut.mutate(body)
  }

  return (
    <div className="rounded-xl border border-border/60 bg-muted/25 text-xs">
      <button
        type="button"
        aria-expanded={open}
        onClick={() => setOpen((v) => !v)}
        className="flex w-full cursor-pointer items-center justify-between gap-2 px-3 py-2 text-left transition-colors hover:bg-muted/45"
      >
        <span className="flex min-w-0 items-center gap-2">
          <Clock className="size-3.5 shrink-0 text-muted-foreground" />
          <span className="text-[13px] font-semibold whitespace-nowrap text-foreground">定时自动巡航</span>
        </span>
        <span className="flex shrink-0 items-center gap-1.5">
          {nextArmed ? (
            <span className="rounded-full bg-primary/15 px-2 py-0.5 text-[10px] font-medium text-primary tabular-nums">
              下次 {formatShortNext(nextArmed.next_run_at)}
            </span>
          ) : (
            <span className="rounded-full bg-muted px-2 py-0.5 text-[10px] text-muted-foreground">
              {schedules.length > 0 ? '已暂停' : '未设置'}
            </span>
          )}
          <ChevronDown className={`size-3.5 text-muted-foreground transition-transform ${open ? 'rotate-180' : ''}`} />
        </span>
      </button>

      {open && (
        <div className="space-y-2 border-t border-border/50 px-3 py-2.5">
          {errMsg && (
            <p role="alert" className="rounded-lg border border-destructive/30 bg-destructive/10 px-2 py-1 text-[11px] text-destructive">
              {errMsg}
            </p>
          )}

          {schedules.length === 0 && !adding && (
            <p className="text-[11px] text-muted-foreground">
              尚未设置定时任务。可在此新增，或直接在「AI 助手」里一句话预约。
            </p>
          )}

          {schedules.map((sch) => (
            <div
              key={sch.id}
              className="flex items-start justify-between gap-2 rounded-lg border border-border/50 bg-background/60 px-2.5 py-2"
            >
              <div className="min-w-0 flex-1 space-y-0.5">
                <div className="flex items-center gap-1.5">
                  <span className="truncate font-medium text-foreground">{sch.trigger_label}</span>
                  {sch.enabled && sch.next_run_at && (
                    <span className="shrink-0 text-[10px] text-primary tabular-nums">
                      · {formatShortNext(sch.next_run_at)}
                    </span>
                  )}
                </div>
                <div className="truncate text-[11px] text-muted-foreground">{sch.plan_label}</div>
                {sch.last_message && (
                  <div
                    className={`truncate text-[10px] ${
                      sch.last_status === 'error'
                        ? 'text-destructive'
                        : sch.last_status === 'triggered'
                          ? 'text-emerald-500'
                          : 'text-muted-foreground'
                    }`}
                    title={`${sch.last_run_at ?? ''} ${sch.last_message}`}
                  >
                    上次：{sch.last_message}
                  </div>
                )}
              </div>
              <div className="flex shrink-0 items-center gap-1 pt-0.5">
                <Checkbox
                  aria-label={`启用定时 ${sch.name}`}
                  checked={sch.enabled}
                  disabled={readonly || toggleMut.isPending}
                  onCheckedChange={(v) => toggleMut.mutate({ id: sch.id, enabled: v === true })}
                />
                <button
                  type="button"
                  title="立即触发一次"
                  aria-label="立即触发"
                  disabled={readonly || runNowMut.isPending}
                  onClick={() => runNowMut.mutate(sch.id)}
                  className="rounded p-1 text-muted-foreground hover:bg-muted hover:text-foreground disabled:opacity-40"
                >
                  <Play className="size-3" />
                </button>
                <button
                  type="button"
                  title="删除定时任务"
                  aria-label="删除定时任务"
                  disabled={readonly || deleteMut.isPending}
                  onClick={() => deleteMut.mutate(sch.id)}
                  className="rounded p-1 text-muted-foreground hover:bg-destructive/10 hover:text-destructive disabled:opacity-40"
                >
                  <Trash2 className="size-3" />
                </button>
              </div>
            </div>
          ))}

          {adding ? (
            <div className="space-y-2 rounded-lg border border-border/60 bg-background/80 p-2.5">
              <div className="grid grid-cols-2 gap-1.5">
                <Select
                  aria-label="定时类型"
                  className="h-7 text-[11px]"
                  value={kind}
                  onValueChange={(v) => setKind(v as ScheduleKind)}
                  options={KIND_OPTIONS}
                />
                {kind === 'daily' && (
                  <Input
                    type="time"
                    aria-label="每日时间"
                    className="h-7 font-mono text-[11px]"
                    value={timeOfDay}
                    onChange={(e) => setTimeOfDay(e.target.value)}
                  />
                )}
                {kind === 'once' && (
                  <Input
                    type="time"
                    aria-label="单次预约时间"
                    className="h-7 font-mono text-[11px]"
                    value={onceTime}
                    onChange={(e) => setOnceTime(e.target.value)}
                  />
                )}
                {kind === 'interval' && (
                  <div className="relative flex items-center">
                    <Input
                      type="number"
                      min={5}
                      max={1440}
                      aria-label="间隔分钟"
                      placeholder="5~1440"
                      className="h-7 pr-10 font-mono text-[11px]"
                      value={intervalMinutes}
                      onChange={(e) => setIntervalMinutes(e.target.value)}
                    />
                    <span className="pointer-events-none absolute right-2.5 text-[11px] text-muted-foreground">
                      分钟
                    </span>
                  </div>
                )}
              </div>
              <Select
                aria-label="执行路线计划"
                className="h-7 w-full text-[11px]"
                value={planPreset}
                onValueChange={(v) => setPlanPreset(v as PlanPreset)}
                options={PLAN_PRESET_OPTIONS}
              />
              <div className="flex justify-end gap-1.5">
                <Button size="sm" variant="ghost" className="h-7 px-2 text-[11px]" onClick={() => setAdding(false)}>
                  取消
                </Button>
                <Button size="sm" className="h-7 px-3 text-[11px]" disabled={readonly || createMut.isPending} onClick={submitAdd}>
                  保存
                </Button>
              </div>
            </div>
          ) : (
            <Button
              size="sm"
              variant="outline"
              className="h-7 w-full gap-1 text-[11px]"
              disabled={readonly}
              onClick={() => {
                setErrMsg('')
                setAdding(true)
              }}
            >
              <Plus className="size-3" />
              新增定时启动
            </Button>
          )}
        </div>
      )}
    </div>
  )
}
