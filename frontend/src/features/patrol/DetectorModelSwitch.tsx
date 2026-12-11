import { useQueryClient } from '@tanstack/react-query'
import { Select } from '@/components/ui/select'
import { useSpecialIconModel, useUiPreferencesSet } from '@/lib/queries'
import type { SpecialIconModelId } from '@/lib/types'

const MODEL_OPTIONS: { value: SpecialIconModelId; label: string }[] = [
  { value: 'existing', label: '默认（老版本）' },
  { value: 'experimental_int8', label: '新-int8 · v4（性能优先）' },
  { value: 'experimental', label: '新-fp32 · v4（质量优先）' },
]

/** 识别模型切换：实验模型 IR 缺失或加载失败时明确显示回退现有模型。 */
export function DetectorModelSwitch({ locked }: { locked: boolean }) {
  const query = useSpecialIconModel()
  const write = useUiPreferencesSet()
  const qc = useQueryClient()
  const status = query.data
  const selected: SpecialIconModelId = status?.selected ?? 'existing'
  const effective: SpecialIconModelId = status?.effective ?? 'existing'
  const disabled = locked || query.isPending || write.isPending
  const fallback = status !== undefined && selected !== 'existing' && effective === 'existing'

  const change = (value: string) => {
    if (!MODEL_OPTIONS.some((option) => option.value === value) || value === selected) return
    write.mutate({ special_icon_model: value as SpecialIconModelId }, {
      onSuccess: () => { void qc.invalidateQueries({ queryKey: ['special-icon-model'] }) },
    })
  }

  return (
    <section aria-label="小地图识别模型" className="rounded-xl border border-border/60 bg-muted/25 px-3 py-2.5">
      <div className="flex items-center justify-between gap-3">
        <span className="flex-1 whitespace-nowrap text-[13px] font-semibold text-foreground">小地图识别模型</span>
        <Select
          aria-label="小地图识别模型"
          className="h-8 w-56 shrink-0 text-[13px]"
          value={selected}
          onValueChange={change}
          disabled={disabled}
          options={MODEL_OPTIONS}
        />
      </div>
      {fallback && (
        <p role="status" className="mt-1.5 rounded-lg border border-warning/25 bg-warning/[0.06] px-2.5 py-1.5 text-[11px] text-warning">
          实验模型未就绪，当前回退现有模型
        </p>
      )}
      {locked && <p className="mt-1.5 text-[11px] text-muted-foreground">巡航运行中不可切换</p>}
      {query.error && <p role="alert" className="mt-1.5 text-[11px] text-warning">识别模型状态读取失败，请刷新页面重试。</p>}
      {write.error && <p role="alert" className="mt-1.5 text-[11px] text-destructive">切换失败：{write.error.message}</p>}
    </section>
  )
}
