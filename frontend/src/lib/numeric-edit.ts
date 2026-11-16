export type NumericField = 'x' | 'y' | 'altitude_seconds' | 'landing_seconds'
export interface NumericEdit {
  pointId: string
  field: NumericField
  text: string
}
export const numericKey = (pointId: string, field: NumericField) => JSON.stringify([pointId, field])
export const numericLabel = (field: NumericField) =>
  field === 'altitude_seconds' ? '升降秒数' : field === 'landing_seconds' ? '落地等待秒数' : field.toUpperCase()
/** 与 src/map/patrol_routes.py 的校验范围一致；落地等待是退出飞行后的 sleep，只能为非负。 */
export const LANDING_SECONDS_MAX = 10
export function numericRange(field: NumericField): [number, number] {
  if (field === 'altitude_seconds') return [-15, 15]
  if (field === 'landing_seconds') return [0, LANDING_SECONDS_MAX]
  return [-1e12, 1e12]
}
/** 旧航线/旧夹具可能没有落地等待字段，按引擎默认 0 读。 */
export const numericValue = (point: { [key in NumericField]?: number }, field: NumericField) => point[field] ?? 0
export function parseNumeric(
  text: string,
  field: NumericField,
): { ok: true; value: number } | { ok: false; message: string } {
  const clean = text.trim()
  if (!clean) return { ok: false, message: '请输入数值，不能留空。' }
  if (!/^[+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?$/.test(clean))
    return { ok: false, message: '输入尚未完成，请填写完整数值。' }
  const value = Number(clean)
  if (!Number.isFinite(value)) return { ok: false, message: '数值必须是有限数字。' }
  const [low, high] = numericRange(field)
  if (value < low || value > high)
    return {
      ok: false,
      message:
        field === 'altitude_seconds'
          ? '升降秒数须在−15～15之间。'
          : field === 'landing_seconds'
            ? `落地等待须在0～${LANDING_SECONDS_MAX}秒之间。`
            : '坐标绝对值不能超过10¹²。',
    }
  return { ok: true, value }
}
