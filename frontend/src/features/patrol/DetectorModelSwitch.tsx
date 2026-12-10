import { useQueryClient } from '@tanstack/react-query'
import { Badge } from '@/components/ui/badge'
import { Segmented } from '@/components/ui/segmented'
import { useSpecialIconModel, useUiPreferencesSet } from '@/lib/queries'
import type { SpecialIconModelId } from '@/lib/types'

/** 识别模型切换：实验模型 IR 缺失或加载失败时明确显示回退现有模型。 */
export function DetectorModelSwitch({ locked }: { locked: boolean }) {
  const query = useSpecialIconModel()
  const write = useUiPreferencesSet()
  const qc = useQueryClient()
  const status = query.data
  const selected: SpecialIconModelId = status?.selected ?? 'existing'
  const effective: SpecialIconModelId = status?.effective ?? 'existing'
  const effectiveLabel = status?.options.find((option) => option.id === effective)?.label ?? '现有模型'
  const effectiveDetail = status?.options.find((option) => option.id === effective)?.detail ?? ''
  const detail = effectiveDetail ? ` · ${effectiveDetail}` : ''
  const disabled = locked || query.isPending || write.isPending
  const fallback = status !== undefined && selected !== 'existing' && effective === 'existing'

  const change = (value: string) => {
    if ((value !== 'existing' && value !== 'experimental' && value !== 'experimental_int8')
      || value === selected) return
    write.mutate({ special_icon_model: value }, {
      onSuccess: () => { void qc.invalidateQueries({ queryKey: ['special-icon-model'] }) },
    })
  }

  return (
    <section aria-label="识别模型" className="mb-3 rounded-xl border border-border/60 bg-muted/25 px-3 py-2.5">
      <div className="flex items-center justify-between gap-2">
        <span className="text-xs font-medium text-foreground">识别模型</span>
        <span className="text-[11px] text-muted-foreground">{query.isPending ? '读取中…' : ''}</span>
      </div>
      <Segmented
        aria-label="识别模型"
        className="mt-2"
        value={selected}
        onValueChange={change}
        options={[
          { value: 'existing', label: '现有模型', hint: '12,028 参数 · 46KB', disabled },
          {
            value: 'experimental',
            label: (
              <span className="inline-flex items-center gap-1.5">
                新训练模型
                <Badge tone="warning" className="px-1.5 py-0 text-[10px]">实验型</Badge>
              </span>
            ),
            hint: '21,443,847 参数 · 82MB · 多尺度',
            disabled,
          },
          {
            value: 'experimental_int8',
            label: (
              <span className="inline-flex items-center gap-1.5">
                INT8 量化版
                <Badge tone="warning" className="px-1.5 py-0 text-[10px]">实验型</Badge>
              </span>
            ),
            hint: '21,443,847 参数 · 约21MB · 多尺度',
            disabled,
          },
        ]}
      />
      <p className="mt-2 text-[11px] text-muted-foreground">
        当前生效模型：<span className="text-foreground">{effectiveLabel}</span>{detail}
      </p>
      {fallback && (
        <p role="status" className="mt-1.5 rounded-lg border border-warning/25 bg-warning/[0.06] px-2.5 py-1.5 text-[11px] text-warning">
          实验模型未就绪，当前回退现有模型
        </p>
      )}
      <p className="mt-1.5 text-[11px] text-muted-foreground">
        INT8 量化版体积更小（约21MB）、CPU 推理更快，精度与新训练模型基本一致。
      </p>
      {locked && <p className="mt-1.5 text-[11px] text-muted-foreground">巡航运行中，停止后可切换识别模型。</p>}
      {query.error && <p role="alert" className="mt-1.5 text-[11px] text-warning">识别模型状态读取失败，请刷新页面重试。</p>}
      {write.error && <p role="alert" className="mt-1.5 text-[11px] text-destructive">切换失败：{write.error.message}</p>}
    </section>
  )
}
