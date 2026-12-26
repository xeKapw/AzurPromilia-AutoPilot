import { test } from 'node:test'
import assert from 'node:assert/strict'
import { gameDisplay } from '../src/gameDisplay.ts'

test('header follows the running mode, with the child worker taking precedence', () => {
  assert.equal(gameDisplay(false, false).mode, 'display.local')
  assert.equal(gameDisplay(false, true).mode, 'display.cloud')
  assert.equal(gameDisplay(true, false).mode, 'display.session')
  assert.equal(gameDisplay(true, true).mode, 'display.session')
})

test('missing, minimized and invalid dimensions remain pending without an alert', () => {
  for (const size of [null, undefined, { width: 0, height: 0 }, { width: -1, height: 720 }, { width: 1280, height: NaN }]) {
    const display = gameDisplay(false, true, size)
    assert.equal(display.warning, '')
    assert.equal(display.resolution, '')
  }
})

test('require at least 1280 by 720 and exact 16:9 for all three modes', () => {
  for (const [child, cloud] of [[true, false], [false, true], [false, false]]) {
    for (const [width, height, expected] of [[1280, 720, ''], [1920, 1080, ''], [2560, 1440, ''],
      [1024, 576, 'display.small'], [1920, 1200, 'display.ratio'], [1281, 720, 'display.ratio'],
      [1279, 720, 'display.both'], [1280, 719, 'display.both'], [1024, 768, 'display.both']]) {
      const display = gameDisplay(child, cloud, { width, height })
      assert.equal(display.warning, expected)
      assert.equal(display.resolution, `${width}×${height}`)
    }
  }
})
