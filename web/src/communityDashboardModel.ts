export type Layer = {
  id: string; label: string; mapId: 'sprout-valley' | 'felis'; mapVersion: string
  color: string; kind: 'pins' | 'line' | 'area'; points: [number, number][]
}
export type Block = { key: string; label: string } & (
  | { kind: 'toggle'; initial: boolean }
  | { kind: 'number'; min: number; max: number; initial: number }
  | { kind: 'select'; choices: string[]; initial: number }
  | { kind: 'text'; initial: string }
  | { kind: 'checklist' | 'queue'; choices: string[] }
  | { kind: 'table'; columns: string[]; rows: string[][] }
  | { kind: 'note'; text: string }
  | { kind: 'codex' | 'map' }
)
export type DashboardView = { source: 'dashboard'; tabs: { label: string; blocks: Block[]; screen?: import('./communityModel').ScreenRow[] }[]; layers: Layer[] }
export type DashboardState = Record<string, boolean | number | string | number[] | string[]>

export function initialDashboard(view: DashboardView) {
  const state: DashboardState = {}
  for (const { blocks } of view.tabs) for (const block of blocks) {
    if ('initial' in block) state[block.key] = block.initial
    else if (block.kind === 'queue') state[block.key] = block.choices.map((_, i) => i)
    else if (block.kind !== 'table' && block.kind !== 'note') state[block.key] = []
  }
  return state
}

// Only free entry fields can leave the domain of the host-validated program.
export function invalidField(block: Block, value: DashboardState[string]) {
  if (block.kind === 'number') return typeof value !== 'number' || !Number.isInteger(value)
    || value < block.min || value > block.max
  return block.kind === 'text' && (typeof value !== 'string' || [...value].length > 80
    || /^\p{White_Space}+$/u.test(value) || /[\p{Cc}\u202a-\u202e\u2066-\u2069]/u.test(value))
}

export function toggleItem<T>(items: T[], item: T) {
  return items.includes(item) ? items.filter(v => v !== item) : [...items, item]
}

export function moveItem(items: number[], from: number, to: number) {
  if (to < 0 || to >= items.length || from === to) return items
  const next = [...items]
  next.splice(to, 0, ...next.splice(from, 1))
  return next
}

export type Sort = { column: number; descending: boolean }
const compare = new Intl.Collator('zh-CN', { numeric: true }).compare
export function tableRows(rows: string[][], query: string, sort?: Sort) {
  const q = query.trim().toLowerCase()
  const result = rows.filter(row => row.some(cell => cell.toLowerCase().includes(q)))
  if (sort) result.sort((a, b) => compare(a[sort.column], b[sort.column]) * (sort.descending ? -1 : 1))
  return result
}

export function layerGroups(layers: Layer[]) {
  const groups = new Map<string, Layer[]>()
  for (const layer of layers) {
    const key = layer.mapId + ':' + layer.mapVersion
    if (!groups.has(key)) groups.set(key, [])
    groups.get(key)!.push(layer)
  }
  return [...groups.values()]
}

// Fit all segments of one atlas together so toggling a segment never shifts the preview.
export function layerFrame(layers: Layer[]) {
  const points = layers.flatMap(layer => layer.points)
  const xs = points.map(p => p[0]), ys = points.map(p => p[1])
  const left = Math.min(...xs), top = Math.min(...ys)
  const width = Math.max(...xs) - left, height = Math.max(...ys) - top
  const unit = Math.max(width, height, 1) / 100
  const pad = 6 * unit
  return { viewBox: [left - pad, top - pad, width + pad * 2, height + pad * 2].join(' '), unit }
}
