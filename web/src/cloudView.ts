import type { CloudSettings, CloudStatus } from './model'

export type CloudState = 'off' | 'loading' | 'connecting' | 'login' | 'queue' | 'entering' | 'ready' | 'error'
export type CloudPending = '' | 'connect' | 'disconnect'
export type CloudView = {
  loaded: boolean
  state: CloudState
  labelKey: string
  detailKey: string
  savedEnabled: boolean
  runtimeEnabled: boolean
  connected: boolean
  ready: boolean
  phase: string
  phaseKey: string
  captureId: number
  fps: number
  pending: CloudPending
}

export function cloudView(saved: CloudSettings | null | undefined, status: CloudStatus | undefined, pending: CloudPending): CloudView {
  const savedEnabled = saved?.enabled === true
  const runtimeEnabled = status?.enabled === true
  const connected = status?.connected === true
  const captureId = status?.captureId ?? 0
  const fps = status?.fps ?? 0
  const base = {
    loaded: !!status, savedEnabled, runtimeEnabled, connected, pending, ready: false,
    phase: status?.phase ?? '', phaseKey: status?.phaseKey ?? '', captureId, fps,
  }
  if (!status) return pending === 'connect'
    ? { ...base, state: 'connecting', labelKey: 'cloud.state.connecting', detailKey: '' }
    : { ...base, state: 'loading', labelKey: 'cloud.state.loading', detailKey: '' }
  if (!runtimeEnabled) return { ...base, state: 'off', labelKey: 'cloud.state.off', detailKey: '' }
  if (pending === 'connect') return { ...base, state: 'connecting', labelKey: 'cloud.state.connecting', detailKey: '' }
  if (connected && status.phase.toLowerCase() === 'play' && status.ready && captureId > 0 && !pending)
    return { ...base, state: 'ready', labelKey: 'cloud.state.ready', detailKey: '', ready: true }
  if (!connected) return { ...base, state: 'error', labelKey: 'cloud.state.disconnected',
    detailKey: status.phase !== 'Unknown' ? status.phaseKey : '' }
  switch (status.phase.toLowerCase()) {
    case 'loading': return { ...base, state: 'loading', labelKey: status.waitKey || 'cloud.wait.video', detailKey: '' }
    case 'play': return { ...base, state: 'loading', labelKey: 'cloud.wait.frame', detailKey: '' }
    case 'login': return { ...base, state: 'login', labelKey: 'cloud.state.login', detailKey: status.phaseKey }
    case 'queue': return { ...base, state: 'queue', labelKey: 'cloud.state.queue', detailKey: status.phaseKey }
    case 'unknown': return { ...base, state: 'loading', labelKey: status.waitKey || 'cloud.wait.page', detailKey: '' }
    case 'start':
    case 'resume':
      return { ...base, state: 'entering', labelKey: 'cloud.lobbyReady', detailKey: '' }
    case 'lobby': return { ...base, state: 'entering', labelKey: 'cloud.state.entering', detailKey: status.phaseKey }
    case 'ended': return { ...base, state: 'error', labelKey: 'cloud.state.disconnected', detailKey: status.phaseKey }
    default: return { ...base, state: 'error', labelKey: 'cloud.state.error', detailKey: status.phaseKey }
  }
}

// Only a manual unlock on the current page may expose the live player to input.
export function cloudDisplay(connected: boolean, phase: string, manual: boolean, active: boolean) {
  const interactive = connected && manual && !active
  const stage = phase.toLowerCase()
  // A brief transition back to Loading must not resize the player all over again.
  const preview = connected && !interactive &&
    (stage === 'play' || stage === 'loading' || (active && stage === 'unknown'))
  return { interactive, preview }
}

export const hidden = { x: 0, y: 0, width: 0, height: 0, interactive: false }

export function viewBounds({ left, top, right, bottom }: Pick<DOMRect, 'left' | 'top' | 'right' | 'bottom'>,
  ratio: number, interactive: boolean) {
  const x = Math.ceil(left * ratio), y = Math.ceil(top * ratio)
  const width = Math.floor(right * ratio) - x, height = Math.floor(bottom * ratio) - y
  if (!(width > 0 && height > 0 && x >= 0 && y >= 0)) return hidden
  return { x, y, width, height, interactive }
}
