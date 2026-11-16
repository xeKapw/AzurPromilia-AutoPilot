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
console.log(`发现证据纯逻辑：${checks}项断言通过（成员隔离、缺失/重复来源、分类/门控语义、来源跳转与零值）`)
