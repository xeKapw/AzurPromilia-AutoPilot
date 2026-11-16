/** 起飞点升降提醒：TP 落地只起飞不爬升，爬升高度由起飞点的“升降(秒)”决定。 */

interface DeparturePoint {
  id: string
  altitude_seconds: number
  ground_arrival: boolean
}

export interface DepartureWarning {
  index: number
  pointId: string
  message: string
}

/**
 * 找出“下一段要飞、但本点升降没填正数”的起飞点：
 * - 航点 1（TP 出发点）后面直接飞行；
 * - 陆行结束的点（本点为陆行到达）后面接飞行段。
 * 这类点升降为 0 时角色起飞后贴地悬停，首段很容易撞地形。不阻止保存。
 */
export function departureAltitudeWarnings(points: readonly DeparturePoint[]): DepartureWarning[] {
  const warnings: DepartureWarning[] = []
  for (let index = 0; index + 1 < points.length; index++) {
    const point = points[index]
    const takesOff = !points[index + 1].ground_arrival && (index === 0 || point.ground_arrival)
    if (!takesOff || point.altitude_seconds > 0) continue
    warnings.push({
      index,
      pointId: point.id,
      message:
        index === 0
          ? `航点 1 是 TP 出发点，后面直接飞行，但升降为 ${point.altitude_seconds} 秒：TP 落地后只起飞不爬升，请填写起飞爬升秒数（默认航线为 7 秒）。`
          : `航点 ${index + 1} 是陆行结束点，下一段要飞行，但升降为 ${point.altitude_seconds} 秒：请填写起飞后的爬升秒数。`,
    })
  }
  return warnings
}
