export type GameDisplaySize = { width: number; height: number }

export function gameDisplay(child: boolean, cloud: boolean, size?: GameDisplaySize | null) {
  const mode = child ? 'display.session' : cloud ? 'display.cloud' : 'display.local'
  if (!size || !Number.isInteger(size.width) || !Number.isInteger(size.height) || size.width <= 0 || size.height <= 0)
    return { mode, resolution: '', warning: '' }
  const { width, height } = size
  const small = width < 1280 || height < 720
  const ratio = width * 9 !== height * 16
  const warning = small && ratio ? 'display.both' : small ? 'display.small' : ratio ? 'display.ratio' : ''
  return { mode, resolution: `${width}×${height}`, warning }
}
