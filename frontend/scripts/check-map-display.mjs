import assert from 'node:assert/strict'
import { readFile } from 'node:fs/promises'
import ts from 'typescript'

// 独立底图生命周期单测；真实跨区/缩放请求数另由浏览器验收。
const layers = []
const leaflet = { tileLayer: (url, options) => {
  const events = {}
  const layer = { url, options, removed: false,
    on: (event, fn) => { events[event] = fn; return layer },
    once: (event, fn) => { events[event] = fn; return layer },
    off: () => { Object.keys(events).forEach((key) => delete events[key]); return layer },
    remove: () => { layer.removed = true; return layer },
    addTo: () => { layers.push(layer); return layer },
    emit: (event) => events[event]?.(),
  }
  return layer
} }
globalThis.__displayLeaflet = leaflet
globalThis.__displayApi = { tileUrl: (mid, revision) => `${mid}/${revision}` }
const code = ts.transpileModule(await readFile(new URL('../src/features/map/DisplayTiles.ts', import.meta.url), 'utf8'), {
  compilerOptions: { module: ts.ModuleKind.ESNext, target: ts.ScriptTarget.ES2022 },
}).outputText.replace(/import L from ['"]leaflet['"];?/, 'const L = globalThis.__displayLeaflet;')
  .replace(/import \{ api \} from ['"]@\/lib\/api['"];?/, 'const api = globalThis.__displayApi;')
const { DisplayTiles } = await import(`data:text/javascript;base64,${Buffer.from(code).toString('base64')}`)
const display = new DisplayTiles({}, 'island', {})
display.update({ available: false, state: 'preparing' })
assert.equal(layers.length, 0, '准备时不能fallback每视口PNG解码')
const meta = { available: true, display_revision: 'generation:0', fingerprint: 'source', min_z: 0, max_z: 0 }
display.update(meta)
assert.equal(layers.length, 1)
assert.equal(layers[0].options.tileSize, 512)
assert.equal(layers[0].options.keepBuffer, 1)
assert.equal(layers[0].options.updateWhenZooming, false)
layers[0].emit('load')
display.update({ ...meta, display_revision: 'generation:1', max_z: 1 })
assert.equal(layers[0].removed, false, '新层未到，原底图继续原生zoom变换')
display.update({ ...meta, display_revision: 'generation:2', max_z: 2 })
assert.equal(layers[1].removed, true, '快速层级更新只留一个pending')
assert.equal(layers[0].removed, false)
layers[2].emit('load')
assert.equal(layers[0].removed, true)
display.update({ ...meta, display_revision: 'generation:3', max_z: 3 })
layers[3].emit('tileerror')
layers[3].emit('load')
assert.equal(layers[2].removed, false, '失败保留已显示层')
assert.equal(layers[3].removed, true)
display.update({ ...meta, display_revision: 'new:0', fingerprint: 'changed' })
assert.equal(layers[2].removed, true, '源变更拒绝旧底图')
display.remove()
assert.equal(layers[4].removed, true)
const view = await readFile(new URL('../src/features/map/MapView.tsx', import.meta.url), 'utf8')
const construction = view.slice(view.indexOf('// ── 创建 / 销毁'), view.indexOf('const refreshCycle'))
assert(!construction.includes('tiles.available,'), '地图构造effect不依赖瓦片可用层级')
assert(!construction.includes('addViewportImage'), '不再为每视口请求PNG')
const queries = await readFile(new URL('../src/lib/queries.ts', import.meta.url), 'utf8')
assert.match(queries.slice(queries.indexOf('export function useTiles'), queries.indexOf('export const useMapManagement')), /refetchInterval/)
const retryDisplay = new DisplayTiles({}, 'island', {})
retryDisplay.update(meta)
const initial = layers.length - 1
layers[initial].emit('tileerror'); layers[initial].emit('load')
await new Promise((resolve) => setTimeout(resolve, 800))
assert.equal(layers.length, initial + 2, '第一次有界重试')
layers[initial+1].emit('tileerror'); layers[initial+1].emit('load')
await new Promise((resolve) => setTimeout(resolve, 1550))
assert.equal(layers.length, initial + 3, '第二次有界重试')
layers[initial+2].emit('tileerror'); layers[initial+2].emit('load')
await new Promise((resolve) => setTimeout(resolve, 1600))
assert.equal(layers.length, initial + 3, '失败不会无限请求')
retryDisplay.remove()
const { readDisplayTileRect } = await import('./map-display-helpers.mjs')
globalThis.window = { location: { href: 'http://127.0.0.1/' } }
let tiles = []
globalThis.document = { querySelector: () => ({
  getBoundingClientRect: () => ({ left: 0, top: 0, right: 1440, bottom: 900 }),
  querySelectorAll: () => tiles,
}) }
const tile = (z, x, y, world) => ({
  src: `http://127.0.0.1/api/maps/forest/tiles/${z}/${x}/${y}?v=generation:4`,
  complete: true, naturalWidth: 512, naturalHeight: 512,
  getBoundingClientRect: () => ({ left: world.x + x*world.width/(2**z),
    top: world.y + y*world.height/(2**z), width: world.width/(2**z), height: world.height/(2**z),
    right: world.x+(x+1)*world.width/(2**z), bottom: world.y+(y+1)*world.height/(2**z) }),
})
const world = { x: -385, y: -298, width: 4096, height: 4096 }
for (const z of [0, 1, 2, 3, 4]) {
  tiles = [tile(z, Math.floor(-world.x/(world.width/(2**z))), Math.floor(-world.y/(world.height/(2**z))), world)]
  const value = readDisplayTileRect('forest')
  assert.deepEqual([value.x,value.y,value.width,value.height], [world.x,world.y,world.width,world.height])
}
tiles = [tile(4, 2, 2, world),tile(4,3,2,world),tile(3,1,1,world)]
assert.equal(readDisplayTileRect('forest').width, 4096, '不同native层仍恢复同世界比例')
assert.equal(readDisplayTileRect('island'), null, '不能接受别图瓦片')
tiles.push(tile(4,2,2,{...world,width:8192}))
assert.equal(readDisplayTileRect('forest'), null, '动画层不一致不能伪造坐标证据')
const nameFlow = await readFile(new URL('./name-label-flows.mjs', import.meta.url), 'utf8')
assert.match(nameFlow, /const zoomNames = async \(mid = 'forest'\)/)
assert.match(nameFlow, /mapDisplayRect\(page, mid\)/)
assert.match(nameFlow, /selectMap\('验收甲地图'\)\s+await zoomNames\('island'\)/)
assert.match(nameFlow, /image\.width >= 512 \* 8 - 1/, '保留真实世界投影倍率门')
console.log('map display: 20 lifecycle + 8 native tile world-rect + 4 map-context assertions passed')
