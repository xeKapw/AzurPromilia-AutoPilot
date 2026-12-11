import assert from 'node:assert/strict'
import { readFile } from 'node:fs/promises'
import vm from 'node:vm'
import ts from 'typescript'
import { QueryClient } from '@tanstack/react-query'
import { create } from 'zustand'

// Actual frontend modules, with all I/O replaced. No browser, server, game or data files.
const source = file => readFile(new URL(file, import.meta.url), 'utf8')
function compile(code, modules = {}, globals = {}, fileName = 'fixture.tsx') {
  const exports = {}
  const output = ts.transpileModule(code, { fileName, compilerOptions: {
    module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2022, jsx: ts.JsxEmit.ReactJSX,
  } }).outputText
  vm.runInNewContext(output, { exports, ...globals, require(name) {
    assert.ok(Object.hasOwn(modules, name), `Unmocked dependency: ${name}`)
    return modules[name]
  } })
  return exports
}
const load = async (file, modules = {}, globals = {}) => compile(await source(file), modules, globals, file)
let checks = 0
const check = (condition, message) => { assert.ok(condition, message); checks++ }
const equal = (actual, expected, message) => {
  assert.deepEqual(JSON.parse(JSON.stringify(actual)), expected, message); checks++
}
let now = Date.parse('2026-12-10T12:00:00+08:00')
class Clock extends Date { static now() { return now } }
const refresh = await load('../src/lib/refresh-cycle.ts', {}, { Date: Clock })
const display = await load('../src/lib/discovery-utils.ts')
const helpers = await load('../src/lib/egg-thief.ts', { './discovery-utils': display }, { Date: Clock })
const { useEggThiefUi: store } = await load('../src/stores/eggThief.ts', {
  zustand: { create }, '@/lib/egg-thief': helpers, '@/lib/refresh-cycle': refresh,
})
const useStore = Object.assign(() => store.getState(), { getState: store.getState })
const mid = 'sprout_valley'
const cycle = refresh.cycleStart()
const result = (site, status, overrides = {}) => ({ target_id: `${mid}:${cycle}:${site}`, site_id: site,
  source_refs: [`run:egg:${site}`], position: [site === 'a' ? 100 : 200, 80], status,
  reason_code: status === 'failed' ? 'egg_not_collected' : '', detail: '', attempt_id: `try-${site}`,
  updated_at: now / 1000, ...overrides })
const candidate = (site, overrides = {}) => ({ target_id: `${mid}:${cycle}:${site}`, site_id: site,
  source_refs: [`run:egg:${site}`], label: `蛋巢 ${site}`, position: [100, 80], z: 50,
  confirmed: true, eligible: true, reason: null, result: null, ...overrides })
const fail = result('b', 'failed'), success = result('c', 'success')
const a = candidate('a'), b = candidate('b', { result: fail }), c = candidate('c', { result: success, eligible: false })
const suspected = candidate('d', { confirmed: false })
const unbound = candidate('e', { site_id: null, position: null, z: null, eligible: false, reason: 'multiple_sites' })
const plan = overrides => ({ plan_id: 'plan-1', map_id: mid, cycle_start: cycle, revision: 'rev-1',
  created_at: now / 1000, expires_at: now / 1000 + 300, targets: [a, b],
  legs: [a, b].map((item, i) => ({ target_id: item.target_id, from: [10 + i * 50, 20, 40], to: [100 + i * 100, 80, 50],
    cruise_z: 100 + i * 25, distance_m: 120, coverage: { mesh: true, warnings: [] }, clearance: { ceiling_z: 300 },
    departure: { kind: 'teleport', name: '测试传送点', position: [10, 20], z: 40,
      departure_ref: { map_id: mid, kind: 'teleport', x: 10, y: 20 } } })), blocked: [], summary: {}, ...overrides })
const idle = { run_id: null, map_id: mid, cycle_start: cycle, status: 'idle', phase: 'idle',
  current_target_id: null, attempt_id: null, completed: 0, total: 0, success_count: 0, failed_count: 0,
  results_revision: 0, reason: '' }
const running = { ...idle, run_id: 'run-1', status: 'running', phase: 'flying', current_target_id: a.target_id,
  attempt_id: 'attempt-1', total: 2, updated_at: now / 1000 }
for (const item of [a, b, candidate('z', { result: result('z', 'skipped') })]) check(helpers.eggThiefDefaultSelected(item), 'Confirmed unfinished defaults selected')
for (const item of [c, suspected, unbound, candidate('z', { z: NaN }), candidate('z', { position: [] })])
  check(!helpers.eggThiefDefaultSelected(item), 'Success, suspected and invalid targets are not defaults')
check(helpers.eggThiefSelectable(suspected, true), 'Suspected toggle unlocks manual selection')
check(!helpers.eggThiefSelectable(c, true), 'Success cannot be retried')
check(helpers.eggThiefPlanCurrent(plan({ targets: [], legs: [] }), mid, cycle), 'Blocked preview stays visible')
check(!helpers.eggThiefPlanUsable(plan({ targets: [], legs: [] }), mid, cycle), 'Blocked preview cannot start')
check(!helpers.eggThiefPlanUsable(plan({ expires_at: now / 1000 }), mid, cycle), 'Expired plan cannot start')
equal(helpers.eggThiefReason('stale_skip_identity: private'), '目标已切换，请等待状态刷新后重试')

store.getState().scope(mid, cycle)
store.getState().observeResults([a, b])
equal(store.getState().choices, {}, 'Initial results do not override default selection')
store.getState().choose({ [a.target_id]: false, [b.target_id]: true })
store.getState().observeResults([a, b])
equal(store.getState().choices[b.target_id], true, 'Remount keeps retry selection')
store.getState().observeResults([a, { ...b, result: { ...fail, attempt_id: 'retry-2', updated_at: now / 1000 + 1 } }])
equal(store.getState().choices[b.target_id], false, 'New attempt is deselected')
let generation = store.getState().generation
check(store.getState().setPreview(plan(), 'selection', generation), 'Current preview accepted')
store.getState().choose({ [a.target_id]: true })
check(!store.getState().setPreview(plan(), 'selection', generation), 'Late preview after selection change rejected')
generation = store.getState().generation
store.getState().scope('other', cycle)
check(!store.getState().setPreview(plan(), 'selection', generation), 'Late preview after map change rejected')
store.getState().scope(mid, cycle + 86400)
equal(store.getState().choices, {}, 'Daily choices isolated')
equal(store.getState().observedResults, {}, 'Daily result identities isolated')
store.getState().scope(mid, cycle)
store.getState().observeResults([a, b])
const retainedPlan = plan()
store.getState().setPreview(retainedPlan, 'selection', store.getState().generation)
check(store.getState().consumePreview(retainedPlan), 'Submitting consumes only the executable plan')
check(!store.getState().consumePreview(retainedPlan) && !store.getState().preview, 'Consumed plan cannot be submitted again')
check(store.getState().displayPlan === retainedPlan && store.getState().displayConsumed, 'Display snapshot survives consumption')
store.getState().observeResults([{ ...a, result: result('a', 'success') }, b])
check(store.getState().displayPlan === retainedPlan, 'Automatic result deselection preserves started display snapshot')
now += 301000
check(helpers.eggThiefPlanForDisplay(store.getState().displayPlan, true, mid, cycle) === retainedPlan, 'Consumed display survives original preview expiry')
check(!helpers.eggThiefPlanUsable(retainedPlan, mid, cycle), 'Display retention never extends submit validity')
check(!helpers.eggThiefPlanForDisplay(retainedPlan, true, mid, cycle + 86400), 'Consumed display cannot cross daily boundary')
check(!helpers.eggThiefPlanForDisplay(retainedPlan, true, 'other', cycle), 'Consumed display cannot cross maps')
store.getState().choose({ [b.target_id]: false })
check(!store.getState().displayPlan, 'Manual selection clears display snapshot')
now -= 301000
store.getState().setPreview(plan(), 'selection', store.getState().generation)
store.getState().scope('other', cycle)
check(!store.getState().displayPlan, 'Map switch clears display snapshot')

const discovery = overrides => ({ ref: 'group-a', group_id: 'group-a', map_id: mid, run_id: '',
  position: [500, 500], position_allowed: true, coordinate_status: 'located', discovery_state: 'located',
  last_seen: cycle + 60, first_seen: cycle + 60, cycle_start: cycle, observations: 2, suspected: false, ...overrides })
const ra = result('a', 'success'), rb = result('b', 'failed')
const index = helpers.indexEggThiefResults([ra, rb])
equal(helpers.eggThiefResultForDiscovery(index, discovery({ fixed_site_id: 'a' })).target_id, ra.target_id)
equal(helpers.eggThiefResultForDiscovery(index, discovery({ members: [{ ref: 'run:egg:b' }] })).status, 'failed')
check(!helpers.eggThiefResultForDiscovery(index, discovery({ fixed_site_id: 'missing', source_refs: ra.source_refs })), 'Conflicting explicit site cannot borrow a ref')
for (const extra of [
  { region_site_count: 2 }, { region_site_ids: ['a', 'b'] }, { region_merged: true },
  { raw_record: { fixed_site_binding: { total_candidates: 2 } } },
  { fixed_site_binding: { position_source: 'region_merged_evidence' } },
  { fixed_site_binding: { site_id: 'b' } },
]) {
  const item = discovery({ fixed_site_id: 'a', members: [{ ref: 'run:egg:a' }, { ref: 'run:egg:b' }], ...extra })
  check(helpers.multiSiteEggDiscovery(item), 'Nested and conflicting multi-site evidence recognized')
  check(!helpers.eggThiefResultForDiscovery(index, item), 'Region never receives a single result cross')
  equal(helpers.eggThiefResultsForDiscovery(index, item).length, 2, 'Member results remain separate')
}
const ambiguousIndex = helpers.indexEggThiefResults([ra, { ...rb, source_refs: ra.source_refs }])
check(!helpers.eggThiefResultForDiscovery(ambiguousIndex, discovery({ source_refs: ra.source_refs })), 'Shared ref cannot identify one site')
check(!helpers.eggThiefResultForDiscovery(index, discovery({ ref: ra.source_refs[0], group_id: ra.source_refs[0] })), 'Group identity is not an observation ref')
check(!helpers.currentEggThiefStatus(mid, cycle + 86400, { ...running, status: 'completed' }), 'Yesterday terminal state hidden')
check(helpers.currentEggThiefStatus(mid, cycle + 86400, running) === running, 'Yesterday active run remains controllable')
equal(helpers.currentEggThiefStatus(mid, cycle, running, { ...running, status: 'cancelling', updated_at: now / 1000 + 1 }).status, 'cancelling')
check(helpers.sameEggThiefAttempt(running, { ...running, phase: 'climbing' }), 'Phase refresh keeps valid triple')
for (const patch of [{ run_id: 'run-2' }, { current_target_id: b.target_id }, { attempt_id: 'attempt-2' }])
  check(!helpers.sameEggThiefAttempt(running, { ...running, ...patch }), 'Every triple member must match')
equal(helpers.eggThiefTargetForDiscovery([a, b], discovery({ fixed_site_id: 'a' })).target_id, a.target_id)
check(!helpers.eggThiefTargetForDiscovery([a, b], discovery({ fixed_site_id: 'a', region_site_count: 2 })), 'Selection never marks a multi-site region')
check(!helpers.eggThiefTargetForDiscovery([a, { ...b, source_refs: a.source_refs }], discovery({ source_refs: a.source_refs })),
  'Selection resolution considers all candidates sharing a ref')
check(!helpers.eggThiefTargetForDiscovery([a], discovery({ fixed_site_id: 'other', source_refs: a.source_refs })), 'Selection does not override a conflicting site')

// The six endpoints all use the shared authenticated request implementation.
const http = []
let response = {}
const { api: realApi } = await load('../src/lib/api.ts', {}, { URL,
  window: { location: { href: 'http://127.0.0.1/?t=mock-token' }, history: { replaceState() {} } },
  sessionStorage: { setItem() {}, getItem: () => null },
  fetch: async (url, options) => { http.push({ url, options }); return { ok: true, status: 200, json: async () => response } },
})
const controller = new AbortController()
await realApi.eggThiefCandidates(mid, true, controller.signal)
await realApi.eggThiefStatus(mid, controller.signal)
await realApi.eggThiefResults(mid, controller.signal)
await realApi.eggThiefPreview(mid, [a.target_id], true)
await realApi.eggThiefStart(mid, 'plan-1')
await realApi.eggThiefSkip(mid, 'run-1', a.target_id, 'attempt-1')
for (const call of http) {
  equal(call.options.headers['X-Kibo-Token'], 'mock-token', 'GET and POST carry token')
  check(!call.url.includes('mock-token'), 'Token stays out of URL')
}
for (const call of http.slice(0, 3)) {
  equal(call.options.cache, 'no-store')
  check(call.options.signal === controller.signal, 'Abort signal forwarded')
}
equal(JSON.parse(http[3].options.body), { target_ids: [a.target_id], include_suspected: true })
equal(JSON.parse(http[4].options.body), { plan_id: 'plan-1' })
equal(JSON.parse(http[5].options.body), { run_id: 'run-1', target_id: a.target_id, attempt_id: 'attempt-1' })
response = { ok: false, error: 'stale_skip_identity' }
await assert.rejects(realApi.eggThiefSkip(mid, 'r', 't', 'a'), /stale_skip_identity/); checks++

const jsx = (type, props) => ({ type, props: props ?? {} })
const jsxModule = { jsx, jsxs: jsx, Fragment: 'fragment' }
const nodes = node => !node || typeof node !== 'object' ? [] : Array.isArray(node) ? node.flatMap(nodes)
  : [node, ...nodes(node.props?.children), ...nodes(node.props?.footer), ...nodes(node.props?.actions)]
const text = node => node == null || typeof node === 'boolean' ? '' : Array.isArray(node) ? node.map(text).join('')
  : typeof node === 'object' ? text(node.props?.children) + text(node.props?.footer) : String(node)
let states = [], effects = [], cursor = 0, effectCursor = 0, scheduled = []
const react = {
  useMemo: fn => fn(),
  useState(initial) { const i = cursor++; if (!(i in states)) states[i] = initial; return [states[i], value => { states[i] = value }] },
  useEffect(fn, deps) {
    const i = effectCursor++, old = effects[i]
    if (!old || deps.some((v, n) => v !== old.deps[n])) scheduled.push(() => {
      old?.cleanup?.(); effects[i] = { deps, cleanup: fn() }
    })
  },
}
const timers = new Map()
let timerId = 0
const fakeWindow = { setTimeout: (fn, delay) => { timers.set(++timerId, { fn, delay }); return timerId }, clearTimeout: id => timers.delete(id) }
const qc = new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: Infinity }, mutations: { retry: false, gcTime: Infinity } } })
const queryOptions = new Map(), calls = [], operations = []
let statusReply = idle, candidateReply, resultReply, previewReply, startReply, readiness = true
const fakeApi = {
  eggThiefCandidates: async () => candidateReply,
  eggThiefResults: async () => resultReply,
  eggThiefStatus: async () => statusReply,
  eggThiefPreview: async (...args) => { calls.push(['preview', ...args]); return typeof previewReply === 'function' ? previewReply() : previewReply },
  eggThiefStart: async (...args) => { calls.push(['start', ...args]); return typeof startReply === 'function' ? startReply() : startReply },
  eggThiefSkip: async (...args) => { calls.push(['skip', ...args]); return { ok: true, egg_thief: { ...running, skip_requested: true, updated_at: now / 1000 + 2 } } },
  command: async (...args) => { calls.push(['command', ...args]); return { ok: true, snapshot: { egg_thief: { ...running, status: 'cancelling', updated_at: now / 1000 + 3 } } } },
}
const query = options => {
  queryOptions.set(JSON.stringify(options.queryKey), options)
  const data = qc.getQueryData(options.queryKey)
  return { data, error: null, isPending: !data }
}
const mutate = options => ({
  isPending: qc.isMutating({ mutationKey: options.mutationKey }) > 0,
  mutateAsync: value => qc.getMutationCache().build(qc, options).execute(value),
  mutate(value) { operations.push(qc.getMutationCache().build(qc, options).execute(value).catch(() => {})) },
})
const queryModule = { useQuery: query, useMutation: mutate, useQueryClient: () => qc,
  useIsMutating: filter => qc.isMutating(filter) }
const hooks = await load('../src/lib/useEggThiefResults.ts', { react, '@tanstack/react-query': queryModule,
  './api': { api: fakeApi }, './egg-thief': helpers, './useRefreshCycle': { useRefreshCycle: refresh.cycleStart },
  '@/stores/eggThief': { useEggThiefUi: useStore } })
const layerProfiles = await load('../src/lib/layer-profiles.ts')
const patrol = await load('../src/lib/patrol-state.ts')
let engine = { connected: true, bootError: '', snapshot: { enabled: false, running: false, paused: false } }
const useEngine = Object.assign(fn => fn ? fn(engine) : engine, { getState: () => engine })
const { useUi: uiStore } = await load('../src/stores/ui.ts', {
  zustand: { create }, 'zustand/middleware': { persist: creator => creator },
  '@/lib/patrol-state': patrol, './engine': { useEngine }, '@/lib/layer-profiles': layerProfiles,
  './routeDraft': { confirmAllRouteLeave: async () => true, useRouteDraft: { getState: () => ({ saving: false }) } },
})
let ui = uiStore.getState()
uiStore.subscribe(state => { ui = state })
const useUi = Object.assign(fn => fn(ui), { getState: () => ui })
const { EggThiefPanel } = await load('../src/features/egg-thief/EggThiefPanel.tsx', {
  react, 'react/jsx-runtime': jsxModule, '@tanstack/react-query': queryModule,
  'lucide-react': Object.fromEntries(['Egg', 'MapPin', 'Play', 'RefreshCw', 'Route', 'SkipForward', 'Square', 'X'].map(key => [key, key])),
  '@/components/shell/Panel': { Panel: 'Panel' }, '@/components/shell/MapReadinessPanel': { MapReadinessPanel: 'MapReadinessPanel' },
  '@/components/ui/button': { Button: 'Button' }, '@/components/ui/checkbox': { Checkbox: 'Checkbox' },
  '@/features/map/controller': { mapController: { flyTo() {} } }, '@/features/map/portraits': { SpeciesPortrait: 'SpeciesPortrait' },
  '@/lib/api': { api: fakeApi }, '@/lib/egg-thief': helpers,
  '@/lib/patrol-state': patrol, '@/lib/discovery-utils': display, '@/lib/refresh-cycle': refresh,
  '@/lib/queries': { useHealth: () => ({ data: qc.getQueryData(['health']) }), useConfigSchema: () => ({ data: qc.getQueryData(['config']) }),
    useMapReadiness: () => ({ ready: readiness }), useEngineCommand: () => mutate({ mutationKey: ['engine-command'], mutationFn: command => fakeApi.command(command) }) },
  '@/lib/useEggThiefResults': hooks, '@/lib/useRefreshCycle': { useRefreshCycle: refresh.cycleStart },
  '@/lib/utils': { cn: (...args) => args.filter(v => typeof v === 'string').join(' ') },
  '@/stores/engine': { useEngine }, '@/stores/ui': { useUi }, '@/stores/eggThief': { useEggThiefUi: useStore },
}, { window: fakeWindow, Date: Clock })
function render() {
  cursor = effectCursor = 0
  const tree = EggThiefPanel()
  scheduled.splice(0).forEach(fn => fn())
  return tree
}
const button = (tree, label) => nodes(tree).find(node => node.type === 'Button' && text(node) === label)
const checkbox = (tree, label) => nodes(tree).find(node => node.type === 'Checkbox' && node.props['aria-label'] === label)
async function click(tree, label) {
  const found = button(tree, label)
  assert.ok(found, `Missing button: ${label}`)
  assert.ok(!found.props.disabled, `Disabled button: ${label}`)
  await found.props.onClick()
  await Promise.all(operations.splice(0))
  // Some UI handlers return void; drain their acknowledgement/cache continuations before the next fixture.
  await new Promise(resolve => setImmediate(resolve))
}
function reset() {
  effects.forEach(effect => effect.cleanup?.()); states = []; effects = []; scheduled = []
  qc.clear(); calls.length = 0; queryOptions.clear(); operations.length = 0
  uiStore.setState({ mapId: mid, page: 'eggthief', layerProfilePage: 'eggthief', layerProfiles: {}, layers: layerProfiles.resolveLayers('eggthief') })
  engine = { connected: true, bootError: '', snapshot: { enabled: false, running: false, paused: false } }
  now = Date.parse('2026-12-10T12:00:00+08:00'); readiness = true
  store.getState().scope('reset', 0); store.getState().scope(mid, cycle)
  candidateReply = { map_id: mid, cycle_start: cycle, revision: 'rev-1', items: [a, b, c, unbound] }
  resultReply = { map_id: mid, cycle_start: cycle, revision: 2, items: [fail, success] }
  statusReply = idle; previewReply = plan(); startReply = { ok: true, egg_thief: { ...running, status: 'preparing' } }
  qc.setQueryData(['health'], { readonly: false, simulate: false }); qc.setQueryData(['config'], { ready: true, readonly: false })
  qc.setQueryData(['egg-thief-candidates', mid, cycle, false], candidateReply)
  qc.setQueryData(['egg-thief-candidates', mid, cycle, true], { ...candidateReply, items: [...candidateReply.items, suspected] })
  qc.setQueryData(hooks.eggThiefResultsKey(mid, cycle), resultReply)
  qc.setQueryData(hooks.eggThiefStatusKey(mid, cycle), idle)
  render()
}
reset()
let tree = render()
equal(checkbox(tree, '选择蛋巢 a').props.checked, true)
equal(checkbox(tree, '选择蛋巢 b').props.checked, true)
check(checkbox(tree, '选择蛋巢 c').props.disabled, 'Success disabled in actual panel')
check(checkbox(tree, '选择蛋巢 e').props.disabled, 'Unbound disabled in actual panel')
const listPortraits = nodes(tree).filter(node => node.type === 'SpeciesPortrait')
equal(listPortraits.length, 4, 'Each list entry uses the shared discovery portrait component')
check(listPortraits.every(node => node.props.icon === 'egg' && node.props.className === 'size-6'), 'List and discovery use the same egg source and size')
check(!nodes(tree).some(node => node.type === 'Egg'), 'List does not render lucide Egg placeholder')
await click(tree, '预览线路')
check(store.getState().preview?.plan_id === 'plan-1', 'Preview stored')
equal(calls[0], ['preview', mid, [a.target_id, b.target_id], false])
tree = render(); check(!button(tree, '自动偷蛋').props.disabled, 'Valid preview enables start')
check(text(tree).includes('最高计划航高 125.0 米 · 飞行上限 300.0 米'), 'Preview shows highest leg altitude and supplied ceiling')
check(!text(tree).includes('部分航段缺少完整障碍数据'), 'Complete obstacle coverage has no missing-data warning')
check(!text(tree).includes('地形存在高于飞行上限'), 'No contradictory-terrain warning without backend flag')
await click(tree, '自动偷蛋')
equal(calls[1], ['start', mid, 'plan-1'])
check(!store.getState().preview, 'Claimed plan cannot be started twice')
check(store.getState().displayPlan?.plan_id === 'plan-1' && store.getState().displayConsumed, 'Started plan retains separate display snapshot')
equal([ui.layers.estimated, ui.layers.estCoverage], [true, false], 'Start opens actual line without actual coverage')
equal(ui.layerProfiles.eggthief.estimated, true, 'Start uses existing page layer profile action')
check(!ui.layerProfiles.patrol, 'Egg layer action does not modify patrol preferences')
tree = render(); check(button(tree, '停止'), 'Acknowledged run immediately shows controls')
await click(tree, '跳过当前蛋巢')
equal(calls[2], ['skip', mid, 'run-1', a.target_id, 'attempt-1'])
tree = render(); check(button(tree, '正在跳过…').props.disabled, 'Skip request disables repeated skip')
await click(tree, '停止')
equal(calls[3], ['command', 'stop'])
tree = render(); check(button(tree, '正在停止…').props.disabled, 'Cancelling disables repeated stop')
check(nodes(tree).filter(node => node.type === 'Checkbox').every(node => node.props.disabled), 'Cancelling locks choices')

reset(); await click(render(), '预览线路'); tree = render()
const submittedDisplay = store.getState().displayPlan
const oldExpiry = [...timers.values()].at(-1)?.fn
let resolveStart
startReply = () => new Promise(resolve => { resolveStart = resolve })
button(tree, '自动偷蛋').props.onClick(); await Promise.resolve(); await Promise.resolve()
check(store.getState().displayPlan === submittedDisplay && store.getState().displayConsumed, 'In-flight start retains its route immediately')
check(!store.getState().preview && button(render(), '准备中…').props.disabled, 'In-flight consumed plan is not reusable')
equal([ui.layers.estimated, ui.layers.estCoverage], [true, false], 'Actual line opens before start acknowledgement')
const newlyFailed = result('a', 'failed', { attempt_id: 'first-failure', updated_at: now / 1000 + 1 })
qc.setQueryData(hooks.eggThiefResultsKey(mid, cycle), { ...resultReply, revision: 3, items: [newlyFailed, fail, success] })
render(); render()
check(store.getState().displayPlan === submittedDisplay && !store.getState().choices[a.target_id], 'First failure daily write deselects target without clearing route')
const newlySuccessful = result('b', 'success', { attempt_id: 'successful-retry', updated_at: now / 1000 + 2 })
qc.setQueryData(hooks.eggThiefResultsKey(mid, cycle), { ...resultReply, revision: 4, items: [newlyFailed, newlySuccessful, success] })
qc.setQueryData(['egg-thief-candidates', mid, cycle, false], { ...candidateReply, revision: 'rev-2',
  items: [a, { ...b, eligible: false, result: newlySuccessful }, c, unbound] })
render(); tree = render()
check(store.getState().displayPlan === submittedDisplay, 'Success eligibility and candidate revision polling cannot clear consumed route')
check(!checkbox(tree, '选择蛋巢 b').props.checked && checkbox(tree, '选择蛋巢 b').props.disabled, 'Success still leaves selection while route remains')
oldExpiry?.()
check(store.getState().displayPlan === submittedDisplay, 'Queued pre-start expiry callback cannot erase consumed display')
resolveStart({ ok: true, egg_thief: { ...running, status: 'preparing' } }); await Promise.all(operations.splice(0))
qc.setQueryData(hooks.eggThiefStatusKey(mid, cycle), { ...running, status: 'completed', phase: 'completed', completed: 2, updated_at: now / 1000 + 5 })
tree = render()
check(store.getState().displayPlan === submittedDisplay && text(tree).includes('飞行约 240 米'), 'Completed run keeps original route for actual-line comparison')
check(button(tree, '自动偷蛋').props.disabled, 'Terminal state cannot reuse consumed plan')
await ui.setPage('discoveries'); await ui.setPage('eggthief')
check(store.getState().displayPlan === submittedDisplay && ui.layers.estimated && !ui.layers.estCoverage, 'Page return preserves display and separate layer preferences')
ui.setLayer('estimated', false); render()
check(!ui.layers.estimated && store.getState().displayPlan === submittedDisplay, 'User can hide actual line without losing plan')
store.getState().choose({ [a.target_id]: true })
check(!store.getState().displayPlan, 'Explicit retry choice ends previous comparison snapshot')
reset(); await click(render(), '预览线路')
startReply = async () => { throw new Error('启动失败') }
await click(render(), '自动偷蛋'); tree = render()
check(store.getState().displayConsumed && store.getState().displayPlan && !store.getState().preview, 'Failed start keeps display only and requires new preview')
let finishNewPreview
previewReply = () => new Promise(resolve => { finishNewPreview = resolve })
button(tree, '预览线路').props.onClick(); await Promise.resolve(); await Promise.resolve()
check(!store.getState().displayPlan, 'Explicit new preview clears old display before response')
finishNewPreview(plan()); await Promise.all(operations.splice(0))
check(store.getState().preview && !store.getState().displayConsumed, 'New preview restores a separate executable plan')

const obstacleWarning = '部分航段缺少完整障碍数据，已按基础地形增加高度余量'
const ceilingWarning = '地形存在高于飞行上限的区域，本次路线仍按上限筛选'
for (const [meshes, contradiction] of [[[false, false], false], [[true, 'partial'], true], [[true, true], true]]) {
  reset()
  previewReply = plan({ legs: plan().legs.map((leg, i) => ({ ...leg, coverage: {
    mesh: meshes[i], warnings: contradiction ? ['ceiling_below_terrain_max', 'unrecognized_warning'] : [],
  } })) })
  await click(render(), '预览线路'); tree = render()
  equal(text(tree).split(obstacleWarning).length - 1, meshes.includes(false) || meshes.includes('partial') ? 1 : 0,
    'Missing/partial coverage produces one user-facing warning across all legs')
  equal(text(tree).split(ceilingWarning).length - 1, Number(contradiction), 'Backend contradiction is explained once, independently of mesh coverage')
  check(!/ceiling_below_terrain_max|unrecognized_warning|cruise_z|coverage\.mesh/.test(text(tree)), 'Preview never exposes raw keys or unknown warning codes')
  check(!button(tree, '自动偷蛋').props.disabled, 'Warnings do not add a new execution gate')
}
reset()
previewReply = plan({ legs: plan().legs.map((leg, i) => ({ ...leg, cruise_z: i ? 88.25 : NaN,
  coverage: undefined, clearance: { ceiling_z: i ? null : NaN } })) })
await click(render(), '预览线路'); tree = render()
check(text(tree).includes('最高计划航高 88.3 米'), 'Highest altitude ignores nonfinite values and formats one decimal')
check(!text(tree).includes('飞行上限') && !text(tree).includes('NaN'), 'Missing/nonfinite ceiling is not presented as a limit')
check(!text(tree).includes(obstacleWarning), 'Absent coverage does not invent a backend margin claim')

for (const mode of ['readonly', 'schema-readonly', 'simulate', 'disconnected', 'recording', 'busy']) {
  reset()
  if (mode === 'readonly') qc.setQueryData(['health'], { readonly: true, simulate: false })
  if (mode === 'schema-readonly') qc.setQueryData(['config'], { ready: true, readonly: true })
  if (mode === 'simulate') qc.setQueryData(['health'], { readonly: false, simulate: true })
  if (mode === 'disconnected') engine.connected = false
  if (mode === 'recording') engine.snapshot.recording_active = true
  if (mode === 'busy') engine.snapshot.preparing = true
  tree = render()
  check(button(tree, '预览线路').props.disabled && button(tree, '自动偷蛋').props.disabled, `${mode} gates preview/start`)
  // Even an already queued/stale handler must not issue an API request.
  await button(tree, '预览线路').props.onClick(); await Promise.all(operations.splice(0))
  equal(calls.length, 0, `${mode} enforced at submission`)
}
reset(); tree = render()
qc.setQueryData(['health'], { readonly: true, simulate: false })
await button(tree, '预览线路').props.onClick(); await Promise.all(operations.splice(0))
equal(calls.length, 0, 'Readonly race rechecked against cache')
reset(); qc.setQueryData(hooks.eggThiefStatusKey(mid, cycle), running); tree = render()
engine.snapshot.egg_thief = { ...running, attempt_id: 'new-attempt', updated_at: now / 1000 + 1 }
await button(tree, '跳过当前蛋巢').props.onClick(); await Promise.all(operations.splice(0))
equal(calls.length, 0, 'Stale triple rejected before request')
reset(); qc.setQueryData(hooks.eggThiefStatusKey(mid, cycle), running); tree = render()
qc.setQueryData(hooks.eggThiefStatusKey(mid, cycle), { ...running, phase: 'climbing' })
await click(tree, '跳过当前蛋巢'); equal(calls.length, 1, 'Same triple survives harmless status object refresh')
reset(); qc.setQueryData(hooks.eggThiefStatusKey(mid, cycle), running); tree = render()
qc.setQueryData(['health'], { readonly: true, simulate: false })
await button(tree, '停止').props.onClick(); equal(calls.length, 0, 'Stop rechecks readonly')

reset(); tree = render()
checkbox(tree, '选择蛋巢 a').props.onCheckedChange(false)
await click(render(), '预览线路'); equal(calls[0][2], [b.target_id], 'This-round exclusion reaches preview')
reset(); tree = render()
nodes(tree).find(node => node.type === 'Checkbox' && !node.props['aria-label']).props.onCheckedChange(true)
tree = render(); check(!checkbox(tree, '选择蛋巢 d').props.checked && !checkbox(tree, '选择蛋巢 d').props.disabled, 'Suspected is manually selectable')
checkbox(tree, '选择蛋巢 d').props.onCheckedChange(true)
await click(render(), '预览线路'); equal(calls[0][2], [a.target_id, b.target_id, suspected.target_id]); equal(calls[0][3], true)
reset(); previewReply = plan({ targets: [], legs: [], blocked: [{ target_id: a.target_id, reason: 'terrain_missing' }] })
await click(render(), '预览线路'); tree = render()
check(text(tree).includes('缺少地形数据'), 'All-blocked reasons remain visible after effects')
check(store.getState().preview && button(tree, '自动偷蛋').props.disabled, 'All-blocked preview retained but not executable')
check(!text(tree).includes('最高计划航高') && !text(tree).includes('Infinity'), 'Empty route has no fabricated flight altitude')
reset(); await click(render(), '预览线路'); tree = render(); now += 301000
await button(tree, '自动偷蛋').props.onClick(); await Promise.all(operations.splice(0))
equal(calls.map(call => call[0]), ['preview'], 'Expiry rechecked at click before timer fires')
reset(); let resolvePreview
previewReply = () => new Promise(resolve => { resolvePreview = resolve })
button(render(), '预览线路').props.onClick(); await Promise.resolve(); await Promise.resolve()
check(button(render(), '预览中…').props.disabled, 'Pending preview gates duplicates')
ui.mapId = 'other'; store.getState().scope('other', cycle); resolvePreview(plan()); await Promise.all(operations.splice(0))
check(!store.getState().preview, 'Late preview cannot enter changed map')
reset(); ui.mapId = 'other'; tree = render()
check(text(tree).includes('仅支持新芽山谷') && !button(tree, '预览线路'), 'Unsupported map has no execution controls')
reset(); now = (cycle + 86400) * 1000; engine.snapshot.egg_thief = { ...running, status: 'cancelling' }
render(); tree = render()
check(button(tree, '正在停止…')?.props.disabled, 'Previous-day cancelling remains visible with new empty daily cache')
check(!nodes(tree).some(node => node.type === 'article'), 'Previous-day candidates absent after boundary')
check(!store.getState().preview && !store.getState().includeSuspected, 'Boundary resets preview and suspected preference')

reset(); hooks.useEggThiefResults(mid); hooks.useEggThiefCandidates(mid, false); hooks.useEggThiefStatus(mid)
const resultsOptions = queryOptions.get(JSON.stringify(hooks.eggThiefResultsKey(mid, cycle)))
resultReply = { ...resultReply, cycle_start: cycle - 86400 }
await assert.rejects(resultsOptions.queryFn({ signal: controller.signal }), /当天记录/); checks++
const statusOptions = queryOptions.get(JSON.stringify(hooks.eggThiefStatusKey(mid, cycle)))
statusReply = { ...running, cycle_start: cycle - 86400 }
check((await statusOptions.queryFn({ signal: controller.signal })).run_id === 'run-1', 'Status permits old active run')
statusReply = { ...statusReply, status: 'completed' }
await assert.rejects(statusOptions.queryFn({ signal: controller.signal }), /当天任务/); checks++
hooks.useEggThiefResults('other')
check(!queryOptions.get(JSON.stringify(hooks.eggThiefResultsKey('other', cycle))).enabled, 'No result reads on unsupported map')

// Execute production marker drawing with tiny DOM/Leaflet substitutes.
class Element {
  constructor(tag) {
    this.tag = tag; this.style = {}; this.dataset = {}; this.children = []; this.attributes = {}; this.textContent = ''
    this.classList = { toggle: (name, enabled) => {
      const classes = new Set((this.className ?? '').split(' ').filter(Boolean))
      if (enabled) classes.add(name); else classes.delete(name)
      this.className = [...classes].join(' ')
    } }
  }
  append(...children) { for (const child of children) { child.parent = this; this.children.push(child) } }
  replaceChildren(...children) { this.children.forEach(child => { child.parent = null }); this.children = []; this.textContent = ''; this.append(...children) }
  querySelector() { return this.children.find(child => child.dataset.eggThiefResult) ?? null }
  setAttribute(key, value) { this.attributes[key] = value }
  remove() { if (this.parent) this.parent.children = this.parent.children.filter(child => child !== this) }
}
const document = { createElement: tag => new Element(tag) }
const markers = await load('../src/features/map/egg-thief-markers.ts', { '@/lib/egg-thief': helpers }, { document })
const element = new Element('span')
markers.appendEggThiefResultMarker(element, ra)
check(element.querySelector().children.some(child => child.textContent === '×'), 'Success has red X')
markers.appendEggThiefResultMarker(element, rb)
equal(element.children.length, 1, 'Result overlays are idempotent')
markers.appendEggThiefResultMarker(element, null)
equal(element.children.length, 0, 'Clearing result clears X')
markers.setEggThiefSelectedMarker(element, a.target_id)
check(element.className.includes('map-egg-selected') && element.dataset.eggThiefSelected === a.target_id, 'Selected border follows theme CSS class')
markers.appendEggThiefResultMarker(element, result('a', 'skipped'))
check(element.className.includes('map-egg-selected'), 'Selection outline survives icon-result composition')
markers.setEggThiefSelectedMarker(element)
check(!element.className.includes('map-egg-selected') && !element.dataset.eggThiefSelected, 'Unchecking removes selected outline')
check(markers.shouldShowEggThiefSelection(true, false, 1), 'Selected targets stay visible with egg layer disabled')
check(!markers.shouldShowEggThiefSelection(true, false, 0), 'Dedicated selection layer hides when no target is selected')
check(!markers.shouldShowEggThiefSelection(true, true, 1), 'Normal egg layer avoids duplicate selection marker')
check(!markers.shouldShowEggThiefSelection(false, false, 1), 'Selection overlay hides outside egg thief page')
const selectionGroup = { addTo(map) { map.addLayer(this); return this } }
const visibleLayers = new Set([selectionGroup])
const mapLayers = { hasLayer: group => visibleLayers.has(group), addLayer: group => visibleLayers.add(group), removeLayer: group => visibleLayers.delete(group) }
markers.syncEggThiefSelectionLayer(mapLayers, selectionGroup, true, false, 1)
check(visibleLayers.has(selectionGroup), 'Dedicated layer is attached while eggs are hidden')
markers.syncEggThiefSelectionLayer(mapLayers, selectionGroup, true, false, 0)
check(!visibleLayers.has(selectionGroup), 'Empty dedicated layer is detached')
markers.syncEggThiefSelectionLayer(mapLayers, selectionGroup, true, true, 1)
check(!visibleLayers.has(selectionGroup), 'Egg layer visibility never duplicates dedicated marker')
const mapSourceForAssertions = await source('../src/features/map/MapView.tsx')
check(mapSourceForAssertions.includes('.addTo(selectedEgg && !layers.eggs ? g.eggThiefSelection : g[key])'), 'Selected discovery marker routes independently from hidden egg layer')
check(mapSourceForAssertions.includes('.addTo(selectedId && !layers.eggs ? g.eggThiefSelection : g.eggs)'), 'Selected actual-site fallback routes independently')
check(!mapSourceForAssertions.includes("setLayer('eggs', true)"), 'Selection never changes the user egg-layer preference')
markers.appendEggThiefResultMarker(element, result('a', 'skipped'))
check(!element.querySelector().children.some(child => child.textContent === '×'), 'Skipped does not claim success/failure')
const mapSource = await source('../src/features/map/MapView.tsx')
const start = mapSource.indexOf('    const roughPosition ='), end = mapSource.indexOf('    // 候选弱信号', start)
assert.ok(start > 0 && end > start)
const g = { eggs: [], sightings: [], eggThiefSelection: [] }
const drawingLayers = { eggs: true }
const drawingEggs = { data: { groups: [discovery({ fixed_site_id: 'a' }),
  discovery({ ref: 'duplicate', fixed_site_id: 'a' }), discovery({ ref: 'multi', fixed_site_id: 'b', region_site_count: 2 })] } }
const drawingSelectedTargets = new Map()
const L = { divIcon: options => options, marker: (position, options) => ({ position, options,
  bindTooltip() { return this }, on() { return this }, addTo(group) { group.push(this); return this } }) }
const drawing = compile(`export function draw() { ${mapSource.slice(start, end)} }`, {}, {
  ...helpers, ...display, ...markers, L, document, geometry: { id: mid }, refreshCycle: cycle,
  sightings: { data: { groups: [] } }, eggs: drawingEggs,
  eggThiefResults: { data: { items: [ra, rb] }, index }, eggThiefSelection: { items: [a, b] },
  selectedEggTargets: drawingSelectedTargets, layers: drawingLayers, onEggThief: true, g, reviewMap: {},
  located: item => item.position_allowed, isFresh: item => item.cycle_start === cycle,
  speciesForDiscovery: () => [], portraitSource: async () => 'mock:egg', cancelledIcons: false,
  toLatLng: (x, y) => [x, y], color: () => 'orange', tooltip: value => value,
  useUi, api: fakeApi, window: fakeWindow,
})
drawing.draw()
equal(g.eggs.length, 3, 'One matched site, one uncrossed region, one independent result point')
const actual = g.eggs.filter(marker => marker.options.icon.html.querySelector())
equal(actual.map(marker => marker.position), [[100, 80], [200, 80]], 'Result positions use actual site coordinates, not group center')
check(!g.eggs.find(marker => marker.position[0] === 500).options.icon.html.querySelector(), 'Region center never crossed')
await Promise.resolve(); await Promise.resolve()
for (const marker of actual) {
  check(marker.options.icon.html.children.some(child => child.tag === 'img'), 'Portrait promise replaced children')
  check(marker.options.icon.html.querySelector()?.children.some(child => child.textContent === '×'), 'X survives production replaceChildren')
}
// With the user egg layer off, selected multi-site targets remain independently visible at actual site coordinates.
drawingLayers.eggs = false
drawingSelectedTargets.set(b.target_id, b)
g.eggs.length = 0; g.eggThiefSelection.length = 0
drawing.draw()
equal(g.eggThiefSelection.map(marker => marker.position), [[200, 80]], 'Selected multi-site member is shown at actual site, never region center')
check(g.eggThiefSelection.every(marker => marker.options.icon.html.className.includes('map-egg-selected')), 'Only selected site marker receives theme highlight class')
check(!g.eggs.some(marker => marker.options.icon.html.className.includes('map-egg-selected')), 'Other hidden egg markers remain unselected')
await Promise.resolve(); await Promise.resolve()
check(g.eggThiefSelection[0].options.icon.html.querySelector()?.children.some(child => child.textContent === '×'), 'Independent selected result keeps success/failure X after portrait load')
drawingSelectedTargets.clear(); drawingSelectedTargets.set(a.target_id, a); drawingEggs.data.groups = []
g.eggs.length = 0; g.eggThiefSelection.length = 0
drawing.draw()
equal(g.eggThiefSelection.map(marker => marker.position), [[100, 80]], 'Unmatched selected site remains visible independently of discovery groups')
check(markers.shouldShowEggThiefSelection(true, false, drawingSelectedTargets.size), 'Selection layer on policy matches eggs=false render')
check(!markers.shouldShowEggThiefSelection(true, true, drawingSelectedTargets.size), 'Normal egg layer prevents duplicate selected marker group')

// Render the production discovery-card callback, including its actual icon overlays.
const cardSource = await source('../src/features/discoveries/DiscoveriesPanel.tsx')
const ast = ts.createSourceFile('cards.tsx', cardSource, ts.ScriptTarget.Latest, true, ts.ScriptKind.TSX)
let cardCallback
function visit(node) {
  if (ts.isCallExpression(node) && node.expression.getText(ast) === 'activeCards.map') cardCallback = node.arguments[0].getText(ast)
  ts.forEachChild(node, visit)
}
visit(ast); assert.ok(cardCallback)
const { card } = compile(`export const card = ${cardCallback}`, { 'react/jsx-runtime': jsxModule }, {
  ...helpers, eggThiefResults: { index }, refreshCycle: cycle, isFresh: item => item.cycle_start === cycle,
  located: item => item.position_allowed, estimatedPoint: () => null, selectedExportKeys: [], selected: null,
  exportMode: false, isSuspectedDiscovery: () => false, specialKiboExpiry: () => null,
  cn: (...args) => args.filter(v => typeof v === 'string').join(' '),
  SpeciesPortrait: 'SpeciesPortrait', X: 'X', Copy: 'Copy', Button: 'Button',
  stamp: () => '', kindFilter: '', locked: false, reviewLocked: false, previewKey: null, hoverPreviewKey: null,
})
for (const [item, crossed, labels] of [
  [discovery({ fixed_site_id: 'a' }), true, ['已偷到']],
  [discovery({ fixed_site_id: 'b' }), true, ['偷蛋失败']],
  [discovery({ fixed_site_id: 'a', region_site_count: 2, members: [{ ref: 'run:egg:a' }, { ref: 'run:egg:b' }] }), false, ['已偷到', '偷蛋失败', '区域内蛋巢']],
  [discovery({ fixed_site_id: 'a', cycle_start: cycle - 86400 }), false, []],
]) {
  const tree = card({ item, kind: 'eggs' })
  equal(nodes(tree).some(node => node.type === 'X' && node.props.className?.includes('absolute')), crossed, 'Discovery icon matches unique site only')
  for (const label of labels) check(text(tree).includes(label), 'Discovery shows member result text')
  if (!labels.length) check(!text(tree).includes('已偷到'), 'Old discovery cannot show today result')
}
qc.clear(); effects.forEach(effect => effect.cleanup?.())
console.log(`Egg thief frontend: ${checks} checks passed (authenticated API, selection/retry, guards, cross-day cache, real map/card rendering, async marker X).`)
