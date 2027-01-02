import test from 'node:test'
import { readFileSync } from 'node:fs'
import assert from 'node:assert/strict'
import { appendJobs, attendedIssue, compile, copy, dismissMigration, findPlan, flatten, fromJob, homeMigration, insert, migrateHome, parseLibrary, restoreLibrary, playlistForExport, readWorkflow, row, seedAction, serializeLibrary, switchWorldMap, valid, workflowFile, worldLevels, worldMaps } from '../src/workflowPlan.ts'
import { parseQueue } from '../src/queueMemory.ts'
import { listedRoutes, sortedRoutes, transferRoute } from '../src/map/routeOrder.ts'

const plan = (...rows) => ({ name: 'test', id: 'plan', rows })
const check = (...rows) => valid({ plans: [plan(...rows)], selected: 'plan' })

test('independent selections are copied and exchanged inside both branches, without sharing mutable arrays', () => {
  const item = { ...row('farm_shiny'), routeIds: ['a', 'b'], loopSource: 'custom', rounds: 3, intervalSec: 120 }
  const patrol = { ...row('patrol'), routeIds: ['c'], rounds: 2, resume: true }
  const branch = { ...row('condition'), body: [item], alternate: [patrol] }
  const duplicate = copy(branch)
  duplicate.body[0].routeIds.pop()
  duplicate.alternate[0].routeIds.push('d')
  const saved = readWorkflow(JSON.stringify(workflowFile(plan(branch, duplicate), '')), []).plan
  const [first, second] = saved.rows
  assert.deepEqual(first.body[0].routeIds, ['a', 'b'])
  assert.deepEqual(first.alternate[0].routeIds, ['c'])
  assert.deepEqual(second.body[0].routeIds, ['a'])
  assert.deepEqual(second.alternate[0].routeIds, ['c', 'd'])
  assert.equal(second.body[0].intervalSec, 120)
  assert.equal(second.body[0].loopSource, 'custom')
  assert.notEqual(first.body[0].id, second.body[0].id)
})

test('independent route fields reject ambiguous sources, malformed ids and invalid custom loops on import', () => {
  const item = { ...row('farm_shiny'), routeIds: ['a'], loopSource: 'custom', rounds: 1, intervalSec: 86400 }
  assert.ok(check(item))
  for (const routeIds of [[], ['a','a'], [' '], [1], 'a', Array.from({length:257}, (_, i) => String(i))])
    assert.ok(!check({ ...item, routeIds }))
  const file = workflowFile(plan(item), '')
  for (const change of [{ route: 'b' }, { map: 'felis' }, { lines: ['x'] }, { kind: 'mail' }, { kind: 'patrol' },
    { rounds: 0 }, { intervalSec: -1 }, { intervalSec: 86401 }, { loopSource: 'task' }, { sourcePack: { id: 'a' } }])
    assert.throws(() => readWorkflow(JSON.stringify({ ...file, plan: plan({ ...item, ...change }) }), []), /wf.badFile/)
})

test('multi-route patrol stays one step alongside legacy single and linked patrols', () => {
  const routes = [{ id: 'a', mapId: 'felis' }, { id: 'b', mapId: 'sprout-valley' }, { id: 'f', purpose: 'farm_shiny' }]
  const fixed = { ...row('patrol'), routeIds: ['b', 'a'], rounds: 2, resume: true, confirm: true }
  const page = [{ plugin: 'patrol', routeId: 'a', rounds: 7, resume: false, category: 'daily' }]
  const { jobs, workflow } = compile(plan(fixed, { ...row('patrol'), route: 'b' }, row('patrol')), page, '', routes)
  assert.deepEqual(jobs.map(j => [j.routeId, j.rounds, j.resume]), [['b',2,true], ['a',2,true], ['b',1,false], ['a',7,false]])
  assert.deepEqual(workflow.groups.map(g => [g.steps[0].count, g.steps[0].confirm]), [[2,true], [1,false], [1,false]])
  assert.throws(() => compile(plan({ ...fixed, routeIds: ['f'] }), page, '', routes), /wf.missingRoutes/)
})

test('local regrouping does not change the IDs, content or order of a fixed workshop playlist', () => {
  const catalog = ['p','q','a','b'].map((id, i) => ({ id, name: id, mapId: 'felis', source: i ? 'workshop' : 'builtin',
    purpose: i < 2 ? 'patrol' : 'farm_shiny', previewOnly: false }))
  const saved = plan({ ...row('patrol'), routeIds: ['p','q'], rounds: 1 },
    { ...row('farm_shiny'), routeIds: ['b','a'], loopSource: 'custom', rounds: 2 })
  const before = structuredClone(playlistForExport(saved, [], catalog, [], { rounds: 1 }))
  const groups = [{ mapId: 'felis', name: 'Custom', ids: ['q'] }]
  const changed = transferRoute(catalog.slice(0, 2), ['p','q'], groups, 'felis', 'p', 'Custom')
  const reordered = sortedRoutes(catalog, changed.order)
  assert.deepEqual(changed.checked, ['q','p'])
  assert.deepEqual(listedRoutes(reordered, ['p','b']).routes.map(r => r.id), ['q','a'])
  const after = playlistForExport(saved, [], reordered, [], { rounds: 1 })
  assert.deepEqual(after.routes.map(r => r.id), ['p','q','b','a'])
  assert.deepEqual(after, before)
  assert.throws(() => playlistForExport(saved, [], reordered.slice(1), [], { rounds: 1 }), /wf.missingRoutes/)
})

function hub(...modules) {
  const item = row('home')
  item.home.modules = modules
  return item
}

test('retired tasks are removed inside branches and dependent steps disabled', () => {
  const hatch = row('hatch')
  const first = { ...row('mail'), when: { source: hatch.id, field: 'remainingTime', op: 'gt', value: '0' } }
  const wait = { ...row('wait'), when: { source: first.id, field: 'completed', op: 'eq', value: 'true' } }
  const branch = { ...row('condition'), body: [row('mill'), row('mail')], alternate: [row('smelt'), row('daily')] }
  const file = workflowFile(plan(row('harvest'), hatch, first, wait, branch), '')
  const saved = readWorkflow(JSON.stringify(file), []).plan
  assert.deepEqual(flatten(saved.rows).map(r => r.kind), ['mail','wait','condition','mail','daily'])
  assert.equal(saved.rows[0].enabled, false)
  assert.equal(saved.rows[1].enabled, false)
  assert.equal(saved.rows[2].body[0].enabled, true)
})

test('shared farm and independent hub settings survive workflow exchange', () => {
  const farm = { ...row('farm'), route: 'ground', sharedFarm: true }
  const home = hub('mill','hatch')
  home.home.repeatModules = ['hatch']
  const saved = readWorkflow(JSON.stringify(workflowFile(plan(farm, home), '')), []).plan
  assert.equal(saved.rows[0].sharedFarm, true)
  assert.deepEqual(saved.rows[1].home, home.home)
  assert.equal(check({ ...home, sharedFarm: true }), false)
})

test('farm rotation preserves long attacks, slot changes and bounded waits', () => {
  const task = { ...row('farm'), smart: false, route: 'mixed-ground',
    axis: ['1', 'attack', 'hold', 'Shift', 'F', 'wait:0.05', 'wait:10', 'R'] }
  assert.ok(check(task))
  assert.deepEqual(fromJob({ plugin: 'farm', routeId: task.route, axis: task.axis }).axis, task.axis)
  assert.ok(check({ ...task, axis: Array(48).fill('Q') }))
  for (const axis of [[], Array(49).fill('E'), ['wait:0.04'], ['wait:10.1'], ['wait:NaN'], ['wait:1e0'], ['Ctrl'], [null]])
    assert.equal(check({ ...task, axis }), false)
})

test('duel modes and explicit roster permissions survive queues, workflows and route-free playlists', () => {
  const start = row('duel')
  const duel = { fill: false, replace: true, claim: false, lossLimit: 2 }
  const one = { plugin: 'duel', category: 'matches', quantity: 1, routeId: '', rounds: 1, resume: false, duel }
  assert.deepEqual(compile(plan(start), [], '').jobs, [one])
  const jobs = [one, { ...one, category: 'win', quantity: 4, duel: { ...duel, replace: false } },
    { ...one, category: 'map', quantity: 99, duel: { ...duel, fill: true, claim: true, lossLimit: 9 } },
    { ...one, category: 'daily' }, { ...one, category: 'weekly', quantity: 7 }]
  assert.deepEqual(parseQueue(JSON.stringify(jobs)), { jobs, issue: '' })
  const saved = readWorkflow(JSON.stringify(workflowFile(plan(...jobs.map(fromJob)), '')), []).plan
  assert.deepEqual(playlistForExport(saved, [], [], [], {}), { jobs, routes: [] })
  assert.notEqual(copy(start).duel, start.duel)
})

test('duel import rejects invalid targets, conflicting options and non-map claims', () => {
  const item = row('duel')
  const [one] = compile(plan(item), [], '').jobs
  assert.deepEqual(parseQueue(JSON.stringify([{ ...one, loop: false, intervalSec: 0 }])), { jobs: [one], issue: '' })
  for (const change of [{ category: 'other' }, { category: 'observe' }, { rounds: 2 }, { resume: true }, { routeId: 'path' }, { intervalSec: 60 },
    { quantity: 0 }, { quantity: 100 }, { quantity: 2.5 }, { duel: { ...item.duel, claim: true } },
    { duel: { ...item.duel, fill: 'false' } }, { category: 'map', duel: { ...item.duel, lossLimit: 10 } }]) {
    const job = { ...one, ...change }
    assert.equal(parseQueue(JSON.stringify([job])).issue, 'queue.damaged')
    assert.equal(check(fromJob(job)), false)
  }
  for (const change of [{ loop: true }, { loop: 0 }, { intervalSec: '0' }, { intervalSec: null }])
    assert.equal(parseQueue(JSON.stringify([{ ...one, ...change }])).issue, 'queue.damaged')
  assert.equal(check({ ...item, kind: 'daily' }), false)
})

test('duel workflow rounds and quantity stay fixed while outputs can feed later steps', () => {
  const first = row('daily')
  const match = row('duel')
  const binding = { source: first.id, field: 'count', op: 'bind', value: '' }
  for (const change of [{ binding, target: 'rounds' }, { bindings: { rounds: binding } }, { bindings: { quantity: binding } },
    { rounds: 0 }, { intervalSec: 60 }]) {
    const edited = { ...match, ...change }
    assert.equal(check(first, edited), false)
    assert.throws(() => compile(plan(first, edited), [], ''), /error.job/)
  }
  const next = { ...row('daily'), bindings: { rounds: { ...binding, source: match.id, field: 'actions' } } }
  assert.equal(check(match, next), true)
  assert.deepEqual(compile(plan(match, next), [], '').workflow.groups[1].steps[0].bindings, next.bindings)
})

test('world level tool restores the target for each map after switching and reloading', () => {
  const valley = { ...row('worldLevel'), map: 'sprout-valley', quantity: 5 }
  const city = switchWorldMap(valley, 'felis')
  assert.equal(city.quantity, 1)
  const { levels, ...draft } = JSON.parse(JSON.stringify({ ...city, quantity: 2 }))
  const back = switchWorldMap(draft, 'sprout-valley', levels)
  assert.equal(back.quantity, 5)
  assert.equal(switchWorldMap({ ...back, quantity: 3 }, 'felis', back.levels).quantity, 2)
})

test('world level nodes keep separate targets in workflows, queues and route-free playlists', () => {
  const jobs = [['felis', 5], ['sprout-valley', 1], ['felis', 3]].map(([category, quantity]) =>
    ({ plugin: 'worldLevel', routeId: '', category, quantity, rounds: 1, resume: false }))
  assert.deepEqual(parseQueue(JSON.stringify(jobs)), { jobs, issue: '' })
  const saved = readWorkflow(JSON.stringify(workflowFile(plan(...jobs.map(fromJob)), '')), []).plan
  assert.deepEqual(compile(saved, [], '').jobs, jobs)
  assert.deepEqual(playlistForExport(saved, [], [], [], {}), { jobs, routes: [] })
  const item = row('worldLevel')
  assert.ok(check(item))
  for (const bad of [{ map: '' }, { map: 'other' }, { route: 'line' }, { resume: true }, { rounds: 2 },
    ...[0, worldLevels(item.map).length + 1, 1.5, '2', undefined].map(quantity => ({ quantity }))]) {
    assert.equal(check({ ...item, ...bad }), false)
  }
})

test('every configured region retains its highest supported level in workflows and queues', () => {
  for (const map of worldMaps) {
    const quantity = worldLevels(map).at(-1)
    const node = { ...row('worldLevel'), map, quantity }
    assert.ok(check(node))
    const { jobs } = compile(plan(node), [], '')
    assert.deepEqual(parseQueue(JSON.stringify(jobs)).jobs, jobs)
    assert.equal(check({ ...node, quantity: quantity + 1 }), false)
  }
})

test('daily chests preserve segment order, map and resume while old rows run the active map', () => {
  const jobs = [['cave', 'map-b', false], ['seg-07', 'map-a', true], ['', '', true]].map(([routeId, category, resume]) =>
    ({ plugin: 'daily-chests', routeId, category, resume, rounds: 1 }))
  const rows = jobs.map(fromJob)
  assert.equal(rows[0].map, 'map-b')
  assert.equal(rows[2].map, undefined)
  const saved = readWorkflow(JSON.stringify(workflowFile(plan(...rows), '')), []).plan
  assert.deepEqual(compile(saved, [], '').jobs, jobs)
  assert.deepEqual(compile(plan(row('dailyChests')), [], '').jobs, [jobs[2]])
})

test('home migration reports only removed and newly disabled rows across both branches', () => {
  const old = row('hatch')
  const rule = { source: old.id, field: 'remainingTime', op: 'exists', value: '' }
  const child = row('mail')
  const branch = { ...row('condition'), rules: [rule], body: [child, row('smelt')], alternate: [row('mill')] }
  const off = { ...row('wait'), enabled: false, when: rule }
  const bound = { ...row('wait'), target: 'seconds', binding: { ...rule, op: 'bind', source: child.id } }
  const hubTask = { ...hub('mill'), bindings: { quantity: { ...rule, op: 'bind', source: off.id } } }
  const rows = [old, branch, off, bound, hubTask, { ...row('harvest'), enabled: false }, row('daily')]
  const original = structuredClone(rows)
  const migrated = migrateHome(rows)
  assert.deepEqual(rows, original)
  assert.deepEqual(migrated[homeMigration], {
    removed: ['hatch', 'smelt', 'mill', 'harvest'], disabled: ['condition', 'wait', 'home'],
  })
  assert.deepEqual(flatten(migrated.rows).map(r => [r.kind, r.enabled]), [
    ['condition', false], ['mail', true], ['wait', false], ['wait', false], ['home', false], ['daily', true],
  ])
  const file = workflowFile(plan(...rows), '')
  const imported = readWorkflow(JSON.stringify(file), [plan()]).plan
  assert.deepEqual(imported[homeMigration], migrated[homeMigration])
  assert.equal(imported.rows[2].binding.source, imported.rows[0].body[0].id)
  const library = appendJobs({ plans: [imported], selected: imported.id }, [{ plugin: 'rewards', category: 'daily', routeId: '', rounds: 1, resume: false }])
  assert.equal(library.plans[0][homeMigration], imported[homeMigration])
  const saved = JSON.parse(JSON.stringify(library)).plans[0]
  assert.deepEqual(Object.keys(saved).sort(), ['id', 'name', 'rows'])
  assert.deepEqual(migrateHome(saved.rows), { rows: saved.rows })
  assert.equal(readWorkflow(JSON.stringify(workflowFile(saved, '')), []).plan[homeMigration], undefined)
})

test('saving another plan preserves unread migrations by id until dismissed', () => {
  const plans = [plan(row('hatch')), { ...plan(row('mill')), id: 'other' }, { ...plan(row('smelt')), id: 'third' }]
  const initial = parseLibrary(JSON.stringify({ plans, selected: 'plan' }))
  const edited = appendJobs(initial, [{ plugin: 'rewards', category: 'mail', routeId: '', rounds: 1, resume: false }])
  const saved = JSON.parse(serializeLibrary(edited))
  assert.deepEqual(Object.keys(saved.plans[1]).sort(), ['id', 'name', 'rows'])
  saved.plans.reverse()
  saved.pendingHome.third.disabled = ['unknown']
  const restored = parseLibrary(JSON.stringify(saved))
  assert.equal(restored.plans[0][homeMigration], undefined)
  assert.deepEqual(restored.plans[1][homeMigration], { removed: ['mill'], disabled: [] })
  assert.deepEqual(restored.plans[2][homeMigration], { removed: ['hatch'], disabled: [] })
  assert.equal(workflowFile(restored.plans[1], '').plan[homeMigration], undefined)
  const closed = dismissMigration({ ...restored, selected: 'other' })
  const next = parseLibrary(serializeLibrary(closed))
  assert.equal(next.plans[1][homeMigration], undefined)
  assert.deepEqual(next.plans[2][homeMigration], restored.plans[2][homeMigration])
  assert.equal('pendingHome' in JSON.parse(serializeLibrary(dismissMigration({ ...next, selected: 'plan' }))), false)
})

test('retired loop from the old queue leaves no surviving unchecked task', () => {
  const { jobs } = parseQueue(JSON.stringify([{ plugin: 'hatch', loop: true, rounds: 1, resume: false }]))
  const migrated = migrateHome(jobs.map(fromJob))
  assert.deepEqual(migrated[homeMigration], { removed: ['hatch'], disabled: [] })
  assert.deepEqual(migrated.rows, [])
})

test('home daily template imports and compiles without local routes', () => {
  const file = readFileSync(new URL('../../docs/workflows/home-daily.workflow.json', import.meta.url), 'utf8')
  const { plan, clock } = readWorkflow(file, [])
  const { jobs } = compile(plan, [], clock)
  assert.deepEqual(jobs.map(j => j.plugin), ['home'])
  assert.deepEqual(jobs[0].home.smelt.map(o => o.recipe), [0, 0, 3, -1, 0, 0, 3, -1, 6, 5, 4, -1])
  assert.equal(jobs[0].recipes[0], 6)
  assert.deepEqual(jobs[0].home.repeatModules, ['smelt','mill','hatch'])
  assert.ok(jobs[0].home.harvest)
})

test('whole-building revisit is opt-in and leaves subsequent steps runnable', () => {
  const home = hub('hatch')
  assert.equal(home.home.repeat, false)
  delete home.home.repeatModules // Existing drafts only stored the global switch.
  home.home.repeat = true
  const { jobs } = compile(plan(home, row('mail')), [], '')
  assert.deepEqual(jobs[0].home.repeatModules, ['hatch'])
  assert.ok(!jobs[0].loop)
  assert.equal(jobs[1].plugin, 'rewards')
  assert.ok(!check(hub('unknown')) && !check(hub('mill','mill')))
  assert.throws(() => compile(plan(hub()), [], ''), /hub.select/)
})

test('module revisits survive export, compile independently and reject invalid choices', () => {
  const home = hub('craft','cook','mill','hatch')
  home.home.repeatModules = ['mill','hatch']
  const saved = readWorkflow(JSON.stringify(workflowFile(plan(home), '')), []).plan
  const { jobs } = compile(saved, [], '')
  saved.rows[0].home.repeatModules.pop()
  assert.deepEqual(jobs[0].home.repeatModules, ['mill','hatch'])
  assert.equal(jobs[0].home.repeat, false)
  home.home.repeatModules = ['mill','mill']
  assert.equal(check(home), false)
  home.home.repeatModules = ['unknown']
  assert.equal(check(home), false)
})

test('seed settings are optional, independent and validated on exchange', () => {
  const card = hub('seed')
  assert.deepEqual(card.home.seed, { buy: true, add: true, high: false, intervalMinutes: 120 })
  assert.deepEqual(card.home.repeatModules, [])
  const step = copy(card)
  step.home.seed.intervalMinutes = 1440
  step.home.repeatModules.push('seed')
  const saved = readWorkflow(JSON.stringify(workflowFile(plan(step), '')), []).plan
  const [job] = compile(saved, [], '').jobs
  assert.deepEqual(job.home, step.home)
  assert.equal(card.home.seed.intervalMinutes, 120)
  assert.deepEqual(card.home.repeatModules, [])
  card.home.seed.intervalMinutes = 1
  assert.ok(check(card))
  for (const intervalMinutes of [0, 1441, 1.5, '30']) {
    card.home.seed.intervalMinutes = intervalMinutes
    assert.equal(check(card), false)
  }
  card.home.seed.intervalMinutes = 120
  for (const key of ['buy','add','high']) assert.equal(check({ ...card, home: { ...card.home, seed: { ...card.home.seed, [key]: 1 } } }), false)
  delete card.home.seed
  assert.ok(check(card))
})

test('immediate seed actions isolate a single operation from the card schedule', () => {
  const { home } = hub('mill', 'seed')
  home.harvest = home.seed.high = true
  home.repeatModules = ['seed', 'mill']
  for (const action of ['buy', 'add']) {
    const [job] = compile(plan(seedAction(home, action)), [], '').jobs
    assert.deepEqual(job.home.modules, ['seed'])
    assert.deepEqual(job.home.repeatModules, [])
    assert.ok(!job.home.harvest && !job.rescan)
    assert.deepEqual(job.home.seed, { buy: action === 'buy', add: action === 'add', high: true, intervalMinutes: 120 })
  }
  assert.ok(home.seed.buy && home.seed.add)
})

test('independent queues, repeated recipes, quality and MAX survive copies', () => {
  const r = hub('craft','cook','smelt','textile')
  for (const [key, basic, shop] of [['craft',12,24],['cook',40,48],['smelt',4,7],['textile',1,2]]) {
    const orders = r.home[key]
    assert.ok(orders.length === 12 && orders.every(o => o.quantity === 0 && o.recipe === -1))
    orders[0].recipe = basic - 1
    orders[1] = {recipe: basic - 1, quantity: 500, high: key === 'cook'}
    orders[8].recipe = shop - 1
    const other = copy(r)
    other.home[key][1].quantity = 501
    assert.ok(check(r) && !check(other))
    other.home[key][1] = {recipe: basic, quantity: 0}
    assert.ok(!check(other))
  }
  const saved = readWorkflow(JSON.stringify(workflowFile(plan(r), '')), []).plan
  assert.deepEqual(fromJob(compile(saved, [], '').jobs[0]).home, r.home)
})

test('harvest-only works without selecting a production module', () => {
  const r = hub()
  r.home.harvest = true
  assert.equal(compile(plan(r), [], '').jobs[0].home.harvest, true)
})

test('power stays last, cannot be nested or duplicated, and copies are disarmed', () => {
  const power = row('shutdown')
  assert.equal(power.enabled, false)
  power.enabled = true
  const group = row('loop')
  const list = insert([power], group)
  assert.deepEqual(insert(list, power), [group, power])
  assert.deepEqual(insert(list, power, group.id), list)
  assert.equal(copy(power).enabled, false)
  assert.equal(check(power, group), false)
  assert.throws(() => compile(plan(power), [], ''), /wf.powerOnly/)
})
test('empty loops and groups without selected children are skipped without changing the plan', () => {
  const group = row('loop')
  group.body = [row('wait')]
  assert.ok(check(group, copy(group)))
  assert.equal(check(group, group), false)
  assert.equal(check({ ...group, body: [copy(group)] }), false)
  group.body[0].enabled = false
  const empty = { ...row('loop'), gap: 3600 }
  const original = plan(empty, row('daily'), group, row('mail'))
  const { jobs, workflow } = compile(original, [], '')
  assert.deepEqual(jobs.map(j => j.category), ['daily', 'mail'])
  assert.deepEqual(workflow.groups.map(g => g.steps[0].id), [original.rows[1].id, original.rows[3].id])
  assert.equal(original.rows.length, 4)
  assert.throws(() => compile(plan(group, empty), [], ''), /wf.noTasks/)
  assert.throws(() => compile(plan(empty, { ...row('shutdown'), enabled: true }), [], ''), /wf.powerOnly/)
})
test('patrol keeps original route order and does not expand repeats into the job array', () => {
  const group = row('loop')
  group.repeats = 999
  group.body = [{ ...row('patrol'), repeats: 99, gap: 20, skip: true, rounds: 3 }, row('wait')]
  const source = ['b','a'].map(routeId => ({ routeId, plugin: 'patrol', rounds: 1, resume: true, category: 'daily' }))
  const { jobs, workflow } = compile(plan(group, { ...row('daily'), enabled: false }, row('mail')), source, '05:30')
  assert.deepEqual(jobs.slice(0, 2), source.map(j => ({ ...j, rounds: 3 })))
  assert.equal(jobs.length, 3)
  assert.equal(jobs[2].category, 'mail')
  assert.equal(workflow.clock, '05:30')
  assert.equal(workflow.groups[0].rounds, 999)
  assert.deepEqual(workflow.groups[0].steps.map(s => s.count), [2, 0])
  assert.equal(workflow.groups[0].steps[0].skip, true)
  assert.equal(workflow.groups[0].steps[0].gap, 20)
  assert.throws(() => compile(plan(row('patrol')), [], ''), /wf.noRoute/)
})
test('selected patrols isolate failures per row and a linked selection shares one skip decision', () => {
  const jobs = ['a', 'b', 'c'].map(routeId => ({ plugin: 'patrol', routeId, rounds: 1, resume: false, category: 'daily' }))
  const target = plan()
  const separate = appendJobs({ plans: [target], selected: target.id }, jobs).plans[0]
  separate.rows[1].skip = true
  const steps = p => compile(p, jobs, '').workflow.groups.flatMap(g => g.steps.map(s => [s.count, s.skip]))
  assert.deepEqual(steps(separate), [[1, false], [1, true], [1, false]])
  assert.deepEqual(steps(plan({ ...row('patrol'), skip: true }, row('mail'))), [[3, true], [1, false]])
})

test('home tasks preserve recipe order and hatch scan', () => {
  const { jobs } = compile(plan({ ...hub('mill'), recipes: [5, 1], high: true }, { ...hub('hatch'), rescan: true }), [], '')
  assert.deepEqual(jobs[0].recipes, [5, 1])
  assert.equal(jobs[0].preferHighQuality, true)
  assert.equal(jobs[1].rescan, true)
})

test('import preserves job options and inserts before shutdown only in the selected plan', () => {
  const first = plan(row('wait'))
  const selected = { ...plan(row('shutdown')), id: 'selected' }
  const jobs = [
    { plugin: 'patrol', routeId: 'a', resume: true, rounds: 4, category: 'daily' },
    { plugin: 'rewards', routeId: '', resume: false, rounds: 3, category: 'mail' },
    ...compile(plan({ ...hub('mill'), recipes: [2, 0], quantity: 3, high: true }, { ...hub('hatch'), rescan: true }), [], '').jobs,
  ]
  const data = appendJobs({ plans: [first, selected], selected: selected.id }, jobs)
  assert.ok(valid(data))
  assert.equal(data.plans[0], first)
  assert.equal(data.plans[1].rows.at(-1).kind, 'shutdown')
  assert.deepEqual(compile(data.plans[1], [], '').jobs, jobs)
  const extra = appendJobs(data, [{ ...jobs[3], loop: true }])
  assert.equal(extra.plans[1].rows.at(-2).enabled, false)
})

test('playlist origin follows each copied step and expanded job, not the plugin or active version', () => {
  const first = { id: 'demo', version: '1.0.0' }
  const next = { ...first, version: '2.0.0' }
  const egg = { plugin: 'egg', category: 'felis', routeId: '', rounds: 1, resume: false }
  const data = appendJobs({ plans: [plan(row('egg'))], selected: 'plan' },
    [{ ...egg, sourcePack: first }, { ...egg, sourcePack: next }])
  const local = JSON.parse(JSON.stringify(data)).plans[0]
  local.rows.push(copy(local.rows[1]), { ...row('farm'), farmRoutes: ['a', 'b'], sourcePack: next })
  assert.ok(check(...local.rows))
  const { jobs } = compile(local, [], '')
  assert.deepEqual(jobs.map(j => j.plugin), ['egg', 'egg', 'egg', 'egg', 'farm', 'farm'])
  assert.deepEqual(jobs.map(j => j.sourcePack), [undefined, first, next, first, next, next])
})

test('playlist batches keep their order, boundaries and timing, independent of the live farm selection', () => {
  const sourcePack = { id: 'demo', version: '1.0.0' }
  const base = { plugin: 'farm_shiny', routeId: '', rounds: 3, intervalSec: 12, resume: false, sourcePack }
  const batches = [{ ...base, lines: ['b', 'a'], routeId: 'unused' }, { ...base, lines: ['a'], rounds: 2, intervalSec: 45 }]
  const data = appendJobs({ plans: [plan()], selected: 'plan' }, batches)
  batches[0].lines.reverse()
  const local = JSON.parse(JSON.stringify(data)).plans[0]
  assert.ok(check(...local.rows))
  assert.equal(local.rows.length, 2)
  assert.equal(local.rows[0].route, '')
  const live = { lines: [{ id: 'other', mapId: 'felis' }], loop: { rounds: 0, settings: { scan: true } } }
  const { jobs, workflow } = compile(local, [], '', [], live)
  assert.deepEqual(jobs.map(j => [j.lines, j.rounds, j.intervalSec, j.sourcePack]),
    [[['b', 'a'], 3, 12, sourcePack], [['a'], 2, 45, sourcePack]])
  assert.deepEqual(workflow.groups.map(g => g.steps[0].count), [1, 1])
  assert.deepEqual(jobs[0].farmSettings, live.loop.settings)
  const shared = readWorkflow(JSON.stringify(workflowFile(local, '')), []).plan
  assert.deepEqual(compile(shared, [], '').jobs.map(j => j.lines), [['b', 'a'], ['a']])
  const exported = playlistForExport(shared, [], [{ id: 'a' }, { id: 'b' }], [], live.loop)
  assert.deepEqual(exported.routes.map(r => r.id), ['b', 'a'])
  assert.ok(exported.jobs.every(j => !j.sourcePack && !j.farmSettings))
  assert.throws(() => playlistForExport(local, [], [{ id: 'b' }], live.lines, live.loop), /wf.missingRoutes/)
})

test('invalid or lost playlist batches cannot fall back to checked farm lines', () => {
  const task = { ...row('farm_shiny'), sourcePack: { id: 'demo', version: '1.0' }, rounds: 1 }
  const live = { lines: [{ id: 'other', mapId: 'felis' }], loop: { rounds: 1 } }
  assert.throws(() => compile(plan(task), [], '', [], live), /pack.routeUnavailable/)
  assert.throws(() => workflowFile(plan(task), ''), /pack.routeUnavailable/)
  assert.throws(() => compile(plan({ ...task, lines: ['a'], rounds: 0 }), [], '', [], live), /wf.farmShinyUnbounded/)
  for (const lines of [[], ['a', 'a'], [''], [1], Array.from({ length: 257 }, (_, i) => String(i))])
    assert.ok(!check({ ...task, lines }))
  assert.ok(!check({ ...task, lines: ['a'], intervalSec: 86401 }))
  assert.ok(!check({ ...row('patrol'), lines: ['a'] }))
})

test('workflow exchange omits origin; playlist keeps it until the host checks embedded routes', () => {
  const sourcePack = { id: 'sample', version: '1.2.3' }
  const task = { ...hub('hatch'), sourcePack }
  const nested = plan({ ...row('loop'), body: [{ ...row('condition'), body: [task], alternate: [copy(task)] }] })
  const file = workflowFile(nested, '')
  assert.equal(file.version, 3)
  assert.ok(!JSON.stringify(file).includes('sourcePack'))
  assert.ok(!flatten(readWorkflow(JSON.stringify(file), []).plan.rows).some(r => r.sourcePack))
  assert.equal(workflowFile(plan(task), '').version, 1)
  assert.deepEqual(playlistForExport(plan(task), [], [], [], { rounds: 1 }).jobs[0].sourcePack, sourcePack)
  assert.equal(flatten(nested.rows).filter(r => r.sourcePack).length, 2)
  file.plan.rows[0].body[0].alternate[0].sourcePack = sourcePack
  assert.throws(() => readWorkflow(JSON.stringify(file), []), /wf.badFile/)
})

test('shared workflows preserve settings, isolate IDs and require shutdown opt-in', () => {
  const task = { ...row('patrol'), route: 'route-7', map: 'area', skip: true, gap: 20, repeats: 3, confirm: true }
  const group = { ...row('loop'), body: [task, { ...row('wait'), enabled: false }] }
  const original = plan(row('loop'), group, { ...row('shutdown'), enabled: true })
  const file = JSON.stringify(workflowFile(original, '08:15'))
  const result = readWorkflow(file, [original])
  assert.equal(result.plan.name, 'test (2)')
  assert.equal(result.clock, '08:15')
  assert.equal(result.disarmed, true)
  assert.equal(result.plan.rows.at(-1).enabled, false)
  assert.equal(result.plan.rows[1].body[1].enabled, false)
  assert.notEqual(result.plan.rows[1].body[0].id, task.id)
  assert.deepEqual({ ...result.plan.rows[1].body[0], id: task.id }, task)
  assert.ok(valid({ plans: [original, result.plan], selected: result.plan.id }))
  const { jobs, workflow } = compile(result.plan, [], result.clock)
  assert.equal(jobs.length, 1)
  assert.equal(workflow.groups.length, 1)
  assert.equal(workflow.shutdown, 0)
})
test('reject malformed, incompatible and nested workflow files', () => {
  const file = workflowFile(plan(row('daily')), '')
  for (const bad of [null, {}, { ...file, version: 2 }, { ...file, clock: '24:00' },
    workflowFile(plan({ ...row('wait'), seconds: -1 }), ''),
    workflowFile(plan({ ...row('loop'), body: [row('loop')] }), '')]) {
    assert.throws(() => readWorkflow(JSON.stringify(bad), []), /wf.badFile/)
  }
  assert.throws(() => readWorkflow('{', []), /wf.badFile/)
})
test('typed workflow copies references and keeps conditions when compiling', () => {
  const hatch = hub('hatch')
  const binding = { source: hatch.id, field: 'remainingTime', op: 'bind', value: '' }
  const wait = { ...row('wait'), target: 'seconds', binding, when: { ...binding, op: 'exists' } }
  const file = workflowFile(plan(hatch, wait), '')
  assert.equal(file.version, 2)
  const imported = readWorkflow(JSON.stringify(file), []).plan
  const [source, target] = imported.rows
  assert.notEqual(source.id, hatch.id)
  assert.equal(target.binding.source, source.id)
  assert.equal(compile(imported, [], '').workflow.groups[1].steps[0].when.source, source.id)
  assert.throws(() => compile(plan(wait, hatch), [], ''), /wf.invalidVariable/)
  assert.throws(() => compile(plan({ ...hatch, enabled: false }, wait), [], ''), /wf.invalidVariable/)
})
test('v3 nested branches keep both paths, loop and multiple targets across import', () => {
  const a = row('daily')
  const bind = field => ({ source: a.id, field, op: 'bind', value: '' })
  const rules = [{ ...bind('count'), op: 'gt', value: '0' }, { ...bind('error'), op: 'exists', or: true }]
  const mill = { ...hub('mill'), bindings: { quantity: bind('count'), high: bind('completed') } }
  const inner = { ...row('condition'), rules, body: [mill], alternate: [row('mail')] }
  const outer = { ...row('condition'), rules, body: [row('wait')], alternate: [inner] }
  const file = workflowFile(plan(a, { ...row('loop'), body: [outer] }), '')
  assert.equal(file.version, 3)
  const imported = readWorkflow(JSON.stringify(file), []).plan
  const { workflow, jobs } = compile(imported, [], '')
  const steps = workflow.groups[1].steps
  assert.deepEqual(steps.map(s => s.path.map(p => p.else)), [[false],[true,false],[true,true]])
  assert.equal(steps[1].bindings.high.source, imported.rows[0].id)
  assert.equal(steps[1].bindings.quantity.source, imported.rows[0].id)
  assert.equal(steps[2].path[1].rules[1].source, imported.rows[0].id)
  assert.equal(jobs.length, 3)
  assert.equal(workflow.groups[1].rounds, 2)
  assert.throws(() => compile(plan(a, { ...outer, rules: undefined }), [], ''), /wf.invalidVariable/)
  assert.throws(() => compile(plan(a, { ...outer, body: [mill], alternate: [{ ...row('wait'),
    rules: [{ ...rules[0], source: mill.id }] }] }), [], ''), /wf.invalidVariable/)
})


test('farm preserves route order, independent timeout and failure policy', () => {
  const item = { ...row('farm'), seconds: 75, skip: true }
  const result = compile(plan(item), ['a','b'].map(routeId => ({ routeId, resume: true })), '')
  assert.deepEqual(result.jobs.map(j => [j.plugin,j.routeId,j.fightSeconds,j.resume]), [['farm','a',75,false],['farm','b',75,false]])
  assert.equal(result.workflow.groups[0].steps[0].skip,true)
  assert.throws(() => compile(plan(item), [], ''), /wf.noRoute/)
  assert.equal(check({ ...item, seconds: 601 }), false)
})

test('farm order and action settings survive sharing and override live selection', () => {
  const task = { ...row('farm'), farmRoutes: ['b','a'], axis: ['2','Q','attack'], dwell: 16, delay: 450, cooldown: 12, deathRetryCount:2 }
  const saved = readWorkflow(JSON.stringify(workflowFile(plan(task),'12:00')), [])
  const jobs = compile(saved.plan,[{ routeId: 'c' }],'').jobs
  assert.deepEqual(jobs.map(j => j.routeId), ['b','a'])
  assert.deepEqual(jobs[1].axis,task.axis)
  assert.equal(jobs[0].dwell,16)
  assert.equal(jobs[1].deathRetryCount,2)
  assert.equal(check({ ...task, deathRetryCount:3 }),false)
  assert.equal(check({ ...task, deathRetryCount:1.5 }),false)
  assert.equal(check({ ...task, axis: ['F10'] }),false)
  assert.equal(check({ ...task, delay: -1 }),false)
})

test('v3 preserves farm options and variable links in a nested alternative, ignoring disabled parents', () => {
  const source = row('daily')
  const rules = [{ source: source.id, field: 'completed', op: 'eq', value: 'true' }]
  const farm = { ...row('farm'), farmRoutes: ['a','b'], deathRetryCount: 2, seconds: 120 }
  const inner = { ...row('condition'), rules, alternate: [farm] }
  const branch = { ...row('condition'), rules, body: [inner] }
  const loop = { ...row('loop'), body: [branch] }
  const file = workflowFile(plan(source, loop), '')
  assert.equal(file.version, 3)
  const loaded = readWorkflow(JSON.stringify(file), []).plan
  assert.deepEqual(flatten(loaded.rows, true).map(r => r.kind), ['daily','loop','condition','condition','farm'])
  const { jobs, workflow } = compile(loaded, [], '')
  assert.deepEqual(jobs.slice(1).map(j => [j.plugin, j.routeId, j.fightSeconds, j.deathRetryCount]),
    [['farm','a',120,2],['farm','b',120,2]])
  const path = workflow.groups[1].steps[0].path
  assert.deepEqual(path.map(b => b.else), [false,true])
  assert.equal(path[1].rules[0].source, loaded.rows[0].id)
  loaded.rows[1].body[0].enabled = false
  assert.equal(flatten(loaded.rows, true).some(r => r.kind === 'farm'), false)
  assert.equal(compile(loaded, [], '').jobs.length, 1)
})

test('egg selection preserves the map, fixed nests and optional suspects through exchange', () => {
  const selected = { ...row('egg'), map: 'felis', targets: ['promilia:101:egg:150217'], rescan: true }
  const saved = readWorkflow(JSON.stringify(workflowFile(plan(row('egg'), selected), '')), []).plan
  const { jobs } = compile(saved, [], '')
  assert.equal(jobs[0].category, 'sprout-valley')
  assert.equal(jobs[0].targets, undefined)
  assert.equal(jobs[0].rescan, false)
  assert.equal(jobs[1].category, 'felis')
  assert.equal(jobs[1].plugin, 'egg')
  assert.equal(fromJob(jobs[1]).rescan, true)
  assert.deepEqual(fromJob(jobs[1]).targets, selected.targets)
  assert.ok(!check({ ...selected, targets: [] }))
  assert.ok(!check({ ...selected, targets: ['a', 'a'] }))
  assert.ok(!check({ ...selected, map: 'other' }))
  assert.ok(!check({ ...selected, route: 'unrelated' }))
})

test('external commands name a saved plan exactly and never choose between repeated names', () => {
  const saved = [{ id: 'a', name: 'Daily', rows: [] }, { id: 'b', name: ' Twice ', rows: [] }, { id: 'c', name: 'Twice', rows: [] }]
  assert.equal(findPlan(saved, 'Daily').id, 'a')
  assert.equal(findPlan(saved, 'c').id, 'c')
  assert.throws(() => findPlan(saved, 'daily'), /cli\.notFound/)
  assert.throws(() => findPlan(saved, 'Twice'), /cli\.duplicate/)
})

test('external commands refuse plans that need somebody at the screen, ignoring disabled rows', () => {
  const confirm = { ...row('patrol'), route: 'a', confirm: true }
  assert.equal(attendedIssue(plan({ ...row('loop'), body: [confirm] })), 'cli.confirm')
  assert.equal(attendedIssue(plan({ ...confirm, enabled: false }, row('mail'), row('shutdown'))), '')
  assert.equal(attendedIssue(plan(row('mail'), { ...row('shutdown'), enabled: true })), 'cli.shutdown')
})

const community = { source: 'hub', id: 'demo', version: '1.0', plan: 'daily', digest: 'a'.repeat(64), grant: 'b'.repeat(32) }
const authorized = { plugin: 'rewards', category: 'daily', routeId: '', rounds: 1, resume: false, community }

test('one-way storage migration preserves legacy flags and isolates nested grants on downgrade', () => {
  const plain = JSON.stringify({ plans: [plan(row('daily'))], selected: 'plan' })
  const old = restoreLibrary(null, plain)
  assert.equal(old.migrate, undefined)
  assert.equal(old.data.importedQueue, undefined)
  const branch = { ...row('condition'), enabled: false, alternate: [fromJob(authorized)] }
  const preview = serializeLibrary({ plans: [plan(branch)], selected: 'plan' })
  const migration = restoreLibrary(null, preview)
  assert.equal(migration.migrate, preview)
  const current = restoreLibrary(migration.migrate, plain)
  assert.equal(current.migrate, undefined)
  assert.equal(current.data.importedQueue, true)
  assert.deepEqual(current.data.plans[0].rows[0].alternate[0].community, community)
  assert.throws(() => restoreLibrary('{}', plain), /queue.damaged/)
  assert.throws(() => restoreLibrary('', plain))
  assert.throws(() => restoreLibrary(null, '{}'), /queue.damaged/)
  assert.equal(restoreLibrary(null, null).data, undefined)
})

test('authorized rows survive local storage and retain conditional execution inside a group', () => {
  const source = row('mail')
  const rule = { source: source.id, field: 'status', op: 'exists', value: '' }
  const task = { ...fromJob(authorized), skip: true, rules: [rule] }
  const branch = { ...row('condition'), rules: [rule], alternate: [task] }
  const group = { ...row('loop'), body: [branch], repeats: 3 }
  const raw = serializeLibrary({ plans: [plan(source, group)], selected: 'plan' })
  const saved = parseLibrary(raw).plans[0]
  const { jobs, workflow } = compile(saved, [], '')
  assert.deepEqual(jobs[1], authorized)
  const { rounds, steps: [step] } = workflow.groups[1]
  assert.equal(rounds, 3)
  assert.equal(step.path[0].else, true)
  assert.equal(step.skip, true)
  assert.deepEqual(step.rules, [rule])
  group.enabled = false
  const p = plan(source, group)
  assert.throws(() => copy(group), /community.flowLocked/)
  assert.throws(() => workflowFile(p, ''), /community.flowLocked/)
  assert.throws(() => playlistForExport(p, [], [], [], {}), /community.flowLocked/)
  const file = { format: 'apap-next.workflow', version: 3, clock: '', plan: p }
  assert.throws(() => readWorkflow(JSON.stringify(file), []), /wf.badFile/)
  const ordinary = row('home')
  ordinary.home.community = community
  assert.throws(() => readWorkflow(JSON.stringify({ ...file, version: 1, plan: plan(ordinary) }), []), /wf.badFile/)
  assert.equal(parseQueue(JSON.stringify([authorized])).jobs.length, 0)
})

test('authorized tasks reject parameter bindings and direct repeats', () => {
  const src = row('daily')
  const binding = { source: src.id, field: 'goal', op: 'bind', value: '' }
  for (const edit of [{ binding, target: 'rounds' }, { bindings: { rounds: binding } }, { rounds: 2 }, { repeats: 2 }]) {
    const task = { ...fromJob(authorized), ...edit }
    assert.equal(check(src, task), false)
    assert.throws(() => compile(plan(src, task), [], ''), /community.flowLocked/)
  }
})

test('authorized patrol and home jobs keep fixed inputs after enqueue and restore', () => {
  const home = { ...row('home').home, modules: ['mill'], repeatModules: ['mill'], seed: null }
  for (const job of [
    { ...authorized, plugin: 'patrol', routeId: 'builtin-23c77363242e', category: '' },
    { ...authorized, plugin: 'home', home, recipes: [4], quantity: 6, category: '' },
    { ...authorized, category: 'mail' }
  ]) {
    const library = appendJobs({ plans: [plan()], selected: 'plan' }, [job])
    const p = parseLibrary(serializeLibrary(library)).plans[0]
    const { jobs } = compile(p, [], '')
    assert.equal(jobs.length, 1)
    for (const key of ['plugin', 'category', 'routeId', 'community', 'recipes', 'quantity', 'rounds'])
      assert.deepEqual(jobs[0][key], job[key])
    assert.deepEqual(jobs[0].home?.repeatModules, job.home?.repeatModules)
  }
})
