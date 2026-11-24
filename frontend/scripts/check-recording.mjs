import assert from 'node:assert/strict'
import { readFile } from 'node:fs/promises'
import { setTimeout as wait } from 'node:timers/promises'
import { QueryClient, QueryObserver } from '@tanstack/react-query'
import ts from 'typescript'

async function load(name) {
  const source = await readFile(new URL(`../src/lib/${name}.ts`, import.meta.url), 'utf8')
  const { outputText } = ts.transpileModule(source, { compilerOptions: { module: ts.ModuleKind.ESNext, target: ts.ScriptTarget.ES2022 } })
  return import(`data:text/javascript;base64,${Buffer.from(outputText).toString('base64')}`)
}
const { recordingAllowed, recordingPaths, gapJoins, previewPaths, previewOptions, defaultSmoothing, previewDelayMs, signedSeconds } = await load('recording')
assert.equal(recordingAllowed(), false)
for (const readonly of [true, false]) for (const simulate of [true, false]) {
  assert.equal(recordingAllowed({ ok: true, readonly, simulate }), !readonly && !simulate)
}
assert.equal(recordingAllowed({ ok: true, readonly: false }), false)
const point = (segment, x) => ({ x, y: 0, segment, t: x / 10, heading: null })
const raw = Array.from({ length: 5000 }, (_, i) => point(i < 3000 ? 1 : 2, i))
const lines = recordingPaths([...raw, point(2, NaN), point(2, 5010)])
assert.deepEqual(lines.map(line => line.length), [3000, 2000, 1])
assert.deepEqual(gapJoins(lines).map(join => join.map(p => p.x)), [[2999, 3000], [4999, 5010]])
const result = { ok: true, route: { id: 'fixture', waypoints: [raw[0], raw[2999], raw[3000], raw.at(-1)] },
  issues: ['复核'], stats: { samples: 5000, waypoints: 4, gaps: 1 }, gap_edges: [2],
  altitude_groups: [{ waypoint_id: 'w0', net_seconds: 1.25, mode: 'smooth', inputs: [{ id: 'a', seconds: 2, start: 0, end: 2 }, { id: 'b', seconds: -0.75, start: 2, end: 2.75 }] }] }
assert.deepEqual(previewPaths(result), [result.route.waypoints.slice(0, 2), result.route.waypoints.slice(2)])
assert.deepEqual(gapJoins(previewPaths(result)), [[raw[2999], raw[3000]]])
assert.deepEqual(result.altitude_groups[0].inputs.map(a => signedSeconds(a.seconds)), ['+2.00 秒', '-0.75 秒'])

// 使用界面实际采用的查询配置与两个订阅者：网络替身故意忽略取消，旧响应最后才返回。
const session = { session_id: 's1', status: 'stopped', map_id: 'island', seq: 9, points: raw }
const pending = []
const request = (id, strength, signal) => new Promise(resolve => pending.push({ id, strength, signal, resolve }))
const opts = (strength, snapshot = session) => previewOptions(snapshot, 'island', strength, strength !== defaultSmoothing, request)
for (const invalid of [{ status: 'recording' }, { status: 'idle' }, { map_id: 'other' }, { points: raw.slice(0, 1) }]) assert.equal(opts(50, { ...session, ...invalid }).enabled, false)
const client = new QueryClient()
const panel = new QueryObserver(client, opts(defaultSmoothing)), map = new QueryObserver(client, opts(defaultSmoothing))
const unsub = [panel.subscribe(() => {}), map.subscribe(() => {})]
const observers = [panel, map]
const update = (strength, snapshot) => observers.forEach(o => o.setOptions(opts(strength, snapshot)))
assert.equal(defaultSmoothing, 50)
assert.deepEqual(pending.map(r => r.strength), [50]) // 默认预览立即请求且不重复。
pending[0].resolve(result)
await wait(0)
assert.equal(panel.getCurrentResult().data, map.getCurrentResult().data)
assert.deepEqual(map.getCurrentResult().data, result)
update(0)
assert.ok(observers.every(o => o.getCurrentResult().data === undefined))
update(30); update(60); update(100)
await wait(previewDelayMs + 25)
assert.deepEqual(pending.map(r => r.strength), [50, 100])
update(0)
await wait(previewDelayMs + 25)
const newest = { ...result, route: { ...result.route, id: '最新强度' } }
pending[2].resolve(newest); await wait(0)
pending[1].resolve({ ...result, route: { ...result.route, id: '不应出现' } }); await wait(0)
assert.ok(pending[1].signal.aborted)
assert.ok(observers.every(o => o.getCurrentResult().data.route.id === '最新强度'))
update(50, { ...session, seq: 10 })
update(50, { ...session, session_id: 's2', seq: 1 })
assert.deepEqual(pending.slice(-2).map(r => r.id), ['s1', 's2'])
pending.at(-1).resolve(result); await wait(0)
pending.at(-2).resolve(newest); await wait(0)
assert.ok(observers.every(o => o.getCurrentResult().data.route.id === 'fixture'))
update(50, { ...session, status: 'idle', session_id: null }); assert.ok(observers.every(o => !o.getCurrentResult().data))
unsub.forEach(fn => fn()); client.clear()

// 测试进程内的五项 API；不访问服务器或用户目录。
globalThis.window = { location: { href: 'http://localhost/' } }
globalThis.sessionStorage = { getItem: () => 'fixture' }
const calls = []
globalThis.fetch = async (url, init) => {
  calls.push([url, init.method ?? 'GET', init.body && JSON.parse(init.body)])
  return Response.json(url.endsWith('/draft') ? result : { ok: true, recording: { seq: calls.length } })
}
const { api } = await load('api')
assert.equal((await api.recording(new AbortController().signal)).seq, 1)
assert.equal((await api.recordingStart('island', '长按空格')).seq, 2)
assert.equal((await api.recordingEnd('stop', 's1')).seq, 3)
assert.deepEqual(await api.recordingDraft('s1', 50), result)
assert.equal((await api.recordingEnd('cancel', 's1')).seq, 5)
assert.deepEqual(calls, [
  ['/api/recording', 'GET', undefined], ['/api/recording/start', 'POST', { map_id: 'island', takeoff_mode: '长按空格' }],
  ['/api/recording/stop', 'POST', { session_id: 's1' }], ['/api/recording/draft', 'POST', { session_id: 's1', smoothing: 50 }],
  ['/api/recording/cancel', 'POST', { session_id: 's1' }],
])
console.log('录制：5000 点轨迹、整线缺口、带符号复核、双订阅预览去抖/乱序/快照与会话切换、五项 API 契约通过。')
