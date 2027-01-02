import test from 'node:test'
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { calculate } from './community-calculate.mjs'
import { updateCount, chestReceipt } from '../src/communityModel.ts'
import { communityCards, visibleScreen, screenText, routeMaps, routeEntry, defaultRouteUi, chestAttempts, validChestLines, defaults, validArgs, observationPlan, initialPresets, initialPanel, copyDraft, codexCards } from '../src/communityModel.ts'

test('one card per ID, numeric upgrade, rollback and blocked history', () => {
  function row(version, digest, enabled = false, blocked = false, source = 'local') {
    return { item: { id: 'demo.example', version, digest }, enabled, blocked, source }
  }
  const on = row('1.0.9', 'on', true)
  const off = row('1.0.10', 'off')
  const bad = row('2.0.0', 'blocked', false, true)
  const next = row('1.0.11', 'next', false, false, 'hub')
  const installed = [off, bad, on]
  const cards = communityCards({ installed, available: [next.item] })
  assert.equal(cards.length, 1)
  assert.equal(cards[0].current, on)
  assert.deepEqual(cards[0].history, [off, bad])
  assert.equal(cards[0].newer, off)
  assert.equal(cards[0].download, next.item)
  assert.equal(communityCards({ installed: [bad, off], available: [on.item] })[0].current, off)
  assert.equal(communityCards({ installed: [bad, off], available: [on.item] })[0].download, undefined)
  assert.equal(communityCards({ installed: [on, next], available: [next.item] })[0].download, undefined)
  assert.equal(communityCards({ installed: [], available: [next.item] })[0].download, next.item)
  assert.equal(communityCards({ installed: [on], available: [on.item] })[0].download, undefined)
  const rebuild = row('1.0.9', 'rebuild')
  assert.equal(communityCards({ installed: [on, rebuild], available: [] })[0].current, on)
  assert.equal(communityCards({ installed: [{ ...on, enabled: false }, rebuild], available: [] })[0].current, rebuild)
  const staged = { installed: [on, off], available: [off.item] }
  assert.equal(communityCards(staged)[0].download, undefined)
  assert.equal(communityCards(staged)[0].newer, off)
  assert.equal(updateCount(staged), 1)
  assert.equal(updateCount({ installed: [], available: [next.item] }), 0)
  assert.equal(updateCount({ installed: [on], available: [on.item] }), 0)
  const replacement = row('1.0.9', 'published', false, false, 'hub')
  const same = communityCards({ installed: [on, replacement], available: [replacement.item] })[0]
  assert.equal(same.download, undefined)
  assert.equal(same.newer, replacement)
})

test('plugin screen binds data and displays only the active page', () => {
  const { routine } = JSON.parse(readFileSync(new URL('../../docs/workshop-plugin/chest-direct/plugin.json', import.meta.url)))
  const plan = visibleScreen(routine.screen, new Set(['plan', 'selecting'])).flatMap(row => row.items)
  const records = visibleScreen(routine.screen, new Set(['history'])).flatMap(row => row.items)
  assert.ok(plan.includes('points') && !plan.includes('history') && plan.includes('selectAll'))
  assert.ok(records.includes('history') && !records.includes('points') && !records.includes('selectAll'))
  assert.equal(screenText('{id} / {count_2} {unknown}', { id: '{id}<em>', count_2: 2 }), '{id}<em> / 2 ')
  assert.equal(screenText('{constructor}', {}), '')
})

test('route tabs follow plugin order independently of action serialization', () => {
  const entries = ['felis', 'sprout-valley', 'felis'].map(mapId => ({ mapId }))
  assert.deepEqual(routeMaps(entries, defaultRouteUi.mapOrder), ['sprout-valley', 'felis'])
  assert.deepEqual(routeMaps(entries, ['felis']), ['felis', 'sprout-valley'])
  assert.deepEqual(routeMaps(entries.slice(0, 1), defaultRouteUi.mapOrder), ['felis'])
})

test('route workspace follows the shared map unless following a specific running entry', () => {
  const entries = [{ id: 'city', mapId: 'felis' }, { id: 'valley', mapId: 'sprout-valley' }, { id: 'short', mapId: 'felis' }]
  const maps = routeMaps(entries, defaultRouteUi.mapOrder)
  assert.equal(routeEntry(entries, maps, 'felis').id, 'city')
  assert.equal(routeEntry(entries, maps, 'sprout-valley', 'short').id, 'short')
  assert.equal(routeEntry(entries, maps, 'sprout-valley').id, 'valley')
  assert.equal(routeEntry(entries, maps, 'unsupported').id, 'valley')
  assert.equal(routeEntry(entries.slice(0, 1), ['felis'], 'sprout-valley').id, 'city')
})

test('rejected teleport landings stay selectable without erasing earlier chest results', () => {
  const rejected = { id: 'one', status: 'review', reason: 'nav.originFar' }
  assert.equal(chestAttempts([rejected]).size, 0)
  const prior = { id: 'one', status: 'unopened', reason: 'direct_unconfirmed' }
  assert.equal(chestAttempts([prior, rejected]).get('one'), 'unopened')
  assert.equal(chestAttempts([{ ...rejected, reason: 'nav.stalled' }]).get('one'), 'review')
})

test('receipt keeps unknown currency separate from confirmed items', () => {
  for (const yuni of [undefined, null, 0, 15, 199]) {
    assert.deepEqual(chestReceipt({ yuni, essence: 1 }), { yuni: undefined, essence: true, materials: [] })
  }
  const materials = [{ name: '火元素微粒', count: 1, kind: 'material' }, { name: '灵粹', count: 1, kind: 'essence' }]
  assert.deepEqual(chestReceipt({ yuni: 215, essence: 1, materials }), { yuni: 215, essence: false, materials })
  assert.deepEqual(chestReceipt({ yuni: 200, essence: 0 }), { yuni: 200, essence: false, materials: [] })
})

test('chest confirmation requires drawable paths and exactly the requested IDs', () => {
  const point = { id: 'one', x: 1, y: 2, z: 3, path: [{ x: 0, y: 1 }] }
  const checked = new Set(['one'])
  assert.equal(validChestLines([point], checked), true)
  for (const path of [[{ X: 0, Y: 1 }], [], [null], [{ x: NaN, y: 1 }], undefined])
    assert.equal(validChestLines([{ ...point, path }], checked), false)
  assert.equal(validChestLines([point, point], new Set(['one', 'two'])), false)
})

test('direct chest offers expose the bounded approach before confirmation', () => {
  const { workspace, actions } = JSON.parse(readFileSync(new URL('../../docs/workshop-plugin/chest-direct/plugin.json', import.meta.url)))
  assert.equal(workspace, 'chestRoute')
  const plan = observationPlan(actions.valley50, {})
  assert.deepEqual(plan.chests, [{ op: 'task.chests', mapId: 'sprout-valley', limit: 50, distanceCm: 135, fanDeg: 40 }])
  assert.deepEqual(plan.steps, [])
  assert.equal(observationPlan(actions.felis50, {}).chests[0].limit, 50)
})

test('draft copies and new panels own independent slots', () => {
  const panel = { program: { view: { source: 'draft', slots: 4, groups: ['A', 'B'] } } }
  const initial = initialPanel(panel)
  assert.equal(initial[0].length, 8)
  initial[0][5] = 2
  const drafts = copyDraft(initial, 0)
  drafts[1][5] = 3
  assert.equal(drafts[0][5], 2)
  assert.equal(initialPanel(panel)[0][5], 0)
  assert.deepEqual(initialPanel({ ...panel, state: drafts }), drafts)
})
test('catalog filters compose with search and preserve the underlying order', () => {
  const rows = [
    { id: '01', name: 'Z', element: 'A', owned: true, skillGoal: 30, skillCount: 30, reached: true },
    { id: '02A', name: 'Y', element: 'B', owned: false, isVariant: true, skillGoal: 50, skillCount: 0, needsStarBond: true },
  ]
  assert.deepEqual(codexCards(rows, ['02A'], '2a', ['watched','unowned','variant','needStarBond','unreached'], 'id'), [rows[1]])
  assert.deepEqual(codexCards(rows, [], '', [], 'missing').map(r => r.id), ['02A', '01'])
  assert.deepEqual(codexCards(rows, [], 'a', ['owned','normal'], 'name'), [rows[0]])
  assert.deepEqual(codexCards(rows, [], '', ['watched'], 'name'), [])
  assert.deepEqual(rows.map(r => r.id), ['01','02A'])
})

function sample(file) {
  return JSON.parse(readFileSync(new URL('../../docs/workshop-plugin/' + file + '.json', import.meta.url), 'utf8'))
}
const program = sample('material-plan/plugin')
for (const [key, changes, expected] of sample('calculations')) {
  test('community calculation ' + key + JSON.stringify(changes), () => {
    const action = program.actions[key]
    const args = { ...defaults(action), ...changes }
    assert.ok(validArgs(action, args))
    assert.deepEqual(calculate(action, args).values, expected)
  })
}
test('presets preserve zero, false and independent edits across actions', () => {
  const presets = { plan: [{ ...defaults(program.actions.plan), owned: 0 }] }
  const data = initialPresets({ program, presets })
  assert.equal(data.plan[0].owned, 0)
  assert.equal(data.plan[0].double, false)
  data.plan[0].owned = 1
  assert.equal(presets.plan[0].owned, 0)
  assert.equal(data.budget[0].owned, 27)
  for (const rate of [0, NaN, 1.5, false, 1001]) assert.equal(validArgs(program.actions.plan, { ...data.plan[0], rate }), false)
})
test('preview does not run observations', () => {
  const { go, review } = sample('goto-check/plugin').actions
  for (const action of [go, review]) assert.throws(() => calculate(action, defaults(action)), /community.permission/)
  assert.throws(() => calculate(sample('map-check/plugin').actions.near, { radius: 10 }), /community.permission/)
  assert.throws(() => calculate(sample('patrol-request/plugin').actions.request, {}), /community.permission/)
  assert.throws(() => calculate(sample('world-ready/plugin'), { waitMs: 1000 }), /community.permission/)
  assert.throws(() => calculate(sample('scene-guide/plugin').actions.locate, { waitMs: 1000 }), /community.permission/)
  assert.throws(() => calculate(sample('world-signals/plugin').actions.onFoot, {}), /community.permission/)
})
test('map target uses numeric parameters and includes outside and timeout paths', () => {
  const { near, locate } = sample('map-check/plugin').actions
  const plan = observationPlan(near, { radius: 50 })
  assert.equal(plan.budget, 10000)
  assert.deepEqual(plan.steps[0][1], { pages: ['ap.world'], ms: 5000, frames: 2, attempts: 2,
    nav: { mapId: 'sprout-valley', mapVersion: '1', target: { x: 961.49213404, y: 557.65174876, radiusM: 50 } } })
  near.nodes.far = { ...locate.nodes.find, onMatch: 'nearby' }
  assert.equal(observationPlan(near, { radius: 50 }).budget, 15000)
  assert.deepEqual(plan.patrols, [])
})
test('a terminal patrol is visible even when the action needs no capture', () => {
  const { request, nearStart } = sample('patrol-request/plugin').actions
  const patrols = [{ mapId: 'sprout-valley', routeId: 'builtin-23c77363242e' }]
  assert.deepEqual(observationPlan(request, {}), { budget: 0, steps: [], patrols, destinations: [], rewards: [], results: [], chests: [] })
  assert.deepEqual(observationPlan(nearStart, {}).patrols, patrols)
  assert.equal(observationPlan(nearStart, {}).budget, 5000)
})
test('daily and mail always require the host and each has its own result source', () => {
  const { actions } = sample('reward-check/plugin')
  for (const category of ['daily', 'mail']) {
    const run = actions[category], read = actions[category + 'Result']
    assert.deepEqual(observationPlan(run, {}), { budget: 0, steps: [], patrols: [], destinations: [], rewards: [category], results: [], chests: [] })
    assert.deepEqual(observationPlan(read, defaults(read)).results, [{ action: category, node: 'claim', maxAgeSec: 900 }])
    for (const action of [run, read]) assert.throws(() => calculate(action, defaults(action)), /community.permission/)
  }
})
test('ground destination follows actual arguments and has no observation budget', () => {
  const { go, review } = sample('goto-check/plugin').actions
  const plan = observationPlan(go, { x: 123, y: 456, radius: 12 })
  assert.deepEqual(plan.destinations, [{ mapId: 'sprout-valley', mapVersion: '1', target: { x: 123, y: 456, radiusM: 12 } }])
  assert.equal(plan.budget, 0)
  assert.deepEqual(observationPlan(review, defaults(review)).results, [{ action: 'go', node: 'move', maxAgeSec: 900 }])
})
test('task results inspect all tails, preserving the fresh position check and the second confirmation', () => {
  const { follow, review } = sample('patrol-followup/plugin').actions
  const plan = observationPlan(follow, {})
  assert.equal(plan.budget, 5000)
  assert.deepEqual(plan.steps.map(([id]) => id), ['near'])
  assert.deepEqual(plan.patrols, [{ mapId: 'sprout-valley', routeId: 'builtin-23c77363242e' }])
  assert.deepEqual(observationPlan(review, {}).results, [{ action: 'follow', node: 'offer', maxAgeSec: 3600 }])
})
test('world conditions keep false values and include the mismatch branch in the budget', () => {
  const { battle, onFoot } = sample('world-signals/plugin').actions
  assert.equal(observationPlan(battle, defaults(battle)).budget, 6000)
  assert.deepEqual(observationPlan(onFoot, {}).steps, [['watch', {
    pages: ['ap.world'], frames: 3, attempts: 2, ms: 5000, where: { skillHud: true, mounted: false, combat: false },
  }]])
  battle.nodes.absent = { ...onFoot.nodes.watch, onMatch: 'seen' }
  assert.equal(observationPlan(battle, { waitMs: 10000 }).budget, 30000)
})
test('scene budgets follow the longest path including retries and shared destinations', () => {
  const { locate, back } = sample('scene-guide/plugin').actions
  assert.equal(observationPlan(locate, defaults(locate)).budget, 6000)
  const plan = observationPlan(back, defaults(back))
  assert.equal(plan.budget, 22000)
  assert.deepEqual(plan.steps.map(([key]) => key), ['start', 'watch'])
  assert.deepEqual(plan.steps[0][1].pages, ['ap.world', 'ap.menu', 'ap.map', 'ap.region'])
  assert.equal(observationPlan(back, { returnMs: 10000 }).budget, 30000)
  assert.equal(observationPlan(program.actions.plan, defaults(program.actions.plan)).steps.length, 0)
})
test('old world check still requests one frame and one attempt', () => {
  const world = sample('world-ready/plugin')
  assert.deepEqual(observationPlan(world, { waitMs: 2500 }).steps[0][1],
    { pages: ['ap.world'], frames: 1, attempts: 1, ms: 2500 })
})
