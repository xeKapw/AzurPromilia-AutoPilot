import { test } from 'node:test'
import assert from 'node:assert/strict'
import { cloudDisplay, cloudView, hidden, viewBounds } from '../src/cloudView.ts'

test('cloud slot rounds inward at fractional display scales and keeps the full 16:9 slot', () => {
  const rect = { left: 71.15, top: 100.3, right: 1208.75, bottom: 740.2 }
  for (const scale of [1, 101 / 96, 1.25, 1.5, 1.75, 2]) {
    const { x, y, width, height } = viewBounds(rect, scale, true)
    assert.ok(x >= rect.left * scale && y >= rect.top * scale)
    assert.ok(x + width <= rect.right * scale && y + height <= rect.bottom * scale)
    assert.ok(Math.abs(width / height - 16 / 9) < .006)
  }
})

test('cloud input mode can change without a resize and a collapsed slot cannot take input', () => {
  const rect = { left: 12, top: 31, right: 972, bottom: 571 }
  const manual = viewBounds(rect, 1.25, true)
  assert.equal(manual.interactive, true)
  assert.deepEqual(viewBounds(rect, 1.25, false), { ...manual, interactive: false })
  assert.deepEqual(viewBounds({ ...rect, bottom: 31 }, 1.25, true), hidden)
})

test('cloud readiness requires live playback and a current binding even after a mode switch', () => {
  const settings = { enabled: true, browserPath: '', profileDirectory: '' }
  const state = { enabled: true, connected: true, phase: 'Play', captureId: 1, ready: true }
  assert.equal(cloudView(settings, undefined, 'connect').state, 'connecting')
  assert.equal(cloudView(settings, state, '').ready, true)
  for (const patch of [{ connected: false }, { captureId: 0 }, { enabled: false }, { phase: 'Login' }, { phase: 'Queue' }]) {
    assert.equal(cloudView(settings, { ...state, ...patch }, '').ready, false)
  }
  assert.equal(cloudView(settings, state, 'disconnect').ready, false)
})

test('cloud startup distinguishes page, video, geometry and first frame waits', () => {
  const view = (phase, waitKey = '') => cloudView({ enabled: true }, {
    enabled: true, connected: true, phase, waitKey, captureId: 0, ready: false,
  }, '')
  assert.equal(view('Unknown').labelKey, 'cloud.wait.page')
  assert.equal(view('Loading').labelKey, 'cloud.wait.video')
  for (const issue of ['size', 'occluded', 'stable', 'paused', 'page']) {
    const state = view('Loading', 'cloud.wait.' + issue)
    assert.equal(state.labelKey, 'cloud.wait.' + issue)
    assert.equal(state.ready, false)
  }
  assert.equal(view('Play', 'cloud.wait.stable').labelKey, 'cloud.wait.frame')
  assert.equal(view('Login', 'cloud.wait.size').state, 'login')
  assert.equal(view('Queue', 'cloud.wait.size').state, 'queue')
})

test('cloud viewing uses read-only capture until explicitly unlocked and never exposes input during a task', () => {
  assert.deepEqual(cloudDisplay(true, 'Play', false, false), { interactive: false, preview: true })
  assert.deepEqual(cloudDisplay(true, 'Loading', false, false), { interactive: false, preview: true })
  assert.deepEqual(cloudDisplay(true, 'Play', true, false), { interactive: true, preview: false })
  for (const phase of ['Play', 'Loading', 'Unknown']) {
    assert.deepEqual(cloudDisplay(true, phase, true, true), { interactive: false, preview: true })
  }
  for (const phase of ['Login', 'Queue', 'Lobby', 'Ended']) {
    assert.deepEqual(cloudDisplay(true, phase, false, false), { interactive: false, preview: false })
    assert.equal(cloudDisplay(true, phase, true, false).interactive, true)
    assert.equal(cloudDisplay(true, phase, true, true).interactive, false)
  }
  assert.deepEqual(cloudDisplay(false, 'Play', true, false), { interactive: false, preview: false })
})
