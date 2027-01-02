import test from 'node:test'
import assert from 'node:assert/strict'
import { newAxisPlan, readFarmSetup, replaceAxisPlan, separateBoss, withAxisPlans } from '../src/farmAxisPlans.ts'
import { compile, farmJobs, farmPreferences, playlistForExport, readFarmSettings, row } from '../src/workflowPlan.ts'
import { parseQueue } from '../src/queueMemory.ts'

const line = { id: 'a', mapId: 'felis', purpose: 'farm_mixed', previewOnly: false }
const restore = ({ loop, axes }) => readFarmSetup(JSON.stringify({ ...loop, axes }), 'Default')
const legacy = JSON.stringify({ rounds: 4, multi: true, cooldownMin: 6, settings: {
  smart: false, axis: ['E', 'attack'], delay: 280, shinyAxis: true, findAction: 'pause', deathRetryCount: 2,
  rotation: { smart_mash_main_char: 2, use_e: false, skill_cooldowns: { 2: { e: 1, r: 2 } } },
} })

test('one default plan migrates the old rotation, including party-only and damaged preferences', () => {
  const setup = readFarmSetup(legacy, 'Default')
  const { loop, axes } = setup
  assert.equal(axes.plans.length, 1)
  assert.equal(axes.plans[0].name, 'Default')
  assert.equal(axes.plans[0].separate, false)
  assert.equal(loop.settings.bossAxis, undefined)
  assert.equal(loop.settings.shinyAxis, true)
  assert.deepEqual(loop.settings.axis, ['E', 'attack'])
  assert.deepEqual(loop.settings.rotation.smart_mash_chars, [2])
  assert.deepEqual(restore(setup), setup)
  assert.equal(readFarmSetup('{"party":{"main":3}}', 'Default').loop.settings.rotation.smart_mash_main_char, 3)
  assert.deepEqual(readFarmSetup('bad', 'Default').axes.plans, [newAxisPlan('Default')])
})

test('first split takes an independent copy and relinking keeps a local-only Boss draft', () => {
  const { loop, axes } = readFarmSetup(legacy, 'Default')
  const plan = separateBoss(axes.plans[0], true)
  assert.deepEqual(plan.boss, plan.normal)
  plan.boss.rotation.skill_cooldowns[2].r = 4
  plan.boss.axis.push('R')
  assert.equal(plan.normal.rotation.skill_cooldowns[2].r, 2)
  assert.deepEqual(plan.normal.axis, ['E', 'attack'])
  const linked = restore(withAxisPlans(loop, replaceAxisPlan(axes, separateBoss(plan, false))))
  assert.equal('bossAxis' in linked.loop.settings, false)
  assert.deepEqual(separateBoss(linked.axes.plans[0], true), plan)
})

test('switching plans replaces every axis field, preserves general settings and leaves queued jobs intact', () => {
  const { loop, axes } = readFarmSetup(legacy, 'Default')
  const second = separateBoss(newAxisPlan('Solo'), true)
  second.preferRouteAxis = true
  second.boss = { ...second.boss, smart: false, delay: 140, axis: ['3', 'R', 'wait:0.5', 'hold'] }
  const active = restore(withAxisPlans(loop, { plans: [...axes.plans, second], selected: 1 }))
  const settings = active.loop.settings
  assert.equal(settings.preferRouteAxis, true)
  assert.equal(settings.shinyAxis, false)
  assert.equal(settings.smart, true)
  assert.equal(settings.axis, undefined)
  assert.deepEqual(settings.bossAxis, second.boss)
  assert.equal(settings.findAction, 'pause')
  assert.equal(settings.deathRetryCount, 2)
  assert.equal(active.loop.rounds, 4)
  const queued = farmJobs([line], active.loop)
  const back = withAxisPlans(active.loop, { ...active.axes, selected: 0 })
  assert.deepEqual(back.loop, loop)
  assert.deepEqual(parseQueue(JSON.stringify(queued)).jobs, queued)
  assert.deepEqual(queued[0].farmSettings.bossAxis, second.boss)
  assert.equal(JSON.stringify(queued).includes('Solo'), false)
  const plan = { id: 'wf', name: 'test', rows: [row('farm_shiny')] }
  assert.deepEqual(compile(plan, [], '', [line], { lines: [line], loop: active.loop }).jobs, queued)
  assert.equal(playlistForExport(plan, [], [line], [line], active.loop).jobs[0].farmSettings, undefined)
  const resetGeneral = farmPreferences(active.loop, 'general')
  assert.deepEqual(resetGeneral.settings.bossAxis, second.boss)
  assert.equal(resetGeneral.settings.preferRouteAxis, true)
  assert.equal(resetGeneral.settings.findAction, 'skip')
  const resetAxis = farmPreferences(active.loop, 'axis')
  assert.equal(resetAxis.settings.bossAxis, undefined)
  assert.equal(resetAxis.settings.preferRouteAxis, undefined)
  assert.equal(resetAxis.settings.findAction, 'pause')
})

test('damaged secondary axes and non-boolean switches cannot supersede valid settings', () => {
  const valid = { smart: true, delay: 180 }
  for (const bossAxis of [{ smart: false, delay: 40, axis: ['X'] }, { ...valid, delay: 5001 }, [], null])
    assert.deepEqual(readFarmSettings({ ...valid, bossAxis, preferRouteAxis: 'yes' }), valid)
  const axes = { selected: 1, plans: [{ name: 'bad' }, newAxisPlan('ok'), newAxisPlan('ok')] }
  const setup = readFarmSetup(JSON.stringify({ axes }), 'Default')
  assert.deepEqual(setup.axes, { selected: 0, plans: [newAxisPlan('ok')] })
})

test('ground workflow steps can follow a split plan or retain their own output', () => {
  const { loop, axes } = readFarmSetup(legacy, 'Default')
  const active = withAxisPlans(loop, replaceAxisPlan(axes, separateBoss(axes.plans[0], true)))
  const ground = { ...line, purpose: 'patrol', flight: false }
  const rows = [true, false].map(sharedFarm => ({ ...row('farm'), route: ground.id, sharedFarm,
    smart: false, axis: ['Q'], delay: 300 }))
  const plan = { id: 'wf', name: 'test', rows }
  const { jobs } = compile(plan, [], '', [ground], { lines: [], loop: active.loop })
  assert.deepEqual(jobs[0].farmSettings.bossAxis.axis, ['E', 'attack'])
  assert.equal(jobs[1].farmSettings, undefined)
  assert.deepEqual(jobs[1].axis, ['Q'])
  assert.deepEqual(parseQueue(JSON.stringify(jobs)).jobs[0].farmSettings, jobs[0].farmSettings)
})
