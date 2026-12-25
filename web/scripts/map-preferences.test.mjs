import assert from 'node:assert/strict'
import test from 'node:test'
import { available, eggMarkers, mapLayers, readMapLayers, siteVisible, mapLayerVersion } from '../src/map/mapLayers.ts'
import { caughtShape, estimatedDiscovery, discoveryLayer, filterDiscoveries, isFarm, patrolDisplay } from '../src/map/discoveryFilters.ts'

const records = [
  { id: 1, source: 'explore', kind: 'discovery.special' },
  { id: 2, source: 'farm_shiny:a:2', kind: 'discovery.special' },
  { id: 3, source: 'old', farm: true, kind: 'discovery.special', review: 'caught' },
  { id: 4, source: 'patrol', kind: 'discovery.egg', unlocated: true },
  { id: 5, source: 'patrol', kind: 'discovery.egg', review: 'falsePositive' },
  { id: 6, source: 'farm_shiny:b:6', kind: 'discovery.special', mapId: 'other' },
].map(row => ({ mapId: 'local', ...row }))
const defaults = mapLayers('discover')
const filter = (source, review = 'pending', kind = 'all', layers = defaults, reveal) =>
  filterDiscoveries(records, 'local', source, layers, review, kind, reveal)
const ids = rows => rows.map(r => r.id)

test('only the current patrol previews use regular icons, counts and layers until review', () => {
  const egg = { id: 1, mapId: 'local', source: 'patrol:7', kind: 'discovery.suspectEgg', previewKind: 'discovery.egg' }
  const rows = [egg, { ...egg, id: 2, kind: 'discovery.suspectSpecial', previewKind: 'discovery.special' },
    { ...egg, id: 3, source: 'patrol:70' }, { ...egg, id: 4, previewKind: null }, { ...egg, id: 5, review: 'caught' }]
  const live = patrolDisplay(rows, 7)
  assert.deepEqual(live.map(discoveryLayer), ['egg', 'special', 'suspect', 'suspect', 'suspect'])
  const filtered = filterDiscoveries(live, 'local', 'patrol', { ...defaults, suspect: false }, 'pending', 'egg')
  assert.deepEqual(ids(filtered.byReview), [1, 2])
  assert.deepEqual(ids(filtered.visible), [1])
  assert.equal(estimatedDiscovery(live[0]), false)
  assert.equal(patrolDisplay(rows, 0), rows)
  assert.ok(patrolDisplay(rows, 8).every(row => discoveryLayer(row) === 'suspect'))
  assert.equal(egg.kind, 'discovery.suspectEgg')
})

test('only caught discoveries get outlines, independent of encounter source or confidence', () => {
  for (const kind of ['special', 'suspectSpecial', 'egg', 'suspectEgg']) {
    const item = { ...records[0], kind: 'discovery.' + kind }
    assert.equal(caughtShape(item), undefined)
    assert.equal(caughtShape({ ...item, review: 'falsePositive' }), undefined)
    assert.equal(caughtShape({ ...item, review: 'caught' }), kind.toLowerCase().includes('egg') ? 'taken-egg' : 'taken-special')
  }
  assert.equal(caughtShape(records[2]), 'taken-special')
  assert.equal(caughtShape({ ...records[3], review: 'caught', eggThief: true }), 'taken-egg')
})

test('patrol site estimates keep their confirmed category when filtered', () => {
  const item = { ...records[0], counts: { key: 'discovery.patrolSite' } }
  assert.equal(estimatedDiscovery(item), true)
  assert.equal(discoveryLayer(item), 'special')
  assert.equal(estimatedDiscovery(records[0]), false)
})

test('patrol, farm, eggs and chests show teleports including only teleportable bosses by default', () => {
  for (const page of ['patrol', 'farm', 'egg', 'chest']) {
    const layers = mapLayers(page)
    assert.equal(siteVisible({ kind: 'tp', teleportable: true }, layers), true)
    assert.equal(siteVisible({ kind: 'boss', teleportable: true }, layers), true)
    assert.equal(siteVisible({ kind: 'boss', teleportable: false }, layers), false)
    const hidden = mapLayers(page, { tpSites: false })
    assert.equal(siteVisible({ kind: 'boss', teleportable: true }, hidden), false)
  }
  assert.equal(siteVisible({ kind: 'boss', teleportable: false }, mapLayers('farm', { bossSites: true })), true)
})

test('upgrading teleport visibility preserves other layers and subsequent opt-outs', () => {
  const saved = { tpSites: false, path: false }
  for (const page of ['farm', 'egg', 'chest']) {
    const migrated = readMapLayers(page, saved)
    assert.equal(migrated.tpSites, true)
    assert.equal(migrated.path, false)
    assert.equal(readMapLayers(page, { ...saved, teleportLayerVersion: 1 }).tpSites, false)
  }
  assert.equal(readMapLayers('patrol', saved).tpSites, true)
  assert.equal(readMapLayers('patrol', { ...saved, teleportLayerVersion: 1 }).tpSites, true)
  assert.equal(readMapLayers('patrol', { ...saved, teleportLayerVersion: 2 }).tpSites, false)
  assert.equal(readMapLayers('discover', saved).tpSites, false)
})

test('fixed nests default on only in the egg task and preserve independent layer choices after upgrade', () => {
  const old = { tpSites: false, eggSites: false, taken: false, nests: false, teleportLayerVersion: 2 }
  assert.equal(mapLayers('egg').eggSites, true)
  assert.equal(readMapLayers('chest', old).eggSites, false)
  assert.equal(available.chest.includes('eggSites'), false)
  assert.deepEqual(readMapLayers('egg', old), mapLayers('egg', { ...old, eggSites: true }))
  assert.equal(readMapLayers('egg', { ...old, mapLayerVersion }).eggSites, false)
  assert.equal(readMapLayers('egg', { eggSites: false, tpSites: false }).eggSites, true)
})

test('task markers replace fixed eggs only while visible, keeping selected and focused nests', () => {
  const plan = { sites: [{ id: 'a' }, { id: 'b' }, { id: 'c' }], stops: [{ id: 'c' }, { id: 'a' }], taken: [{ id: 'd' }] }
  const all = eggMarkers(plan, true, true, '')
  assert.deepEqual([...all.covered], ['a', 'b', 'c', 'd'])
  assert.deepEqual([...all.order], [['c', 1], ['a', 2]])
  assert.deepEqual([...eggMarkers(plan, false, false, '').covered], ['a', 'c'])
  assert.deepEqual([...eggMarkers(plan, false, false, 'b').covered], ['a', 'b', 'c'])
  assert.equal(eggMarkers(undefined, true, true, '').covered.size, 0)
})

test('new and old farm encounters share one independent special layer', () => {
  assert.deepEqual(ids(records.filter(isFarm)), [2, 3, 6])
  assert.deepEqual(records.slice(0, 3).map(discoveryLayer), ['special', 'farmShiny', 'farmShiny'])
  assert.deepEqual(ids(filter('farm', 'all', 'special', { ...defaults, special: false }).visible), [2, 3])
  assert.deepEqual(ids(filter('farm', 'all', 'special', { ...defaults, farmShiny: false }).listed), [])
  assert.deepEqual(ids(filter('patrol', 'all').local), [1, 4, 5])
})

test('review and category filters agree on map, counters and list, excluding unlocated pins only', () => {
  const pending = filter('patrol')
  assert.deepEqual(ids(pending.listed), [1, 4])
  assert.deepEqual(ids(pending.visible), [1])
  const eggs = filter('patrol', 'falsePositive', 'egg')
  assert.deepEqual(ids(eggs.byKind), [4, 5])
  assert.deepEqual(ids(eggs.byReview), [5])
  assert.deepEqual(ids(eggs.visible), [5])
  assert.deepEqual(ids(filter('farm', 'caught').listed), [3])
})

test('a direct link temporarily reveals one filtered mark and respects map and review', () => {
  const layers = { ...defaults, farmShiny: false }
  assert.deepEqual(ids(filter('farm', 'all', 'all', layers, 3).visible), [3])
  assert.deepEqual(ids(filter('farm', 'pending', 'all', layers, 3).visible), [])
  assert.deepEqual(ids(filter('farm', 'pending', 'all', layers, 6).visible), [])
  assert.equal(layers.farmShiny, false)
})

test('map defaults distinguish tasks, editors, findings and replay', () => {
  for (const page of Object.keys(available)) {
    const layers = mapLayers(page)
    assert.equal(layers.image, true)
    assert.equal(layers.coverage, page === 'patrol' || page === 'farm')
    assert.equal(readMapLayers(page, { coverage: false }).coverage, false)
    assert.equal(layers.player, page !== 'history')
    assert.deepEqual(mapLayers(page, 'corrupt'), layers)
    assert.deepEqual(mapLayers(page, JSON.parse(JSON.stringify(layers))), layers)
  }
  assert.equal(mapLayers('farm').specialSites, false)
  assert.equal(mapLayers('farmEdit').bossSites, true)
  assert.equal(mapLayers('patrolEdit').eggSites, true)
  assert.equal(mapLayers('farmEdit').eggSites, false)
  assert.equal(mapLayers('farm').sweep, true)
  assert.equal(mapLayers('farm').limits, false)
  assert.equal(mapLayers('farmEdit').limits, true)
  assert.equal(mapLayers('patrol').farmShiny, true)
})

test('persisted changes respect available layers and preserve editor handles', () => {
  const saved = { points: false, path: false, player: true, image: 0, cooldown: true, specialSites: false }
  assert.equal(mapLayers('history', saved).player, false)
  assert.equal(mapLayers('patrol', saved).cooldown, false)
  assert.equal(mapLayers('farm', saved).path, false)
  assert.equal(mapLayers('farmEdit', saved).path, true)
  assert.equal(mapLayers('patrolEdit', saved).points, true)
  assert.equal(mapLayers('patrol', saved).image, true)
  assert.equal(mapLayers('patrol', saved).specialSites, false)
  assert.equal(mapLayers('patrol').specialSites, true)
})
