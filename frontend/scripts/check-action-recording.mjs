import assert from 'node:assert/strict'
import { readFile } from 'node:fs/promises'
import ts from 'typescript'

const source = await readFile(new URL('../src/lib/action-recording.ts', import.meta.url), 'utf8')
const output = ts.transpileModule(source, {
  compilerOptions: { module: ts.ModuleKind.ESNext, target: ts.ScriptTarget.ES2022 },
}).outputText
const { keyLabel, keySummary, describeAction, formatSeconds, validateImportText, MAX_IMPORT_EVENTS } = await import(
  `data:text/javascript;base64,${Buffer.from(output).toString('base64')}`
)

assert.equal(keyLabel('w'), 'w')
assert.equal(keyLabel('space'), '空格')
assert.equal(keyLabel('mouse_left'), '鼠标左键')
assert.equal(keyLabel('unknown'), 'unknown')
assert.equal(keySummary([]), '没有按键')
assert.equal(keySummary(['w', 'shift']), 'w + Shift')
assert.match(keySummary(['a', 'b', 'c', 'd', 'e', 'f', 'g', 'h']), /等 8 种$/)
assert.equal(describeAction({ key: 'space', start: 1.234, duration: 0.5 }), '空格 · 第 1.23 秒起，持续 0.50 秒')
assert.equal(formatSeconds(0.42), '0.42 秒')
assert.equal(formatSeconds(90), '1 分 30.0 秒')
assert.equal(formatSeconds(Number.NaN), '—')
assert.equal(formatSeconds(-1), '—')

const valid = JSON.stringify({ schema: 1, duration: 1.5, events: [
  { t: 0, kind: 'down', key: 'w' }, { t: 1, kind: 'up', key: 'w' }] })
assert.deepEqual(validateImportText(valid).ok, true)

const rejected = [
  ['', /文件为空/],
  ['not json', /不是有效的 JSON/],
  ['[]', /必须是 JSON 对象/],
  [JSON.stringify({ schema: 2, duration: 1, events: [] }), /只接受 schema 1/],
  [JSON.stringify({ schema: 1, duration: -1, events: [] }), /总时长无效/],
  [JSON.stringify({ schema: 1, duration: 1 }), /缺少按键序列/],
  [JSON.stringify({ schema: 1, duration: 1, events: [{ t: 2, kind: 'down', key: 'w' }] }), /时间无效/],
  [JSON.stringify({ schema: 1, duration: 1, events: [{ t: 0, kind: 'press', key: 'w' }] }), /类型无效/],
  [JSON.stringify({ schema: 1, duration: 1, events: [{ t: 0, kind: 'down', key: '' }] }), /空键名/],
  [JSON.stringify({ schema: 1, duration: 1, events: new Array(MAX_IMPORT_EVENTS + 1).fill({ t: 0, kind: 'down', key: 'w' }) }),
    /超过 20000 条/],
]
for (const [text, pattern] of rejected) {
  const result = validateImportText(text)
  assert.equal(result.ok, false, `应拒绝：${String(text).slice(0, 40)}`)
  assert.match(result.error, pattern)
}

console.log('动作录制：展示与导入预检检查通过')
