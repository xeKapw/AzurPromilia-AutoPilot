/** 动作录制的纯展示与导入预检；不读网络、不碰 DOM，组件与离线脚本共用。 */

export const MAX_IMPORT_EVENTS = 20000
export const MAX_IMPORT_BYTES = 4 * 1024 * 1024

/** pynput 键名到界面文案；未列出的单字符键直接显示原字符。 */
const KEY_LABELS: Record<string, string> = {
  space: '空格',
  esc: 'Esc',
  enter: '回车',
  tab: 'Tab',
  backspace: '退格',
  delete: 'Delete',
  caps_lock: 'CapsLock',
  shift: 'Shift',
  shift_l: '左Shift',
  shift_r: '右Shift',
  ctrl: 'Ctrl',
  ctrl_l: '左Ctrl',
  ctrl_r: '右Ctrl',
  alt: 'Alt',
  alt_l: '左Alt',
  alt_r: '右Alt',
  alt_gr: 'AltGr',
  cmd: 'Win',
  cmd_l: '左Win',
  cmd_r: '右Win',
  up: '↑',
  down: '↓',
  left: '←',
  right: '→',
  home: 'Home',
  end: 'End',
  page_up: 'PageUp',
  page_down: 'PageDown',
  insert: 'Insert',
  print_screen: 'PrintScreen',
  mouse_left: '鼠标左键',
  mouse_right: '鼠标右键',
  mouse_middle: '鼠标中键',
}

export function keyLabel(key: string): string {
  return KEY_LABELS[key] ?? key
}

/** 按键组合概览；超过 6 个只提示还有多少种，不堆整段按键表。 */
export function keySummary(keys: string[]): string {
  if (!keys.length) return '没有按键'
  const labels = keys.slice(0, 6).map(keyLabel)
  return labels.join(' + ') + (keys.length > 6 ? ` 等 ${keys.length} 种` : '')
}

/** 单次动作的说明：键名 + 起止秒 + 持续秒。 */
export function describeAction(action: { key: string; start: number; duration: number }): string {
  return `${keyLabel(action.key)} · 第 ${action.start.toFixed(2)} 秒起，持续 ${action.duration.toFixed(2)} 秒`
}

/** 时长展示：不足一分钟给两位小数秒，超过给分秒；无效值显示占位符。 */
export function formatSeconds(value: number): string {
  if (!Number.isFinite(value) || value < 0) return '—'
  if (value < 60) return `${value.toFixed(2)} 秒`
  const minutes = Math.floor(value / 60)
  return `${minutes} 分 ${(value - minutes * 60).toFixed(1)} 秒`
}

export type ImportCheck =
  | { ok: true; document: Record<string, unknown> }
  | { ok: false; error: string }

/**
 * 导入前的客户端预检：只拦明显不合规的文件，让用户立刻看到原因。
 * 权威校验在后端，这里通过的文档仍可能被服务端拒绝。
 */
export function validateImportText(text: string): ImportCheck {
  const size = new TextEncoder().encode(text).length
  if (!size) return { ok: false, error: '文件为空。' }
  if (size > MAX_IMPORT_BYTES) {
    return { ok: false, error: `文件超过 ${Math.round(MAX_IMPORT_BYTES / 1024 / 1024)} MB，请改放已导出的动作文件。` }
  }
  let value: unknown
  try {
    value = JSON.parse(text)
  } catch {
    return { ok: false, error: '文件不是有效的 JSON。' }
  }
  if (!value || typeof value !== 'object' || Array.isArray(value)) {
    return { ok: false, error: '动作文件必须是 JSON 对象。' }
  }
  const document = value as Record<string, unknown>
  if (document.schema !== 1) return { ok: false, error: '不支持的动作文件版本；只接受 schema 1。' }
  const duration = document.duration
  if (typeof duration !== 'number' || !Number.isFinite(duration) || duration < 0) {
    return { ok: false, error: '动作文件的总时长无效。' }
  }
  const events = document.events
  if (!Array.isArray(events)) return { ok: false, error: '动作文件缺少按键序列。' }
  if (events.length > MAX_IMPORT_EVENTS) {
    return { ok: false, error: `按键序列超过 ${MAX_IMPORT_EVENTS} 条，未被导入。` }
  }
  for (const event of events) {
    if (!event || typeof event !== 'object') return { ok: false, error: '按键序列格式无效。' }
    const item = event as Record<string, unknown>
    if (item.kind !== 'down' && item.kind !== 'up') return { ok: false, error: '按键的按下/松开类型无效。' }
    if (typeof item.key !== 'string' || !item.key) return { ok: false, error: '按键序列里有空键名。' }
    if (typeof item.t !== 'number' || !Number.isFinite(item.t) || item.t < 0 || item.t > duration) {
      return { ok: false, error: '按键时间无效或超出总时长。' }
    }
  }
  return { ok: true, document }
}
