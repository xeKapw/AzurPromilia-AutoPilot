import { useState } from 'react'
import { SlidersHorizontal } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Select } from '@/components/ui/select'
import { Popover, PopoverContent, PopoverTrigger } from '@/components/ui/popover'
import type { MapGeometry } from '@/lib/types'
import { useRouteDraft } from '@/stores/routeDraft'

/** 次要新增工具不挤占时间线；显式提交后关闭浮层并就地选中新点。 */
export function WaypointTools({ geometry, disabled = false }: { geometry?: MapGeometry; disabled?: boolean }) {
  const draft = useRouteDraft()
  const [open, setOpen] = useState(false)
  const [anchor, setAnchor] = useState('')
  const [x, setX] = useState('')
  const [y, setY] = useState('')
  const [error, setError] = useState('')
  const anchors = [
    ...(geometry?.teleports ?? []).map((point) => ({ ...point, name: `TP · ${point.name}` })),
    ...(geometry?.bosses ?? []).map((point) => ({ ...point, name: `Boss · ${point.name}` })),
  ]
  const add = (afterSelected: boolean) => {
    if (disabled || draft.saving) return
    if (!x.trim() || !y.trim() || !draft.insertPoint({ x: Number(x), y: Number(y) }, afterSelected)) {
      setError('请输入有效的有限世界坐标（X / Y）。')
      return
    }
    setError('')
    setOpen(false)
  }
  return (
    <Popover open={open} onOpenChange={setOpen}>
      <PopoverTrigger asChild>
        <Button
          size="icon-sm"
          variant="outline"
          aria-label="更多地图工具"
          title="设置首点 / 精确坐标新增"
          disabled={disabled || !draft.route}
        >
          <SlidersHorizontal />
        </Button>
      </PopoverTrigger>
      <PopoverContent side="top" aria-label="起点与精确加点" className="max-h-[70vh] w-[360px] overflow-y-auto">
        <h2 className="mb-3 text-sm font-semibold">起点与精确加点</h2>
        <fieldset disabled={disabled || draft.saving} className="space-y-3">
          <p className="text-xs text-muted-foreground">从本图 TP / Boss 设定首点；只修改草稿，原有航点保留。</p>
          <div className="flex gap-2">
            <Select
              aria-label="TP或Boss起点"
              className="min-w-0 flex-1"
              value={anchor}
              placeholder="选择本图起点"
              onValueChange={setAnchor}
              options={anchors.map((point, index) => ({ value: String(index), label: point.name }))}
            />
            <Button
              size="sm"
              variant="outline"
              disabled={!anchors[Number(anchor)] || anchor === ''}
              onClick={() => {
                draft.setStart(anchors[Number(anchor)])
                setOpen(false)
              }}
            >
              设为首点
            </Button>
          </div>
          <div className="border-t pt-3">
            <p className="mb-2 text-xs text-muted-foreground">新增航点坐标（不是修改当前点）</p>
            <div className="grid grid-cols-2 gap-2">
              <Input
                aria-label="新增航点X"
                type="number"
                step="any"
                placeholder="世界 X"
                value={x}
                onChange={(event) => setX(event.target.value)}
              />
              <Input
                aria-label="新增航点Y"
                type="number"
                step="any"
                placeholder="世界 Y"
                value={y}
                onChange={(event) => setY(event.target.value)}
              />
            </div>
            <div className="mt-2 flex gap-2">
              <Button size="sm" variant="outline" onClick={() => add(false)}>
                追加航点
              </Button>
              <Button size="sm" variant="outline" disabled={!draft.selected} onClick={() => add(true)}>
                选中后插入
              </Button>
            </div>
          </div>
          {error && (
            <p role="alert" className="text-xs text-destructive">
              {error}
            </p>
          )}
        </fieldset>
      </PopoverContent>
    </Popover>
  )
}
