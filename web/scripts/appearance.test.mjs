import test from 'node:test'
import assert from 'node:assert/strict'
import { currentIcon, iconUrl, palettes, readAppearance, readColorMode, resolveTheme, skinFor } from '../src/appearance.ts'

test('new, system and invalid preferences follow the active system color scheme', () => {
  for (const saved of [null, 'system', '', 'invalid']) {
    const mode = readColorMode(saved)
    assert.equal(mode, 'system')
    assert.equal(resolveTheme(mode, false), 'light')
    assert.equal(resolveTheme(mode, true), 'dark')
  }
})

test('explicit light and dark choices survive system changes and upgrades', () => {
  for (const saved of ['dark', 'light']) {
    assert.equal(resolveTheme(readColorMode(saved), true), saved)
    assert.equal(resolveTheme(readColorMode(saved), false), saved)
  }
})

test('fresh, legacy and damaged preferences start on Star with matching icon', () => {
  for (const value of [null, '', 'classic', 'chick', 'null', '{}', '{', '{"palette":"unknown","icon":"classic"}'])
    assert.deepEqual(readAppearance(value), { palette: 'star', icon: null })
})

test('each saved palette can follow the theme or keep a separate icon', () => {
  for (const palette of palettes) {
    for (const icon of [null, ...palettes]) {
      const saved = readAppearance(JSON.stringify({ palette, icon }))
      assert.deepEqual(saved, { palette, icon })
      assert.equal(currentIcon(saved), icon ?? palette)
      assert.equal(currentIcon({ ...saved, palette: 'sakura' }), icon ?? 'sakura')
    }
  }
})

test('Star Q keeps its own icon while sharing the Star skin', () => {
  const saved = readAppearance('{"palette":"star-q","icon":null}')
  assert.equal(saved.palette, 'star-q')
  assert.equal(skinFor(saved.palette), skinFor('star'))
  assert.equal(iconUrl(currentIcon(saved)), './brand/star-q.webp')
  assert.equal(currentIcon({ ...saved, icon: 'sakura' }), 'sakura')
  assert.equal(skinFor('sakura'), 'sakura')
})

test('invalid icon reverts to the saved palette', () => {
  const saved = readAppearance('{"palette":"sakura","icon":"arbitrary.ico"}')
  assert.deepEqual(saved, { palette: 'sakura', icon: null })
})
