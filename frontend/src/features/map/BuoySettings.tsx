import { Select } from '@/components/ui/select'
import { Tip } from '@/components/ui/tooltip'
import { isTaskActive } from '@/lib/patrol-state'
import { useHealth, useUiPreferences, useUiPreferencesSet } from '@/lib/queries'
import { useEngine } from '@/stores/engine'
import { useUi } from '@/stores/ui'

/** 巡航设置气泡里的常驻YOLO开关与识别参数；未开启时只显示开关一行。 */
export function BuoySettings() {
  const query = useUiPreferences()
  const write = useUiPreferencesSet()
  const health = useHealth()
  const on = useUi((s) => s.persistentBuoy)
  const interval = useUi((s) => s.persistentBuoyInterval)
  const maxLines = useUi((s) => s.persistentBuoyMaxLines)
  const active = useEngine((s) => isTaskActive(s.snapshot) || s.snapshot.recording_active === true)
  const connected = useEngine((s) => s.connected)
  const disabled = active || write.isPending || !connected || !health.data || !query.data
  return (
    <div className="flex min-w-0 flex-col gap-3" aria-label="常驻YOLO设置">
      <div className="flex items-center justify-between gap-3">
        <Tip
          content="不跑线路时也持续识别 3D 浮标（距离文字锚点法）并在游戏画面左下角显示；只显示，不参与移动"
          side="top"
        >
          <span className="cursor-default whitespace-nowrap text-xs font-medium text-foreground">常驻YOLO</span>
        </Tip>
        <button
          type="button"
          aria-label="常驻YOLO"
          aria-pressed={on}
          disabled={disabled}
          onClick={() => write.mutate({ persistent_buoy: !on })}
          className={`shrink-0 cursor-pointer rounded-md border px-2 py-0.5 text-[11px] font-medium transition-colors disabled:cursor-not-allowed disabled:opacity-50 ${
            on
              ? 'border-emerald-500/45 bg-emerald-500/20 text-emerald-700 dark:text-emerald-400'
              : 'border-transparent bg-transparent text-foreground hover:bg-muted'
          }`}
        >
          {on ? '开' : '关'}
        </button>
      </div>
      {on && (
        <>
          <div className="flex items-center justify-between gap-3">
            <Tip content="常驻YOLO 多久识别一次，越短越费 CPU" side="top">
              <span className="cursor-default whitespace-nowrap text-xs font-medium text-foreground">识别间隔</span>
            </Tip>
            <Select
              aria-label="常驻YOLO识别间隔"
              className="h-8 w-32 shrink-0 text-xs"
              value={String(interval)}
              disabled={disabled}
              onValueChange={(val) => write.mutate({ persistent_buoy_interval: Number(val) as 0.5 | 1 | 2 })}
              options={[
                { value: '0.5', label: '0.5s' },
                { value: '1', label: '1s' },
                { value: '2', label: '2s' },
              ]}
            />
          </div>
          <div className="flex items-center justify-between gap-3">
            <Tip content="同时显示几个浮标" side="top">
              <span className="cursor-default whitespace-nowrap text-xs font-medium text-foreground">显示条数</span>
            </Tip>
            <Select
              aria-label="常驻YOLO显示条数"
              className="h-8 w-32 shrink-0 text-xs"
              value={String(maxLines)}
              disabled={disabled}
              onValueChange={(val) => write.mutate({ persistent_buoy_max_lines: Number(val) as 1 | 2 | 3 })}
              options={[
                { value: '1', label: '1条' },
                { value: '2', label: '2条' },
                { value: '3', label: '3条' },
              ]}
            />
          </div>
        </>
      )}
      {write.error && (
        <p role="alert" className="text-[11px] text-destructive">
          {write.error.message}
        </p>
      )}
    </div>
  )
}
