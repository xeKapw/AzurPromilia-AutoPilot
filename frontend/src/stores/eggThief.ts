import { create } from 'zustand'
import { eggThiefPlanCurrent, eggThiefPlanUsable, type EggThiefCandidate, type EggThiefPlan } from '@/lib/egg-thief'
import { cycleStart } from '@/lib/refresh-cycle'

interface EggThiefUi {
  mapId: string
  cycle: number
  includeSuspected: boolean
  choices: Record<string, boolean>
  observedResults: Record<string, string>
  observeResults: (items: EggThiefCandidate[]) => void
  preview: EggThiefPlan | null
  previewSelection: string
  displayPlan: EggThiefPlan | null
  displayConsumed: boolean
  consumePreview: (preview: EggThiefPlan) => boolean
  generation: number
  scope: (mapId: string, cycle: number) => void
  setIncludeSuspected: (includeSuspected: boolean) => void
  choose: (choices: Record<string, boolean>) => void
  clearPreview: () => void
  setPreview: (preview: EggThiefPlan, selection: string, generation: number) => boolean
}
/** 本轮勾选与线路显示快照，既不持久化，也不进入用户线路库。 */
const emptyPlan = { preview: null, previewSelection: '', displayPlan: null, displayConsumed: false }
export const useEggThiefUi = create<EggThiefUi>((set, get) => ({
  mapId: '', cycle: 0, includeSuspected: false, choices: {}, observedResults: {}, ...emptyPlan, generation: 0,
  scope: (mapId, cycle) => {
    if (get().mapId === mapId && get().cycle === cycle) return
    set(state => ({ mapId, cycle, includeSuspected: false, choices: {}, observedResults: {}, ...emptyPlan, generation: state.generation + 1 }))
  },
  observeResults: items => {
    const state = get(), observedResults = { ...state.observedResults }, choices: Record<string, boolean> = {}
    let changed = false
    for (const item of items) {
      const identity = item.result ? JSON.stringify([item.result.attempt_id, item.result.updated_at, item.result.status]) : ''
      const previous = observedResults[item.target_id]
      if (previous === identity) continue
      observedResults[item.target_id] = identity
      changed = true
      // 首次读取沿用默认选择；只有新落地的尝试撤选，切页返回也不覆盖显式重试。
      if (previous !== undefined && identity) choices[item.target_id] = false
    }
    if (!changed) return
    set({ observedResults })
    if (Object.keys(choices).length) set(current => ({
      choices: { ...current.choices, ...choices }, preview: null, previewSelection: '',
      // 新结果只撤选已尝试目标，保留已启动的整轮线路供运行中和结束后对照。
      ...(!current.displayConsumed ? { displayPlan: null } : {}), generation: current.generation + 1,
    }))
  },
  setIncludeSuspected: includeSuspected => set(state => ({ includeSuspected, ...emptyPlan, generation: state.generation + 1 })),
  choose: choices => set(state => ({ choices: { ...state.choices, ...choices }, ...emptyPlan, generation: state.generation + 1 })),
  clearPreview: () => set(state => ({ ...emptyPlan, generation: state.generation + 1 })),
  consumePreview: preview => {
    const state = get()
    if (state.preview !== preview || state.cycle !== cycleStart() || !eggThiefPlanUsable(preview, state.mapId, state.cycle)) return false
    set({ preview: null, previewSelection: '', displayPlan: preview, displayConsumed: true, generation: state.generation + 1 })
    return true
  },
  setPreview: (preview, previewSelection, generation) => {
    const state = get()
    if (state.generation !== generation || state.cycle !== cycleStart() ||
        !eggThiefPlanCurrent(preview, state.mapId, state.cycle)) return false
    set({ preview, previewSelection, displayPlan: preview, displayConsumed: false })
    return true
  },
}))
