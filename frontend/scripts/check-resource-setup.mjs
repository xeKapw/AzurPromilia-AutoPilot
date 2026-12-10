import assert from 'node:assert/strict'
import { readFile } from 'node:fs/promises'
import vm from 'node:vm'
import ts from 'typescript'

// 渲染实际资源面板，只替换React状态/查询/UI边界；不启浏览器、不联网、不调用真实引擎。
const source = await readFile(new URL('../src/features/setup/ResourceSetupPanel.tsx', import.meta.url), 'utf8')
const output = ts.transpileModule(source, {
  compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2022, jsx: ts.JsxEmit.ReactJSX },
}).outputText
const state = []
let stateIndex = 0
let buildKind = 'frozen'
let isFetching = false
const calls = []
const map = (id, label) => ({ id, label, kind: 'map', required: true, available: true, installed: false,
  size: 1000000, version: 'fixture', source_url: 'https://wiki.biligame.com/ap/', license_note: '' })
let data = { readonly: false, busy: false, status: 'idle', error: '', catalog_status: 'ready', hint: '旧运行资源提示不应出现',
  packages: [map('felis', '弗利斯'), map('sprout', '新芽'), { ...map('ocr', 'OCR下载旧按钮'), kind: 'ocr' },
    { ...map('icons', '图标下载旧按钮'), kind: 'icons' }, { ...map('templates', '模板下载旧按钮'), kind: 'templates' }],
  checks: [{ key: 'maps', label: '至少一张地图', available: false, detail: '仅检查本地文件' },
    { key: 'ocr', label: 'OCR旧检查', available: true, detail: '过时的资源准备提示' }], progress: { bytes: 0, total: 0 } }
const modules = {
  react: { useState: (initial) => {
    const index = stateIndex++
    if (!(index in state)) state[index] = initial
    return [state[index], (next) => { state[index] = typeof next === 'function' ? next(state[index]) : next }]
  } },
  'react/jsx-runtime': { Fragment: 'fragment', jsx: (type, props) => ({ type, props }), jsxs: (type, props) => ({ type, props }) },
  'lucide-react': { Download: 'download-icon', ExternalLink: 'external-icon', RefreshCw: 'refresh-icon', PackageCheck: 'check-icon' },
  '@/components/ui/badge': { Badge: 'badge' },
  '@/components/ui/button': { Button: 'button' },
  '@/components/ui/checkbox': { Checkbox: 'checkbox' },
  '@/lib/product': { PRODUCT_OBT_MAP_RELEASE_URL: 'https://github.com/xeKapw/AzurPromilia-AutoPilot/releases/tag/obt' },
  '@/lib/queries': {
    useResourceSetup: () => ({ data, error: null, isFetching, refetch: () => calls.push('refresh') }),
    useHealth: () => ({ data: { build: { kind: buildKind } } }),
    useAppRestart: () => ({ isPending: false, error: null, mutate: () => calls.push('restart') }),
    useResourceSetupStart: () => ({ isPending: false, error: null, mutate: (ids) => calls.push(ids) }),
    useResourceSetupCancel: () => ({ isPending: false, error: null, mutate: () => calls.push('cancel') }),
  },
}
const exports = {}
vm.runInNewContext(output, { exports, URL, require: (name) => {
  assert.ok(Object.hasOwn(modules, name), `未替换的依赖：${name}`)
  return modules[name]
} })
const render = () => { stateIndex = 0; return exports.ResourceSetupPanel() }
const nodes = (value) => !value || typeof value !== 'object' ? [] : Array.isArray(value)
  ? value.flatMap(nodes) : [value, ...nodes(value.props?.children)]
const text = (value) => value == null || typeof value === 'boolean' ? '' : typeof value !== 'object'
  ? String(value) : Array.isArray(value) ? value.map(text).join('') : text(value.props?.children)
const checkboxes = (tree) => nodes(tree).filter((item) => item.type === 'checkbox')
const button = (tree, label) => nodes(tree).find((item) => item.type === 'button' && text(item).includes(label))
const links = (tree) => nodes(tree).filter((item) => item.type === 'a')
const runtimeSection = (tree) => nodes(tree).find((item) => item.type === 'section' && item.props['aria-labelledby'] === 'runtime-setup-heading')
const runtimeRows = (tree) => nodes(runtimeSection(tree)).filter((item) => item.type === 'li')
const legacyData = data

let tree = render()
assert.equal(runtimeSection(tree), undefined)
assert.equal(calls.length, 0)
assert.deepEqual(checkboxes(tree).map((item) => item.props['aria-label']), ['弗利斯', '新芽'])
assert.deepEqual(checkboxes(tree).map((item) => item.props.checked), [true, false])
assert.match(text(tree), /模板、图标与 OCR 已随包提供/)
assert.match(text(tree), /至少一张地图/)
assert.doesNotMatch(text(tree), /OCR下载旧按钮|图标下载旧按钮|模板下载旧按钮|OCR旧检查|旧运行资源提示/)
assert.match(text(tree), /MiB|KiB/)
assert.equal(text(button(tree, '下载所选地图')), '下载所选地图')
button(tree, '下载所选地图').props.onClick()
assert.deepEqual(JSON.parse(JSON.stringify(calls.pop())), { packageIds: ['felis'], source: 'bwiki' })
checkboxes(tree)[0].props.onCheckedChange(false)
tree = render()
assert.equal(button(tree, '下载所选地图').props.disabled, true)
checkboxes(tree)[1].props.onCheckedChange(true)
tree = render()
button(tree, '下载所选地图').props.onClick()
assert.deepEqual(JSON.parse(JSON.stringify(calls.pop())), { packageIds: ['sprout'], source: 'bwiki' })
for (const [label, source] of [['promilia.wiki', 'promilia_wiki'], ['GitHub Release', 'github'], ['BWIKI（默认）', 'bwiki']]) {
  button(tree, label).props.onClick()
  tree = render()
  assert.deepEqual(checkboxes(tree).map((item) => item.props.checked), [false, true])
  assert.equal(button(tree, label).props['aria-checked'], true)
  button(tree, '下载所选地图').props.onClick()
  assert.deepEqual(JSON.parse(JSON.stringify(calls.pop())), { packageIds: ['sprout'], source })
}

for (const mode of [{ readonly: true }, { busy: true }, { status: 'running' }]) {
  const original = data
  data = { ...data, ...mode }
  tree = render()
  assert.ok(checkboxes(tree).every((item) => item.props.disabled))
  assert.equal(button(tree, '下载所选地图').props.disabled, true)
  if (data.status === 'running') {
    button(tree, '取消').props.onClick()
    assert.equal(calls.pop(), 'cancel')
  }
  data = original
}
for (const [phase, label] of Object.entries({ downloading: '正在下载', retry_wait: '正在重试', assembling: '正在生成地图', verifying: '正在校验', installing: '正在安装' })) {
  data = { ...data, status: 'running', progress: { bytes: 1024, total: 2048, phase } }
  tree = render()
  assert.match(text(tree), new RegExp(label))
  const progress = nodes(tree).find((item) => item.type === 'progress')
  assert.equal(progress.props.value, 1024)
  assert.equal(progress.props.max, 2048)
}
data = { ...data, status: 'running', progress: { bytes: 4096, total: 8192, tiles_completed: 7, tiles_total: 16, tiles_cached: 3, speed_bps: 2048, eta_seconds: 4, packages: { felis: { bytes: 2048, total: 4096, tiles_completed: 4, tiles_total: 8, tiles_cached: 2, phase: 'downloading', status: 'running', source: 'GitHub Release' } } } }
assert.match(text(render()), /7\/16 块|7 \/ 16 块/)
assert.match(text(render()), /4\/8 块|4 \/ 8 块/)
// compact progress bar omits redundant cached count
assert.match(text(render()), /KiB\/s/)
assert.match(text(render()), /剩余约 4 秒/)
assert.doesNotMatch(text(render()), /\/ 256 块/)
data = { ...data, status: 'idle' }
assert.ok(button(render(), '继续下载'))
data = { ...data, status: 'completed' }
assert.match(text(render()), /重启软件后生效/)
assert.equal(button(render(), '重启软件').props.variant, 'destructive')
button(render(), '重启软件').props.onClick()
assert.equal(calls.pop(), 'restart')
buildKind = 'source'
assert.equal(button(render(), '重启软件'), undefined)
buildKind = 'frozen'
data = { ...data, status: 'idle', checks: [...data.checks, { key: 'templates', available: false }] }
assert.match(text(render()), /随包文件缺失.*重新解压完整安装包/)
console.log('地图下载界面通过：仅两图、单图默认选择、下载源参数、写锁/readonly/取消、四阶段进度、红色destructive重启及随包资源提示。')

const runtimes = [
  { id: 'dotnet_desktop8', name: '.NET Desktop Runtime 8', available: false, version: null, required: false,
    description: '后台子会话需要；安装后可启用独立桌面窗口与原生截图。', windows_default: 'Windows 不自带，可按需安装。',
    download_url: 'https://aka.ms/dotnet/8.0/windowsdesktop-runtime-win-x64.exe',
    docs_url: 'https://learn.microsoft.com/zh-cn/dotnet/core/install/windows' },
  { id: 'webview2', name: 'WebView2 Runtime', available: false, version: null, required: true,
    description: '用于显示 APAP 桌面界面。', windows_default: 'Windows 11 通常自带，Windows 10 需以检测结果为准。',
    download_url: 'https://go.microsoft.com/fwlink/p/?LinkId=2124703',
    docs_url: 'https://developer.microsoft.com/zh-cn/microsoft-edge/webview2/' },
  { id: 'net_framework', name: '.NET Framework', available: false, version: null, required: false,
    description: '用于兼容部分 Windows 组件。', windows_default: 'Windows 通常自带，版本随系统而异。',
    download_url: 'https://dotnet.microsoft.com/zh-cn/download/dotnet-framework',
    docs_url: 'https://learn.microsoft.com/zh-cn/dotnet/framework/install/' },
]
state.length = 0
calls.length = 0
data = { ...legacyData, runtime_dependencies: runtimes }
tree = render()
const runtimeCard = runtimeSection(tree)
assert.ok(runtimeCard)
assert.ok(nodes(tree).indexOf(runtimeCard) > nodes(tree).findIndex((item) => item.type === 'h3' && text(item) === '下载地图'))
assert.equal(runtimeRows(tree).length, 3)
assert.equal(checkboxes(runtimeCard).length, 0)
assert.equal(nodes(runtimeCard).filter((item) => item.type === 'button').length, 0)
assert.match(text(runtimeCard), /运行环境/)
assert.match(text(runtimeCard), /重新检测并重启/)
assert.doesNotMatch(text(tree), /运行环境已随程序提供/)
for (const [index, row] of runtimeRows(tree).entries()) {
  assert.ok(text(row).includes(runtimes[index].required ? '未安装' : '未安装 · 可选'))
  assert.equal(links(row).length, 1)
}
assert.deepEqual(checkboxes(tree).map((item) => item.props['aria-label']), ['弗利斯', '新芽'])
assert.equal(calls.length, 0)
button(tree, '下载所选地图').props.onClick()
assert.deepEqual(JSON.parse(JSON.stringify(calls.pop())), { packageIds: ['felis'], source: 'bwiki' })

// 查询刷新和官网链接在只读、巡航中、地图下载中均可用；不会触发安装或自动重启。
for (const mode of [{}, { readonly: true }, { busy: true }, { status: 'running' }]) {
  data = { ...legacyData, ...mode, runtime_dependencies: runtimes }
  tree = render()
  const runtimeLinks = links(runtimeSection(tree))
  assert.equal(runtimeLinks.length, 3)
  for (const link of runtimeLinks) {
    assert.equal(link.props.target, '_blank')
    assert.equal(link.props.rel, 'noreferrer')
    assert.equal(link.props.onClick, undefined)
    assert.equal(link.props.download, undefined)
    assert.equal(link.props.disabled, undefined)
    assert.equal(link.props['aria-disabled'], undefined)
    assert.ok(link.props['aria-label'].includes('官网') || link.props['aria-label'].includes('官方'))
  }
  if (Object.keys(mode).length) assert.equal(button(tree, '下载所选地图').props.disabled, true)
  assert.equal(button(tree, '重新检测').props.disabled, false)
  button(tree, '重新检测').props.onClick()
  assert.deepEqual(calls.splice(0), ['refresh'])
  isFetching = true
  assert.equal(button(render(), '重新检测').props.disabled, true)
  isFetching = false
}

// 安装后的新查询结果直接更新状态；已安装但无版本号时仍显示检测成功。
const versions = ['8.0.23', '131.0.2903.70', null]
data = { ...legacyData, runtime_dependencies: runtimes.map((item, index) => ({ ...item, available: true, version: versions[index] })) }
tree = render()
for (const [index, row] of runtimeRows(tree).entries()) {
  assert.match(text(row), /已安装/)
  if (versions[index]) assert.ok(text(row).includes(versions[index]))
  assert.equal(links(row).length, 0)
}
assert.equal(button(tree, '重启软件'), undefined)
assert.equal(calls.length, 0)

// 官网下载和说明使用同一过滤规则：限定 HTTPS、无凭据、标准端口、精确微软主机名。
const officialHosts = ['aka.ms', 'go.microsoft.com', 'dotnet.microsoft.com', 'developer.microsoft.com', 'learn.microsoft.com']
const linkCases = [
  ...officialHosts.map((host) => [`https://${host}/downloads?from=apap#runtime`, true]),
  ['https://DOTNET.MICROSOFT.COM:443/download/dotnet/8.0', true],
  ['http://aka.ms/runtime', false],
  ['javascript:alert(1)', false],
  ['data:text/html,test', false],
  ['file:///C:/runtime.exe', false],
  ['ms-appinstaller:?source=https://aka.ms/runtime', false],
  ['//aka.ms/runtime', false],
  ['/runtime.exe', false],
  ['', false],
  ['not a URL', false],
  ['https://user@aka.ms/runtime', false],
  ['https://:password@aka.ms/runtime', false],
  ['https://aka.ms@downloads.example/runtime', false],
  ['https://downloads.example/runtime', false],
  ['https://dotnet.microsoft.com.example/runtime', false],
  ['https://cdn.dotnet.microsoft.com/runtime', false],
  ['https://learn.microsoft.com./runtime', false],
  ['https://aka.ms:8443/runtime', false],
  ['https://localhost/runtime', false],
]
for (const [url, allowed] of linkCases) {
  data = { ...legacyData, runtime_dependencies: [{ ...runtimes[0], download_url: url }] }
  const card = runtimeSection(render())
  const runtimeLinks = links(card)
  const link = runtimeLinks.find((item) => text(item) === '下载')
  assert.equal(Boolean(link), allowed, `download_url: ${url}`)
  assert.equal(runtimeLinks.length, allowed ? 1 : 0)
  if (allowed) assert.equal(link.props.href, new URL(url).href)
}
assert.equal(calls.length, 0)

// 旧后端、空列表以及加载中均不虚报运行环境已安装，地图操作保持原有行为。
for (const fixture of [legacyData, { ...legacyData, runtime_dependencies: [] }]) {
  data = fixture
  tree = render()
  assert.equal(runtimeSection(tree), undefined)
  assert.equal(checkboxes(tree).length, 2)
  assert.equal(button(tree, '下载所选地图').props.disabled, false)
  button(tree, '重新检测').props.onClick()
  assert.deepEqual(calls.splice(0), ['refresh'])
}
data = undefined
tree = render()
assert.match(text(tree), /正在检查资源/)
assert.equal(runtimeSection(tree), undefined)
assert.equal(checkboxes(tree).length, 0)
assert.equal(calls.length, 0)
console.log('运行环境界面通过：缺少/已安装/版本缺省、独立卡片、旧后端兼容、只读与忙碌时可查看、刷新、微软官方 URL 过滤及零安装调用。')

// 实际外观页：仅调整选项顺序，挂载不得覆盖任何已保存的主题/色板。
const appearanceSource = await readFile(new URL('../src/features/settings/AppearancePage.tsx', import.meta.url), 'utf8')
const appearanceExports = {}
let appearance = { theme: 'light', palette: 'sprout', reduced_motion: false }
const appearanceWrites = []
const appearanceModules = {
  'react/jsx-runtime': modules['react/jsx-runtime'],
  '@/components/ui/segmented': { Segmented: 'segmented' },
  '@/components/ui/switch': { Switch: 'switch' },
  '@/lib/queries': {
    useAppearance: () => ({ data: { settings: appearance }, error: null }),
    useAppearanceSet: () => ({ mutate: (value) => appearanceWrites.push(value), isPending: false }),
  },
}
vm.runInNewContext(ts.transpileModule(appearanceSource, {
  compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2022, jsx: ts.JsxEmit.ReactJSX },
}).outputText, { exports: appearanceExports, require: (name) => appearanceModules[name] })
for (const theme of ['light', 'dark', 'auto']) {
  appearance = { ...appearance, theme, palette: 'neutral' }
  const page = appearanceExports.AppearancePage()
  const themeControl = nodes(page).find((node) => node.props?.['aria-label'] === '主题')
  assert.deepEqual(Array.from(themeControl.props.options, (item) => item.value), ['light', 'dark', 'auto'])
  assert.equal(themeControl.props.value, theme)
  assert.equal(nodes(page).find((node) => node.props?.['aria-label'] === '强调色').props.value, 'neutral')
}
assert.equal(appearanceWrites.length, 0)
const uiSource = await readFile(new URL('../src/stores/ui.ts', import.meta.url), 'utf8')
assert.match(uiSource, /theme: 'light'/)
assert.match(uiSource, /palette: 'sprout'/)
console.log('外观默认light+sprout、浅/深/auto顺序、三种已保存主题及neutral偏好挂载零写通过。')
