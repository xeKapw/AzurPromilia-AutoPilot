import assert from 'node:assert/strict'
import test from 'node:test'
import { chestRecords } from '../src/map/chestRecords.ts'

test('chest records count distinct ledger outcomes and preserve the plan and checkpoint ordinal', () => {
  const entry = (id, status, hour) => ({ id, record: { status, recordedAtUtc: '2026-12-24T' + hour + ':00:00Z', attempts: 3 } })
  const chests = [{ id: 'pending' }, entry('one', 'Empty', '10'), entry('two', 'CollectedNormal', '09')]
  const plan = [{ chests }, { chests: [chests[1], entry('three', 'CollectedMimic', '11'), entry('four', 'Review', '08')] }]
  const result = chestRecords(plan)
  assert.deepEqual(result.rows.map(row => row.chest.id), ['three', 'one', 'two', 'four'])
  assert.equal(result.opened, 2)
  assert.equal(result.empty, 1)
  assert.equal(result.rows[2].index, 2)
  assert.equal(result.segments.flatMap(segment => segment.chests).length, 4)
  assert.equal(chests.length, 3)
  assert.equal(chestRecords([]).rows.length, 0)
})

test('only positive sightings without confirmed rewards are red on both maps', () => {
  const chest = (id, status, unopened, done = false) => ({ id, done, record: { status, unopened } })
  const chests = [chest('drift', 'Review'), chest('miss', 'Empty'), chest('stuck', 'Review', true),
    chest('retry', 'Empty', true), chest('reward', 'CollectedNormal', true, true)]
  const result = chestRecords([{ chests }, { chests }])
  assert.deepEqual(result.rows.filter(r => r.unopened).map(r => r.chest.id), ['stuck', 'retry'])
  assert.equal(result.unopened, 2)
  assert.equal(result.opened, 1)
  assert.equal(result.empty, 1)
})
