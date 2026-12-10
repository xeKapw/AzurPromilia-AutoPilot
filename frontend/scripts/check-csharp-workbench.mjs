import assert from 'node:assert/strict'
import { readFile } from 'node:fs/promises'
import { createRequire } from 'node:module'
import { runInNewContext } from 'node:vm'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import ts from 'typescript'

const source = await readFile(new URL('../src/features/routes/CSharpWorkbench.tsx', import.meta.url), 'utf8')
const compiled = ts.transpileModule(source, {
  compilerOptions: { jsx: ts.JsxEmit.ReactJSX, module: ts.ModuleKind.CommonJS },
}).outputText
const require = createRequire(import.meta.url)
const exports = {}
const fixture = {
  maps: { data: [{ id: 'sprout_valley', name: '新芽山谷' }, { id: 'felis', name: '弗利斯城邦' }] },
  routes: { data: { route_store: { routes: [{ id: 'one', name: '示例普通航线', waypoints: [{ x: 1, y: 2 }] }] } } },
  tiles: { data: { state: 'unavailable' } },
}
const modules = {
  '@/components/ui/button': { Button: ({ children, 'aria-pressed': selected }) => createElement('button', { 'aria-pressed': selected }, children) },
  '@/components/ui/select': { Select: ({ options }) => createElement('div', null, options.map(option => option.label).join(' / ')) },
  '@/features/map/controller': { mapController: { onReady: () => () => {} } },
  '@/features/routes/LocalizationProbePanel': { LocalizationProbePanel: () => createElement('button', null, '检测游戏画面') },
  '@/lib/queries': { useMaps: () => fixture.maps, useRoutes: () => fixture.routes, useTiles: () => fixture.tiles },
  '@/stores/ui': { useUi: () => ({ mapId: 'sprout_valley', hoverRoute: null }) },
}
runInNewContext(compiled, { exports, require: (id) => modules[id] ?? require(id) })

const render = (localizationProbe = false) => renderToStaticMarkup(createElement(exports.CSharpWorkbench, { localizationProbe }, createElement('div', null, '底图视图')))
const ready = render()
assert.match(ready, /新芽山谷 \/ 弗利斯城邦/)
assert.match(ready, /aria-pressed="true".*?示例普通航线/)
assert.match(ready, /sprout_valley\.png/)
assert.doesNotMatch(ready, /运行界面演示|加载任务配置|运行环境/)
assert.doesNotMatch(ready, /检测游戏画面/)
assert.match(render(true), /检测游戏画面/)

fixture.routes = { isLoading: true }
assert.match(render(), /正在读取航线/)
fixture.maps = { error: new Error('地图目录不可用') }
fixture.routes = { isPending: true, isLoading: false }
assert.doesNotMatch(render(), /正在读取航线/)
fixture.routes = { error: new Error('测试连接错误') }
assert.match(render(), /读取航线失败：测试连接错误/)
console.log('C# 预览可查看默认航线、切图选项和读档错误提示。')
