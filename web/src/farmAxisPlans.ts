import type { FarmAxis } from './model'
import { farmAxis, farmPreferences, readFarmAxis, readFarmLoop, type FarmLoop } from './workflowPlan.ts'

export type AxisPlan = {
  name: string
  normal: FarmAxis
  boss?: FarmAxis
  separate: boolean
  preferRouteAxis: boolean
  shinyAxis: boolean
}
export type AxisPlans = { selected: number; plans: AxisPlan[] }
export type FarmSetup = { loop: FarmLoop; axes: AxisPlans }

export function newAxisPlan(name: string): AxisPlan {
  return { name, normal: farmAxis(), separate: false, preferRouteAxis: false, shinyAxis: false }
}

export function replaceAxisPlan(axes: AxisPlans, plan: AxisPlan): AxisPlans {
  return { ...axes, plans: axes.plans.map((item, i) => i === axes.selected ? plan : item) }
}

export function separateBoss(plan: AxisPlan, separate: boolean): AxisPlan {
  return { ...plan, separate, ...(separate && !plan.boss && { boss: structuredClone(plan.normal) }) }
}

// Keep inactive plans and the dormant Boss editor out of jobs and exported playlists.
export function withAxisPlans(loop: FarmLoop, axes: AxisPlans): FarmSetup {
  const plan = axes.plans[axes.selected]
  const { smart, axis, delay, rotation, bossAxis, preferRouteAxis, ...general } = loop.settings ?? {}
  const settings = { ...general, ...plan.normal, shinyAxis: plan.shinyAxis,
    ...(plan.preferRouteAxis && { preferRouteAxis: true }),
    ...(plan.separate && plan.boss && { bossAxis: plan.boss }) }
  return { loop: { ...loop, settings }, axes }
}

export function readFarmSetup(text: string | null, defaultName: string): FarmSetup {
  const loop = farmPreferences(readFarmLoop(text))
  let saved: AxisPlans | undefined
  try { saved = JSON.parse(text || 'null')?.axes } catch { /* Use the migrated page settings. */ }
  const plans: AxisPlan[] = []
  let selected = -1
  if (Array.isArray(saved?.plans)) {
    for (const [i, item] of saved.plans.entries()) {
      const name = typeof item?.name === 'string' ? item.name.trim() : ''
      const normal = readFarmAxis(item?.normal)
      if (!name || !normal || plans.some(p => p.name === name)) continue
      const boss = readFarmAxis(item.boss)
      if (i === saved.selected) selected = plans.length
      plans.push({ name, normal: farmAxis(normal), ...(boss && { boss: farmAxis(boss) }),
        separate: !!boss && item.separate === true,
        preferRouteAxis: item.preferRouteAxis === true, shinyAxis: item.shinyAxis === true })
    }
  }
  if (selected < 0) {
    const settings = loop.settings
    let name = defaultName
    for (let n = 2; plans.some(p => p.name === name); n++) name = defaultName + ' ' + n
    selected = plans.length
    plans.push({ name, normal: farmAxis(settings), ...(settings?.bossAxis && { boss: settings.bossAxis }),
      separate: !!settings?.bossAxis, preferRouteAxis: !!settings?.preferRouteAxis, shinyAxis: !!settings?.shinyAxis })
  }
  return withAxisPlans(loop, { selected, plans })
}
