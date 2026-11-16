import { numericKey, numericValue, parseNumeric, type NumericEdit, type NumericField } from '@/lib/numeric-edit'
import { confirmAction, showMessage } from '@/lib/dialogs'
import { create } from 'zustand'
import type { NamedPoint, Route, RouteValidation } from '@/lib/types'

export type MapTool = 'browse' | 'drag' | 'add' | 'insert'

interface RouteDraftState {
  route: Route | null
  baseline: string
  dirty: boolean
  selected: string | null
  selectionRevision: number
  validation: RouteValidation | null
  setValidation: (validation: RouteValidation) => boolean
  clearValidation: () => void
  numericEdits: Record<string, NumericEdit>
  stageNumeric: (pointId: string, field: NumericField, text: string) => void
  commitNumeric: (key?: string) => boolean
  cancelNumeric: (key?: string) => void
  adding: boolean
  mapEditing: boolean
  inserting: boolean
  setInserting: (on: boolean) => void
  saving: boolean
  future: Route[]
  futureSelection: (string | null)[]
  activeEdit: { key: string; token: string } | null
  historyGroup: string | null
  beginEdit: (key: string) => void
  endEdit: (key: string) => void
  history: Route[]
  selectionHistory: (string | null)[]
  setMapTool: (tool: MapTool) => void
  install: (route: Route, dirty?: boolean) => void
  edit: (change: (route: Route) => void, groupKey?: string) => void
  select: (id: string | null) => void
  setAdding: (on: boolean) => void
  setMapEditing: (on: boolean) => void
  insertPoint: (
    point: { x: number; y: number; name?: string },
    afterSelected?: boolean,
    beforeIndex?: number,
  ) => boolean
  insertBetween: (beforeIndex: number) => boolean
  setLegMode: (id: string, ground: boolean) => void
  setAllLegs: (ground: boolean) => void
  setStart: (point: NamedPoint) => void
  clearPoints: () => void
  setSaving: (on: boolean) => void
  undo: () => void
  redo: () => void
  removeSelected: () => void
  clear: () => void
}
const modelDirty = (route: Route | null, baseline: string) => !!route && JSON.stringify(route) !== baseline
export function numericProblems(edits: Record<string, NumericEdit>) {
  return Object.entries(edits).flatMap(([key, edit]) => {
    const result = parseNumeric(edit.text, edit.field)
    return result.ok ? [] : [{ key, ...edit, message: result.message }]
  })
}
export const newId = (prefix: string) => `${prefix}-${crypto.randomUUID()}`
export const useRouteDraft = create<RouteDraftState>((set, get) => ({
  route: null,
  baseline: '',
  dirty: false,
  selected: null,
  selectionRevision: 0,
  numericEdits: {},
  validation: null,
  adding: false,
  mapEditing: false,
  inserting: false,
  saving: false,
  history: [],
  future: [],
  futureSelection: [],
  activeEdit: null,
  historyGroup: null,
  selectionHistory: [],
  install: (route, dirty = false) =>
    set({
      route: structuredClone(route),
      baseline: dirty ? '' : JSON.stringify(route),
      dirty,
      selected: route.waypoints[0]?.id ?? null,
      selectionRevision: get().selectionRevision + 1,
      adding: false,
      mapEditing: false,
      inserting: false,
      history: [],
      future: [],
      futureSelection: [],
      activeEdit: null,
      historyGroup: null,
      selectionHistory: [],
      numericEdits: {},
      validation: null,
    }),
  clearValidation: () => set({ validation: null }),
  setValidation: (validation) => {
    if (JSON.stringify(get().route) !== validation.fingerprint) return false
    set({ validation })
    return true
  },
  beginEdit: (key) => {
    if (!get().saving) set({ activeEdit: { key, token: newId('edit') } })
  },
  endEdit: (key) => {
    const state = get()
    if (state.activeEdit?.key !== key) return
    const noChange =
      state.historyGroup === state.activeEdit.token &&
      JSON.stringify(state.route) === JSON.stringify(state.history.at(-1))
    set({
      activeEdit: null,
      historyGroup: null,
      ...(noChange
        ? { history: state.history.slice(0, -1), selectionHistory: state.selectionHistory.slice(0, -1) }
        : {}),
    })
  },
  edit: (change, groupKey) => {
    const state = get()
    if (!state.route || state.saving) return
    const route = structuredClone(state.route)
    change(route)
    const next = JSON.stringify(route)
    if (next === JSON.stringify(state.route)) return
    const numericEdits = Object.fromEntries(
      Object.entries(state.numericEdits).filter(([, edit]) =>
        route.waypoints.some((point) => point.id === edit.pointId),
      ),
    )
    const group = groupKey && state.activeEdit?.key === groupKey ? state.activeEdit.token : null
    const coalesce = !!group && state.historyGroup === group
    set({
      route,
      validation: null,
      numericEdits,
      history: coalesce ? state.history : [...state.history, state.route].slice(-50),
      selectionHistory: coalesce ? state.selectionHistory : [...state.selectionHistory, state.selected].slice(-50),
      historyGroup: group,
      future: [],
      futureSelection: [],
      dirty: next !== state.baseline || Object.keys(numericEdits).length > 0,
    })
  },
  stageNumeric: (pointId, field, text) => {
    const state = get(),
      point = state.route?.waypoints.find((item) => item.id === pointId)
    if (!point || state.saving) return
    const key = numericKey(pointId, field),
      numericEdits = { ...state.numericEdits }
    if (text === String(numericValue(point, field))) delete numericEdits[key]
    else numericEdits[key] = { pointId, field, text }
    set({ numericEdits, dirty: modelDirty(state.route, state.baseline) || Object.keys(numericEdits).length > 0 })
  },
  commitNumeric: (key) => {
    const state = get()
    if (state.saving) return false
    const entries = Object.entries(state.numericEdits).filter(([id]) => key === undefined || key === id)
    if (entries.some(([, edit]) => !parseNumeric(edit.text, edit.field).ok)) return false
    if (!entries.length) return true
    state.edit(
      (route) => {
        for (const [, edit] of entries) {
          const point = route.waypoints.find((item) => item.id === edit.pointId),
            parsed = parseNumeric(edit.text, edit.field)
          if (point && parsed.ok) point[edit.field] = parsed.value
        }
      },
      entries.length === 1 ? entries[0][0] : undefined,
    )
    const numericEdits = { ...get().numericEdits }
    for (const [id] of entries) delete numericEdits[id]
    set({ numericEdits, dirty: modelDirty(get().route, get().baseline) || Object.keys(numericEdits).length > 0 })
    return true
  },
  cancelNumeric: (key) => {
    const state = get()
    if (state.saving) return
    const numericEdits = { ...state.numericEdits }
    if (key === undefined) Object.keys(numericEdits).forEach((id) => delete numericEdits[id])
    else delete numericEdits[key]
    set({ numericEdits, dirty: modelDirty(state.route, state.baseline) || Object.keys(numericEdits).length > 0 })
  },
  select: (selected) => {
    if (!get().saving) set({ selected, selectionRevision: get().selectionRevision + 1 })
  },
  setMapTool: (tool) => {
    const state = get()
    if (state.saving || !state.route || (tool === 'insert' && state.route.waypoints.length < 2)) return
    set({ mapEditing: tool !== 'browse', adding: tool === 'add', inserting: tool === 'insert' })
  },
  setAdding: (adding) => set({ adding, inserting: false, mapEditing: adding || get().mapEditing }),
  setMapEditing: (mapEditing) =>
    set({ mapEditing, adding: mapEditing && get().adding, inserting: mapEditing && get().inserting }),
  setInserting: (inserting) => set({ inserting, adding: false, mapEditing: inserting || get().mapEditing }),
  insertPoint: (point, afterSelected = false, beforeIndex) => {
    const state = get()
    if (
      !state.route ||
      state.saving ||
      !Number.isFinite(point.x) ||
      !Number.isFinite(point.y) ||
      Math.abs(point.x) > 1e12 ||
      Math.abs(point.y) > 1e12 ||
      (beforeIndex !== undefined &&
        (!Number.isInteger(beforeIndex) || beforeIndex < 1 || beforeIndex >= state.route.waypoints.length))
    )
      return false
    const id = newId('wp')
    state.edit((route) => {
      const index = afterSelected ? route.waypoints.findIndex((waypoint) => waypoint.id === state.selected) : -1
      const at = beforeIndex ?? (index < 0 ? route.waypoints.length : index + 1)
      const ground = beforeIndex !== undefined ? route.waypoints[beforeIndex].ground_arrival : false
      route.waypoints.splice(at, 0, {
        id,
        x: point.x,
        y: point.y,
        name: point.name ?? '',
        must_reach: false,
        altitude_seconds: 0,
        ground_arrival: ground,
        landing_seconds: 0,
      })
    })
    set({ selected: id })
    return true
  },
  insertBetween: (beforeIndex) => {
    const state = get()
    if (
      !state.route ||
      state.saving ||
      !Number.isInteger(beforeIndex) ||
      beforeIndex < 1 ||
      beforeIndex >= state.route.waypoints.length
    )
      return false
    const a = state.route.waypoints[beforeIndex - 1],
      b = state.route.waypoints[beforeIndex]
    return state.insertPoint({ x: a.x + (b.x - a.x) / 2, y: a.y + (b.y - a.y) / 2 }, false, beforeIndex)
  },
  setLegMode: (id, ground) => {
    get().edit((route) => {
      const index = route.waypoints.findIndex((point) => point.id === id)
      if (index > 0) route.waypoints[index].ground_arrival = ground
    })
  },
  setAllLegs: (ground) => {
    get().edit((route) => {
      for (const point of route.waypoints.slice(1)) point.ground_arrival = ground
    })
  },
  setStart: (point) => {
    const state = get()
    if (!state.route || state.saving || !Number.isFinite(point.x) || !Number.isFinite(point.y)) return
    let id = state.route.waypoints[0]?.id ?? newId('wp')
    state.edit((route) => {
      const first = route.waypoints[0]
      if (first && first.x === point.x && first.y === point.y) {
        first.name = point.name
        first.must_reach = true
      } else {
        id = newId('wp')
        route.waypoints.unshift({
          ...point,
          id,
          must_reach: true,
          altitude_seconds: 0,
          ground_arrival: false,
          landing_seconds: 0,
        })
      }
    })
    set({ selected: id, selectionRevision: get().selectionRevision + 1 })
  },
  clearPoints: () => {
    const state = get()
    if (state.saving) return
    state.edit((route) => {
      route.waypoints = []
    })
    set({ selected: null, adding: false, inserting: false })
  },
  setSaving: (saving) => set({ saving, ...(saving ? { activeEdit: null, historyGroup: null } : {}) }),
  undo: () => {
    const state = get()
    if (state.saving) return
    if (Object.keys(state.numericEdits).length) {
      state.cancelNumeric()
      set({ activeEdit: null, historyGroup: null })
      return
    }
    const route = state.history.at(-1)
    if (!route || !state.route) return
    const selected = state.selectionHistory.at(-1)
    set({
      route,
      validation: null,
      history: state.history.slice(0, -1),
      selectionHistory: state.selectionHistory.slice(0, -1),
      future: [...state.future, state.route].slice(-50),
      futureSelection: [...state.futureSelection, state.selected].slice(-50),
      activeEdit: null,
      historyGroup: null,
      inserting: state.inserting && route.waypoints.length >= 2,
      dirty: modelDirty(route, state.baseline),
      selectionRevision: state.selectionRevision + 1,
      selected: route.waypoints.some((point) => point.id === selected)
        ? (selected ?? null)
        : (route.waypoints[0]?.id ?? null),
    })
  },
  redo: () => {
    const state = get(),
      route = state.future.at(-1)
    if (state.saving || !route || !state.route || Object.keys(state.numericEdits).length) return
    const selected = state.futureSelection.at(-1)
    set({
      route,
      validation: null,
      future: state.future.slice(0, -1),
      futureSelection: state.futureSelection.slice(0, -1),
      history: [...state.history, state.route].slice(-50),
      selectionHistory: [...state.selectionHistory, state.selected].slice(-50),
      activeEdit: null,
      historyGroup: null,
      inserting: state.inserting && route.waypoints.length >= 2,
      dirty: modelDirty(route, state.baseline),
      selectionRevision: state.selectionRevision + 1,
      selected: route.waypoints.some((point) => point.id === selected)
        ? (selected ?? null)
        : (route.waypoints[0]?.id ?? null),
    })
  },
  removeSelected: () => {
    const state = get()
    const index = state.route?.waypoints.findIndex((point) => point.id === state.selected) ?? -1
    if (state.saving || index < 0) return
    state.edit((route) => {
      route.waypoints.splice(index, 1)
    })
    const points = get().route?.waypoints ?? []
    set({
      selected: points[Math.min(index, points.length - 1)]?.id ?? null,
      inserting: state.inserting && points.length >= 2,
    })
  },
  clear: () =>
    set({
      route: null,
      baseline: '',
      dirty: false,
      selected: null,
      adding: false,
      mapEditing: false,
      inserting: false,
      history: [],
      future: [],
      futureSelection: [],
      activeEdit: null,
      historyGroup: null,
      selectionHistory: [],
      numericEdits: {},
      validation: null,
    }),
}))

/** 所有切页、切地图、切航线都走同一个丢弃确认，草稿绝不自动写盘。 */
export async function confirmRouteLeave(discard = true) {
  const state = useRouteDraft.getState()
  if (state.saving) {
    await showMessage('正在保存航线，请等待完成。')
    return false
  }
  if (state.dirty && !(await confirmAction('当前航线有未保存修改，确认丢弃？', { confirmText: '丢弃修改' })))
    return false
  // 等待期间若状态已被其他提交替换，不能丢弃另一份草稿。
  if (
    useRouteDraft.getState().saving ||
    useRouteDraft.getState().route !== state.route ||
    useRouteDraft.getState().numericEdits !== state.numericEdits
  )
    return false
  if (discard) state.clear()
  return true
}
