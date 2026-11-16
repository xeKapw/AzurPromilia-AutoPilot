import assert from 'node:assert/strict'
import { readFile } from 'node:fs/promises'
import ts from 'typescript'
const source = await readFile(new URL('../src/features/map/data.ts', import.meta.url), 'utf8')
const clock = ts.transpileModule(await readFile(new URL('../src/lib/refresh-cycle.ts', import.meta.url), 'utf8'), {
  compilerOptions: { module: ts.ModuleKind.ESNext, target: ts.ScriptTarget.ES2022 },
}).outputText
const clockUrl = `data:text/javascript;base64,${Buffer.from(clock).toString('base64')}`
const output = ts
  .transpileModule(source, {
    compilerOptions: { module: ts.ModuleKind.ESNext, target: ts.ScriptTarget.ES2022 },
  })
  .outputText.replace(/['"]@\/lib\/refresh-cycle['"]/g, JSON.stringify(clockUrl))
const {
  cycleStart,
  isFresh,
  located,
  trajectorySegments,
  playerPose,
  headingRotation,
  plannedRouteIds,
  searchableMapPoints,
  filterMapPoints,
  routeLegs,
  nearestRouteSegment,
  tpDiagnostics,
  motionDiagnostics,
} = await import(`data:text/javascript;base64,${Buffer.from(output).toString('base64')}`)
const context = { mapId: 'felis', mapName: '弗利斯城邦', taskMap: '弗利斯城邦' }
const poseFor = (snapshot) => playerPose(snapshot, context)
const boundary = Date.parse('2026-10-24T04:00:00+08:00') / 1000
assert.equal(cycleStart(boundary), boundary)
assert.equal(cycleStart(boundary - 1), boundary - 86400)
assert.equal(isFresh({ cycle_start: boundary }, boundary), true)
assert.equal(isFresh({ cycle_start: boundary - 86400 }, boundary), false)
assert.equal(isFresh({ cycle_start: null }, boundary), false)
assert.equal(located({ position: null, position_allowed: false, raw_record: { estimated_world: [1, 2] } }), false)
assert.equal(located({ position: [1, 2], position_allowed: true }), true)
assert.equal(located({ position: [NaN, 2], position_allowed: true }), false)
assert.equal(
  trajectorySegments([
    { x: 1, y: 2, segment_id: 0 },
    { x: 3, y: 4, segment_id: 1 },
  ]).length,
  2,
)
assert.equal(trajectorySegments([{ x: NaN, y: 2, segment_id: 0 }]).length, 0)
assert.equal(poseFor({ running: false, paused: false, info: { 当前坐标: '1, 2', 当前朝向: '90°' } }), null)
assert.equal(poseFor({ running: true, info: {} }), null)
assert.deepEqual(poseFor({ running: true, info: { 当前坐标: '-1.5, 2', 当前朝向: '90°' } }), {
  x: -1.5,
  y: 2,
  heading: 90,
  headingConfirmed: true,
})
// 镜头巡航起飞对齐：角色朝向未确认时仍给位置（地图要能跟随），箭头用镜头先验。
assert.deepEqual(
  poseFor({
    running: true,
    info: { 当前坐标: '3, 4', 当前朝向: '未确认', 镜头先验: '217.9°（镜头先验，非静止角色角）' },
  }),
  { x: 3, y: 4, heading: 217.9, headingConfirmed: false },
)
assert.deepEqual(poseFor({ running: true, info: { 当前坐标: '3, 4', 当前朝向: '未确认' } }), {
  x: 3,
  y: 4,
  heading: null,
  headingConfirmed: false,
})
for (const [heading, rotation] of [
  [0, 90],
  [90, 0],
  [180, 270],
  [270, 180],
  [450, 0],
  [-90, 180],
])
  assert.equal(headingRotation(heading), rotation)
const snapshot = { running: true, info: { 当前坐标: '1, 2', 当前朝向: '0°' } }
assert.equal(playerPose(snapshot, { ...context, taskMap: '新芽山谷' }), null)
assert.equal(playerPose(snapshot, { ...context, taskMap: undefined }), null)
assert.deepEqual(playerPose(snapshot, { ...context, taskMap: 'felis' }), {
  x: 1,
  y: 2,
  heading: 0,
  headingConfirmed: true,
})
const point = (x, kind = 'estimated', segment_id = 0) => ({ x, y: 2, kind, segment_id })
assert.deepEqual(
  trajectorySegments([point(1), point(2, 'verified'), point(3), point(4)]).map((s) => s.length),
  [1, 1, 2],
)
assert.deepEqual(
  trajectorySegments([point(1), point(NaN), point(3)]).map((s) => s.length),
  [1, 1],
)
assert.deepEqual(
  trajectorySegments([point(1), point(2, 'estimated', 1), point(3)]).map((s) => s.length),
  [1, 1, 1],
)
assert.deepEqual(
  trajectorySegments([point(1, 'verified'), point(2, 'verified')]).map((s) => s.length),
  [1, 1],
)

const store = { active_route_id: '202', routes: [{ id: '201' }, { id: '202' }] }
assert.deepEqual([...plannedRouteIds('全地图巡航', '航点位巡航', [], store)], ['201', '202'])
assert.deepEqual([...plannedRouteIds('全地图巡航', '航点位巡航', ['201'], store)], ['201'])
assert.deepEqual([...plannedRouteIds('录制模式', '航点位巡航', ['201'], store)], ['202'])
assert.equal(plannedRouteIds('全地图巡航', '奇波点位巡航', ['201'], store).size, 0)

const points = searchableMapPoints({
  id: 'felis',
  spawns: [
    { point_id: 'id-001', name: '测试物种', category: '森林', x: 1, y: 2 },
    { point_id: 'bad', name: '无效', x: NaN, y: 2 },
  ],
  teleports: [{ name: '测试传送点', x: 3, y: 4 }],
  bosses: [],
})
assert.equal(points.length, 2)
assert.equal(filterMapPoints(points, '测试 森林').length, 1)
assert.equal(filterMapPoints(points, 'ID-001')[0].x, 1)
assert.equal(filterMapPoints(points, '传送')[0].kind, 'teleport')
assert.equal(filterMapPoints(points, '').length, 0)
assert.equal(filterMapPoints(points, '不存在').length, 0)
const minor = searchableMapPoints({
  id: 'felis',
  spawns: [],
  teleports: [],
  bosses: [],
  minor_bosses: [
    { name: '夜猫鸮', x: -433.5, y: -875.2 },
    { name: '坏点', x: NaN, y: 0 },
  ],
})
assert.deepEqual(
  minor.map((p) => [p.id, p.kind, p.category]),
  [['minor-boss:0', 'boss', '小Boss（不可TP）']],
)
assert.equal(filterMapPoints(minor, '小boss')[0].name, '夜猫鸮')

const mixed = routeLegs([
  { x: 0, y: 0 },
  { x: 1, y: 1, ground_arrival: true },
  { x: 2, y: 2, ground_arrival: true },
  { x: 3, y: 3 },
])
assert.equal(mixed.length, 2)
assert.equal(mixed[0].ground, true)
assert.equal(mixed[0].points.length, 3)
assert.equal(mixed[1].ground, false)
assert.deepEqual(mixed[1].points[0], { x: 2, y: 2, ground_arrival: true })
assert.equal(routeLegs([]).length, 0)

const hit = nearestRouteSegment(
  [
    { x: 0, y: 0 },
    { x: 10, y: 0 },
    { x: 10, y: 10 },
  ],
  { x: 4, y: 2 },
  3,
)
assert.deepEqual(hit, { index: 0, point: { x: 4, y: 0 }, distance: 2 })
assert.equal(
  nearestRouteSegment(
    [
      { x: 0, y: 0 },
      { x: 10, y: 0 },
    ],
    { x: 0, y: 0 },
    2,
  ),
  null,
)
assert.equal(
  nearestRouteSegment(
    [
      { x: 0, y: 0 },
      { x: 10, y: 0 },
    ],
    { x: 4, y: 8 },
    2,
  ),
  null,
)
assert.equal(
  nearestRouteSegment(
    [
      { x: 0, y: 0 },
      { x: 0, y: 0 },
    ],
    { x: 0, y: 0 },
    2,
  ),
  null,
)
assert.equal(nearestRouteSegment([], { x: 0, y: 0 }, 2), null)

const tpGeometry = { id: 'felis', teleports: [{ name: 'TP', x: 1, y: 2 }], bosses: [] }
const sample = {
  session_id: 'one',
  timestamp: 10,
  actual_player_xy: [3, 4],
  heading_deg: 0,
  heading_quality: { accepted: true, source: 'same_arrival_snapshot_actual_arrow' },
  context: { map_id: 'felis', actual_teleport: true },
}
const profiles = { maps: { felis: { map_id: 'felis', teleporters: { one: { tp_xy: [1, 2], samples: [sample] } } } } }
assert.equal(tpDiagnostics(profiles, tpGeometry)[0].heading, 0)
assert.equal(tpDiagnostics(profiles, { ...tpGeometry, id: 'other' }).length, 0)
const otherProfile = structuredClone(profiles)
otherProfile.maps.felis.teleporters.one.samples.push({
  ...sample,
  timestamp: 20,
  context: { ...sample.context, actual_teleport: false },
})
assert.equal(tpDiagnostics(otherProfile, tpGeometry)[0].timestamp, 10)
otherProfile.maps.felis.teleporters.one.samples.push({ ...sample, timestamp: 30, heading_quality: { accepted: false } })
assert.equal(tpDiagnostics(otherProfile, tpGeometry)[0].heading, null)
assert.equal(tpDiagnostics(profiles, { ...tpGeometry, teleports: [] }).length, 0)
const error = { accepted: true, predicted_xy: [1, 2], measured_xy: [4, 6], context: { map_id: 'felis' } }
assert.equal(motionDiagnostics([error], 'felis')[0].distance, 5)
assert.equal(motionDiagnostics([{ ...error, accepted: false }], 'felis').length, 0)
assert.equal(motionDiagnostics([error], 'other').length, 0)
assert.equal(motionDiagnostics([{ ...error, measured_xy: [NaN, 1] }], 'felis').length, 0)
console.log('地图数据契约：坐标门控、四向朝向、地图归属、连续轨迹与实测独立点回归通过')

const missingSession = structuredClone(profiles)
delete missingSession.maps.felis.teleporters.one.samples[0].session_id
assert.equal(tpDiagnostics(missingSession, tpGeometry).length, 0)
