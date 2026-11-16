import { useId } from 'react'
import { Input } from '@/components/ui/input'
import { numericKey, numericLabel, numericRange, parseNumeric, type NumericField } from '@/lib/numeric-edit'
import { useRouteDraft } from '@/stores/routeDraft'
import { cn } from '@/lib/utils'

/** 文本中间态不写回坐标；完整值在失焦/Enter提交，Esc恢复上次有效值。 */
export function WaypointNumber({
  pointId,
  field,
  value,
  className,
  label,
}: {
  pointId: string
  field: NumericField
  value: number
  className?: string
  label?: string
}) {
  const key = numericKey(pointId, field)
  const edit = useRouteDraft((state) => state.numericEdits[key])
  const text = edit?.text ?? String(value),
    parsed = parseNumeric(text, field),
    errorId = useId()
  const commit = () => useRouteDraft.getState().commitNumeric(key)
  const [low, high] = numericRange(field)
  return (
    <>
      <Input
        aria-label={label ?? (field === 'x' || field === 'y' ? `航点 ${field.toUpperCase()}` : numericLabel(field))}
        type="text"
        role="spinbutton"
        inputMode="decimal"
        data-waypoint-input={key}
        aria-valuemin={low}
        aria-valuemax={high}
        aria-valuenow={parsed.ok ? parsed.value : undefined}
        aria-valuetext={text}
        aria-invalid={!parsed.ok}
        aria-describedby={!parsed.ok ? errorId : undefined}
        title={
          !parsed.ok
            ? parsed.message
            : field === 'altitude_seconds'
              ? '−15～15秒；Enter提交，Esc取消输入'
              : field === 'landing_seconds'
                ? `退出飞行后等待落地的秒数（${low}～${high}）；Enter提交，Esc取消输入`
                : '世界坐标；Enter提交，Esc取消输入'
        }
        className={cn(
          'mt-1 h-7 min-w-0 px-2 font-mono text-xs tabular-nums aria-invalid:border-destructive',
          className,
        )}
        value={text}
        onChange={(event) => useRouteDraft.getState().stageNumeric(pointId, field, event.target.value)}
        onFocus={() => useRouteDraft.getState().beginEdit(key)}
        onBlur={() => {
          commit()
          useRouteDraft.getState().endEdit(key)
        }}
        onKeyDown={(event) => {
          if (event.nativeEvent.isComposing) return
          if (event.key === 'Enter') {
            event.preventDefault()
            if (commit()) {
              useRouteDraft.getState().endEdit(key)
              useRouteDraft.getState().beginEdit(key)
            }
          } else if (event.key === 'Escape') {
            event.preventDefault()
            event.stopPropagation()
            useRouteDraft.getState().cancelNumeric(key)
            useRouteDraft.getState().endEdit(key)
            useRouteDraft.getState().beginEdit(key)
          } else if (
            !event.ctrlKey &&
            !event.metaKey &&
            !event.altKey &&
            (event.key === 'ArrowUp' || event.key === 'ArrowDown')
          ) {
            event.preventDefault()
            const start = parsed.ok ? parsed.value : value
            const next =
              Math.round((start + (event.key === 'ArrowUp' ? 1 : -1) * (event.shiftKey ? 1 : 0.1)) * 1e10) / 1e10
            if (next >= low && next <= high) {
              useRouteDraft.getState().stageNumeric(pointId, field, String(next))
              commit()
            }
          }
        }}
      />
      {!parsed.ok && (
        <span id={errorId} className="sr-only">
          {parsed.message}
        </span>
      )}
    </>
  )
}
