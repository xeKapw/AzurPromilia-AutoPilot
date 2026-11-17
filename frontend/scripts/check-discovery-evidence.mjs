import assert from 'node:assert/strict'
import { readFile } from 'node:fs/promises'
import ts from 'typescript'
const source = await readFile(new URL('../src/features/discoveries/evidence.ts', import.meta.url), 'utf8')
const output = ts.transpileModule(source, {
  compilerOptions: { module: ts.ModuleKind.ESNext, target: ts.ScriptTarget.ES2022 },
}).outputText
const {
  classificationFields,
  discoveryKey,
  discoveryStateLabel,
  discoveryLocationReasons,
  discoveryLocationSummary,
  evidenceRecords,
  excludedEvidence,
  evidenceMembers,
  canVisitEvidence,
  classificationLabel,
  coordinateSource,
  isCatalogAssociated,
  gateReason,
  evidenceStamp,
  evidenceValue,
  positionText,
  sourceLocation,
} = await import(`data:text/javascript;base64,${Buffer.from(output).toString('base64')}`)
let checks = 0
const equal = (actual, expected) => {
  assert.deepEqual(actual, expected)
  checks++
}
const first = { id: 'a', ref: 'run:0:a', map_id: 'island', run_id: 'run', position: [3, 4], position_allowed: true }
const second = { ...first, id: 'b', ref: 'run:1:b', position: null, position_allowed: false }
const group = {
  ...first,
  group_id: 'group',
  representative_ref: first.ref,
  members: [{ ref: first.ref }, { ref: second.ref }],
}
equal(discoveryStateLabel({ discovery_state: 'located', position_allowed: false }), '已定位')
equal(discoveryStateLabel({ discovery_state: 'unlocated', position_allowed: true }), '未定位')
equal(discoveryStateLabel({ discovery_state: 'pending', position_allowed: true }), '待确认')
equal(discoveryStateLabel({ position_allowed: true }), '已定位')
equal(discoveryStateLabel({ position_allowed: false }), '未定位')
equal(excludedEvidence(undefined, { excluded: [{ ...first, discovery_state: 'pending', classification_excluded: false }] }), [])
equal(discoveryKey('sightings', group), 'sightings:group')
equal(discoveryKey('eggs', first, true), 'excluded:eggs:run:0:a')
const data = {
  sightings: [first, { ...first, map_id: 'other' }],
  records: [{ ...first, source: 'reclassified_special' }],
}
equal(evidenceRecords(data, 'sightings', 'island'), [first])
equal(evidenceRecords(data, 'eggs', 'island')[0].source, 'reclassified_special')
equal(evidenceRecords(undefined, 'eggs', 'island'), [])
const members = evidenceMembers(group, [first, second])
equal(members.length, 2)
equal(members[0].representative, true)
equal(members[1].record.position, null)
equal(members[1].record.position_allowed, false)
equal(evidenceMembers(group, [first])[1].record, null)
equal(evidenceMembers(group, [{ ...first, map_id: 'other' }])[0].record, null)
equal(evidenceMembers(group, [first, { ...first }])[0].record, null)
equal(evidenceMembers({ ...group, members: [{ ref: first.ref }, { ref: first.ref }] }, [first]).length, 1)
equal(evidenceMembers(first, [first])[0].record, first)
equal(canVisitEvidence(first, 'island', [{ id: 'run' }]), true)
equal(canVisitEvidence(first, 'other', [{ id: 'run' }]), false)
equal(canVisitEvidence(first, 'island', [{ id: 'latest' }]), false)
equal(canVisitEvidence(null, 'island', [{ id: 'run' }]), false)
const exclusions = excludedEvidence(
  {
    excluded: [
      { ...first, classification: 'egg' },
      { ...second, classification: 'puzzle' },
    ],
  },
  { excluded: [{ ...first, classification: 'background' }] },
)
equal(exclusions.length, 2)
equal(
  exclusions.map((entry) => entry.kind),
  ['sightings', 'eggs'],
)
equal(exclusions[0].item.classification, 'puzzle')
equal(excludedEvidence(), [])
equal(classificationLabel('special'), '特殊奇波')
equal(classificationLabel('egg'), '奇波蛋')
equal(classificationLabel('unknown'), '未确定')
equal(classificationLabel('special_kibo_candidate'), '未识别标签（special_kibo_candidate）')
equal(classificationLabel(null), '未提供')
equal(coordinateSource('user_confirmed_sidecar'), '人工确认修正')
equal(coordinateSource('fixed_site_catalog'), '目录关联推测，坐标来自固定站点目录')
equal(isCatalogAssociated({ position_source: 'fixed_site_catalog', coordinate_status: 'catalog_associated' }), true)
equal(isCatalogAssociated({ position_source: 'fixed_site_catalog', coordinate_status: 'unknown' }), true)
equal(isCatalogAssociated({ position_source: null, coordinate_status: 'catalog_associated' }), true)
equal(isCatalogAssociated({ position_source: 'coordinate_anchor', coordinate_status: 'located' }), false)
equal(isCatalogAssociated({ raw_record: { fixed_site_association: { status: 'associated' } } }), false)
equal(coordinateSource('new_source'), '未识别来源（new_source）')
equal(coordinateSource(null), '未提供')
equal(gateReason('outside_trusted_radius'), '超出可信半径')
equal(gateReason('coordinate_observation_mismatch'), '坐标与来源投影不一致')
equal(gateReason('future_reason'), '未识别原因（future_reason）')
equal(gateReason(null), '未提供')
equal(evidenceValue(0), '0')
equal(evidenceValue(false), '否')
equal(evidenceValue(null), '未提供')
equal(evidenceValue(NaN), '无效数值')
equal(evidenceValue({ threshold: 0, passed: false }), '{"threshold":0,"passed":false}')
equal(evidenceValue('<script>alert(1)</script>'), '<script>alert(1)</script>')
equal(evidenceStamp(null), '未提供')
equal(evidenceStamp(Infinity), '未提供')
equal(evidenceStamp(1e300), '未提供')
equal(evidenceStamp(0).includes('1970'), true)
equal(positionText([0, -0.25]), '0.0, -0.3')
equal(positionText([1, Infinity]), '未提供')
equal(positionText([1]), '未提供')
equal(sourceLocation('D:\\临时\\记录.json', '/sightings/0'), 'D:\\临时\\记录.json#/sightings/0')
equal(sourceLocation(undefined, '/sightings/0'), null)
equal(classificationFields({ classification: 'puzzle', threshold: 0, passed: false }), [
  ['记录分类', '谜题'],
  ['记录阈值', '0'],
  ['原字段：passed', '否'],
])
equal(classificationFields({ score: null, reason: '<b>纯文本</b>' }), [
  ['记录分数', '未提供'],
  ['记录说明', '<b>纯文本</b>'],
])
equal(classificationLabel('constructor'), '未识别标签（constructor）')
equal(coordinateSource('__proto__'), '未识别来源（__proto__）')
equal(gateReason('toString'), '未识别原因（toString）')
equal(classificationFields(JSON.parse('{"constructor":"保留原值","__proto__":false}')), [
  ['原字段：constructor', '保留原值'],
  ['原字段：__proto__', '否'],
])
const unlocated = { ...second, discovery_state: 'unlocated', group_kind: 'sensing_batch', observations: 999 }
const legacyReason = '未提供可核对的定位原因（旧版或缺少字段）；不推断为已定位'
equal(discoveryLocationReasons(unlocated), [legacyReason])
equal(discoveryLocationReasons({ ...unlocated, bearing_only: true }), [legacyReason]) // viewer的bearing_only并不总表示真的有方向证据。
equal(discoveryLocationReasons({ ...unlocated, projection_reason: 'edge_bearing_only' }), ['边缘压缩，仅保留方向'])
equal(discoveryLocationReasons({ ...unlocated, position_gate: { eligible: false, reason: 'pose_unverified' } }), ['玩家位姿未经验证'])
equal(discoveryLocationReasons({ ...unlocated, position_gate: { eligible: true, reason: 'pose_unverified' } }), [legacyReason])
equal(discoveryLocationReasons({ ...unlocated, latest_observation_gate: { eligible: false, reason: 'query_mask_too_small' } }), ['遮罩后有效图像不足，无法定位'])
equal(discoveryLocationReasons({ ...unlocated, fixed_site_binding: { reason: 'bearing_only' } }), ['只有方向，缺少可靠距离'])
equal(discoveryLocationReasons({ ...unlocated, raw_record: { fixed_site_binding: { status: 'ambiguous', reason: 'multiple_catalog_candidates' } } }), ['存在多个目录候选，无法唯一关联'])
equal(discoveryLocationReasons({ ...unlocated, raw_record: { fixed_site_binding: { diagnostics: { status: 'awaiting_same_frame_fix' } } } }), ['等待同一原帧的定位结果'])
equal(discoveryLocationReasons({ ...unlocated, raw_record: { source: 'world_marker', player_pose_verified: false } }), ['仅世界浮标，缺少可靠距离', '玩家位姿未经验证'])
equal(discoveryLocationReasons({ ...unlocated, raw_record: { fixed_site_binding: { status: 'catalog_associated', reason: 'two_unique_near_center_frames' } } }), [legacyReason])
equal(discoveryLocationReasons({ ...unlocated, projection_reason: '__proto__', raw_record: ['pose_unverified'] }), [legacyReason])
equal(discoveryLocationReasons({ ...unlocated, position: [1, 2], position_allowed: true }), [])
equal(discoveryLocationReasons({ ...unlocated, position: [1, Infinity], position_allowed: true }), [legacyReason])
equal(discoveryLocationReasons({ ...unlocated, discovery_state: 'pending', position_allowed: true, position: [1, 2] }), ['类别尚待确认；观测记录不等于已确认目标'])
equal(discoveryLocationSummary({ ...first, position_source: 'fixed_site_catalog' }, []), '目录关联推测，坐标来自固定站点目录；非实测')
equal(discoveryLocationSummary(first, []), null)
const reasonGroup = { ...unlocated, members: [{ ref: first.ref }, { ref: second.ref }] }
const bearing = { ...first, position: null, position_allowed: false, projection_reason: 'bearing_only' }
const multiple = { ...second, raw_record: { fixed_site_binding: { reason: 'multiple_catalog_candidates' } } }
equal(discoveryLocationSummary(reasonGroup, [bearing, multiple]), '只有方向，缺少可靠距离（1条来源）；存在多个目录候选，无法唯一关联（1条来源）')
equal(discoveryLocationSummary(reasonGroup, [bearing, { ...second, projection_reason: 'bearing_only' }]), '只有方向，缺少可靠距离（2条来源）')
equal(discoveryLocationSummary(reasonGroup, [bearing]), '只有方向，缺少可靠距离（1条来源）；成员证据缺失或重复，无法核对定位原因（1条来源）')
equal(discoveryLocationSummary(reasonGroup, [{ ...bearing, map_id: 'other' }, second]), `成员证据缺失或重复，无法核对定位原因（1条来源）；${legacyReason}（1条来源）`)
equal(discoveryLocationSummary(reasonGroup, [bearing, bearing, second]), `成员证据缺失或重复，无法核对定位原因（1条来源）；${legacyReason}（1条来源）`)
const waitingRecord = { ...unlocated, raw_record: { frame_id: 'f1', capture_timestamp: 10,
  fixed_site_binding: { reason: 'multiple_catalog_candidates' },
  fixed_site_binding_diagnostics: { frame_id: 'f1', captured_at: 10, status: 'awaiting_same_frame_fix' } } }
equal(discoveryLocationReasons(waitingRecord), ['等待同一原帧的定位结果'])
equal(discoveryLocationReasons({ ...waitingRecord, raw_record: { ...waitingRecord.raw_record,
  fixed_site_binding_diagnostics: { frame_id: 'f1', captured_at: 10, status: 'same_frame_fix_rejected', reason: 'query_mask_too_small' } } }), ['遮罩后有效图像不足，无法定位'])
equal(discoveryLocationReasons({ ...waitingRecord, raw_record: { ...waitingRecord.raw_record,
  fixed_site_binding_diagnostics: { frame_id: 'f1', captured_at: 9, status: 'same_frame_fix_rejected', reason: 'query_mask_too_small' } } }), ['存在多个目录候选，无法唯一关联'])
equal(discoveryLocationReasons({ ...waitingRecord, raw_record: { ...waitingRecord.raw_record,
  fixed_site_binding_diagnostics: { frame_id: 'old', captured_at: 9, status: 'awaiting_same_frame_fix' } } }), ['存在多个目录候选，无法唯一关联'])
equal(discoveryLocationReasons({ ...unlocated, raw_record: {
  fixed_site_binding_diagnostics: { status: 'awaiting_same_frame_fix' } } }), [legacyReason])
const panel = await readFile(new URL('../src/features/discoveries/DiscoveriesPanel.tsx', import.meta.url), 'utf8')
equal(panel.includes('discoveryLocationSummary(item,'), true)
equal(panel.includes('非目标坐标'), true)
console.log(`发现证据纯逻辑：${checks}项断言通过（成员隔离、定位原因、旧版fallback、非实测语义与来源身份）`)
