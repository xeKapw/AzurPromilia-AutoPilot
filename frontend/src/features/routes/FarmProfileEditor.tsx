import { useState } from 'react'
import { SlidersHorizontal, Sparkles, Swords } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Segmented } from '@/components/ui/segmented'
import { useRouteWrite } from '@/lib/queries'
import type { FarmProfile, Route } from '@/lib/types'
import { useRouteDraft } from '@/stores/routeDraft'
import { useUi } from '@/stores/ui'
import { RotationEditorModal } from './RotationEditorModal'

export const DEFAULT_FARM_PROFILE: FarmProfile = {
  purpose: 'shiny',
  loop_mode: 'once',
  loop_value: 1,
  roam_shape: 'zone',
  fence_radius_m: 25,
  actions: ['2', 'e', 'r', '1', 'q', 'e', 'lmb', 'lmb', 'lmb', 'r', '3', 'e', '1'],
  target_name: '',
  refresh_interval_s: 0,
  refresh_keys: ['1', '2', '3'],
  suspected_action: 'pause',
  rotation_name: '3人速切轴',
  char_roles: { '1': '主C', '2': '辅助', '3': '副C' },
}

export function FarmProfileEditor({ route, disabled }: { route: Route; disabled?: boolean }) {
  const draft = useRouteDraft()
  const mid = useUi((s) => s.mapId)
  const write = useRouteWrite(mid)
  const [modalOpen, setModalOpen] = useState(false)
  const fp = route.farm_profile
  if (!fp) return null

  const patch = (updater: (next: FarmProfile) => void, groupKey?: string) => {
    draft.edit((r) => {
      const next: FarmProfile = {
        ...DEFAULT_FARM_PROFILE,
        ...(r.farm_profile ?? {}),
        actions: [...(r.farm_profile?.actions ?? DEFAULT_FARM_PROFILE.actions)],
        refresh_keys: [...(r.farm_profile?.refresh_keys ?? DEFAULT_FARM_PROFILE.refresh_keys)],
      }
      updater(next)
      r.farm_profile = next
    }, groupKey)
  }

  const isShiny = fp.purpose === 'shiny'
  const zoneCount = route.waypoints.slice(1).filter((w) => (w.farm_fence_radius_m ?? 0) > 0 || (w.farm_seconds ?? 0) > 0).length

  return (
    <>
      <div className="shrink-0 space-y-2 border-b bg-muted/15 px-3 py-2 text-xs">
        <div className="flex items-center justify-between gap-1.5">
          <span className="inline-flex items-center gap-1.5 font-medium text-foreground">
            {isShiny ? <Sparkles className="size-3.5 text-amber-500" /> : <Swords className="size-3.5 text-orange-500" />}
            <span>{isShiny ? '刷闪工作站' : '刷怪工作站'}</span>
            <span className="rounded bg-muted px-1.5 py-px text-[10px] font-normal text-muted-foreground">
              {zoneCount > 0 ? `${zoneCount} 个围栏据点` : '未设单点围栏'}
            </span>
          </span>
          <Segmented
            aria-label="用途模式"
            className="w-fit [&_button]:h-6 [&_button]:px-2 [&_button]:text-[11px]"
            value={fp.purpose}
            onValueChange={(v) => patch((next) => { next.purpose = v === 'farm' ? 'farm' : 'shiny' })}
            options={[
              { value: 'shiny', label: '刷闪' },
              { value: 'farm', label: '纯刷怪' },
            ]}
          />
        </div>

        <fieldset disabled={disabled} className="space-y-1.5">
          <div className="flex items-center gap-1.5">
            <Segmented
              aria-label="单线循环方式"
              className="flex-1 [&_button]:h-6 [&_button]:px-1.5 [&_button]:text-[11px]"
              value={fp.loop_mode}
              onValueChange={(v) =>
                patch((next) => {
                  next.loop_mode = v === 'once' || v === 'rounds' || v === 'minutes' ? v : 'infinite'
                })
              }
              options={[
                { value: 'once', label: '单程交棒' },
                { value: 'rounds', label: '多轮' },
                { value: 'minutes', label: '定时' },
                { value: 'infinite', label: '无限' },
              ]}
            />
            {(fp.loop_mode === 'rounds' || fp.loop_mode === 'minutes') && (
              <Input
                type="number"
                aria-label="循环数值"
                min={1}
                max={1440}
                className="h-6 w-14 px-1 text-center font-mono text-xs"
                value={fp.loop_value}
                onChange={(e) => {
                  const n = Math.max(1, Math.min(1440, Math.round(Number(e.target.value) || 1)))
                  patch((next) => { next.loop_value = n }, 'farm:loop_value')
                }}
              />
            )}
          </div>

          <div className="flex items-center gap-2 rounded-lg border bg-background/50 px-2.5 py-1">
            <span className="shrink-0 text-[11px] text-muted-foreground">默认围栏</span>
            <input
              type="range"
              aria-label="默认电子围栏半径"
              min={10}
              max={120}
              step={1}
              value={fp.fence_radius_m}
              onChange={(e) => {
                const n = Math.max(10, Math.min(120, Number(e.target.value) || 25))
                patch((next) => { next.fence_radius_m = n }, 'farm:fence')
              }}
              className="h-1.5 flex-1 cursor-pointer accent-amber-500"
            />
            <span className="w-8 shrink-0 text-right font-mono text-[11px] text-foreground">{fp.fence_radius_m}m</span>
            {zoneCount > 0 && (
              <Button
                type="button"
                size="sm"
                variant="ghost"
                className="h-5 shrink-0 px-1.5 text-[10px] text-amber-600 dark:text-amber-400"
                onClick={() =>
                  draft.edit((r) => {
                    const rad = r.farm_profile?.fence_radius_m ?? fp.fence_radius_m
                    r.waypoints.forEach((w, idx) => {
                      if (idx > 0 && ((w.farm_fence_radius_m ?? 0) > 0 || (w.farm_seconds ?? 0) > 0)) {
                        w.farm_fence_radius_m = rad
                      }
                    })
                  })
                }
              >
                同步各点
              </Button>
            )}
          </div>

          <div className="flex items-center justify-between gap-2 rounded-lg border bg-background/70 px-2.5 py-1.5">
            <div className="min-w-0">
              <div className="truncate font-medium text-foreground">
                打轴：{fp.rotation_name || '自定义轴'} · {fp.actions.length} 步
              </div>
              <div className="truncate text-[10px] text-muted-foreground">
                点下方任意航点可单独开启电子围栏与驻留时长
              </div>
            </div>
            <Button
              type="button"
              size="sm"
              variant="outline"
              className="h-7 shrink-0 gap-1 px-2 text-[11px]"
              onClick={() => setModalOpen(true)}
            >
              <SlidersHorizontal className="size-3" />
              编辑打轴
            </Button>
          </div>
        </fieldset>
      </div>

      {modalOpen && (
        <RotationEditorModal
          open={modalOpen}
          profile={fp}
          onClose={() => setModalOpen(false)}
          onApply={(next) => {
            draft.edit((r) => { r.farm_profile = next })
            const updated = useRouteDraft.getState().route
            if (updated && updated.waypoints.length >= 2) {
              void write.mutateAsync({ action: 'save', route: updated }).then((res) => {
                const saved = res?.route_store?.routes.find((r) => r.id === updated.id)
                if (res?.ok && saved) draft.install(saved)
              }).catch(() => {})
            }
          }}
        />
      )}
    </>
  )
}
