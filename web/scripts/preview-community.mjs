// Offline only. Compile the host component; the author's JSON is inert data, never source.
import { buildSync } from 'esbuild'
import { readFileSync, writeFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const root = fileURLToPath(new URL('../', import.meta.url))
const { item, program } = JSON.parse(readFileSync(0, 'utf8'))
const data = { row: { item, source: 'local' }, panel: { program: {
  schemaVersion: program.schemaVersion, plans: program.plans,
  view: program.view, presets: program.presets, actions: program.actions ?? (program.entry ? { main: program } : {}),
} } }
const view = program.view
if (view?.source === 'codex' || (view?.source === 'dashboard' &&
    view.tabs.some(tab => tab.blocks.some(block => block.kind === 'codex')))) {
  const dir = resolve(root, '../content/games/azur-promilia/codex')
  data.panel.entries = JSON.parse(readFileSync(resolve(dir, 'kibo_codex.json'), 'utf8'))
    .map(({ id, name, image, element, is_variant }) => ({
      id, name, element, isVariant: is_variant, image: 'data:image/png;base64,' + readFileSync(resolve(dir, 'images', image)).toString('base64'),
      owned: false, skillCount: 0, skillGoal: 50, reached: false, starBondRemaining: is_variant ? 1 : 5, needsStarBond: true,
    }))
}
const js = buildSync({
  absWorkingDir: root, bundle: true, write: false, minify: true, jsx: 'automatic',
  stdin: { resolveDir: root, loader: 'tsx', contents: [
    "import { createRoot } from 'react-dom/client'",
    "import { Panel } from './src/Community'",
    "import { calculate } from './scripts/community-calculate.mjs'",
    "const props = JSON.parse(document.getElementById('payload').textContent)",
    "createRoot(document.getElementById('root')).render(<Panel {...props} calculate={calculate} close={() => location.reload()} preview/>)",
  ].join('\n') },
}).outputFiles[0].text
const css = ['theme','shell','finish','skins','plugins','pluginScreen'].map(name => readFileSync(resolve(root, 'src', name + '.css'), 'utf8'))
  .join('\n').replace(/url\('\.\/\w+\.svg'\)/g, 'none')
writeFileSync(process.argv[2], [
  '<!doctype html><html lang="zh-CN" data-palette="star"><meta charset="utf-8"><title>APAP NEXT</title>',
  '<meta http-equiv="Content-Security-Policy" content="default-src \'none\'; img-src data:; script-src \'unsafe-inline\'; style-src \'unsafe-inline\'">',
  '<style>', css, '</style><div id="root"></div><script id="payload" type="application/json">',
  JSON.stringify(data).replaceAll('<', '\\u003c'), '</script><script>', js.replace(/<\/script/gi, '<\\/script'), '</script></html>',
].join(''), { flag: 'wx' })
