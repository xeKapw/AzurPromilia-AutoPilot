import { useMemo } from 'react'
import { useQuery } from '@tanstack/react-query'
import { api } from './api'
import { currentEggThiefStatus, eggThiefDefaultSelected, eggThiefSelectable, eggThiefTime, indexEggThiefResults } from './egg-thief'
import { useEggThiefUi } from '@/stores/eggThief'
import { useRefreshCycle } from './useRefreshCycle'

export const eggThiefStatusKey = (mid: string, cycle: number) => ['egg-thief-status', mid, cycle] as const
export const eggThiefResultsKey = (mid: string, cycle: number) => ['egg-thief-results', mid, cycle] as const
export const eggThiefHistoryKey = (mid: string, cycle: number) => ['egg-thief-history', mid, cycle] as const

export function useEggThiefHistory(mid: string, enabled = true) {
  const cycle = useRefreshCycle()
  const read = enabled && (mid === 'sprout_valley' || mid === 'felis')
  const query = useQuery({
    queryKey: eggThiefHistoryKey(mid, cycle),
    queryFn: async ({ signal }) => api.eggThiefHistory(mid, signal),
    enabled: read, retry: false, staleTime: 2_000,
    refetchInterval: read ? 4_000 : false, refetchIntervalInBackground: false,
  })
  return { ...query, cycle }
}

function currentCycle<T extends { map_id: string; cycle_start: number }>(data: T, mid: string, cycle: number): T {
  if (data.map_id !== mid || data.cycle_start !== cycle) throw new Error('当天记录已刷新，正在重新读取')
  return data
}

/** 所有蛋结果只用同一 (地图, 刷新周期) 缓存，按可见地图/发现卡/偷蛋页需求读取。 */
export function useEggThiefResults(mid: string, enabled = true) {
  const cycle = useRefreshCycle()
  const read = enabled && (mid === 'sprout_valley' || mid === 'felis')
  const query = useQuery({
    queryKey: eggThiefResultsKey(mid, cycle),
    queryFn: async ({ signal }) => currentCycle(await api.eggThiefResults(mid, signal), mid, cycle),
    enabled: read, retry: false, staleTime: 1_500,
    refetchInterval: read ? 2_000 : false, refetchIntervalInBackground: false,
  })
  const data = query.data?.map_id === mid && query.data.cycle_start === cycle ? query.data : undefined
  const index = useMemo(() => indexEggThiefResults(data?.items), [data])
  return { ...query, data, index, cycle }
}

export function useEggThiefStatus(mid: string, enabled = true) {
  const cycle = useRefreshCycle()
  const read = enabled && (mid === 'sprout_valley' || mid === 'felis')
  const query = useQuery({
    queryKey: eggThiefStatusKey(mid, cycle),
    queryFn: async ({ signal }) => {
      const data = currentEggThiefStatus(mid, cycle, await api.eggThiefStatus(mid, signal))
      if (!data) throw new Error('当天任务状态已刷新，正在重新读取')
      return data
    },
    enabled: read, retry: false, staleTime: 1_500,
    refetchInterval: read ? 2_000 : false, refetchIntervalInBackground: false,
  })
  return { ...query, data: currentEggThiefStatus(mid, cycle, query.data) }
}

export function useEggThiefCandidates(mid: string, includeSuspected: boolean, enabled = true) {
  const cycle = useRefreshCycle()
  const read = enabled && (mid === 'sprout_valley' || mid === 'felis')
  const query = useQuery({
    queryKey: ['egg-thief-candidates', mid, cycle, includeSuspected],
    queryFn: async ({ signal }) => currentCycle(await api.eggThiefCandidates(mid, includeSuspected, signal), mid, cycle),
    enabled: read, retry: false, staleTime: 1_500,
    refetchInterval: read ? 2_000 : false, refetchIntervalInBackground: false,
  })
  const data = query.data?.map_id === mid && query.data.cycle_start === cycle ? query.data : undefined
  return { ...query, data }
}

/** 面板勾选与地图高亮使用同一候选/结果合并和选择规则。 */
export function useEggThiefSelection(mid: string, enabled = true) {
  const ui = useEggThiefUi()
  const cycle = useRefreshCycle()
  const scopeReady = ui.mapId === mid && ui.cycle === cycle
  const candidates = useEggThiefCandidates(mid, scopeReady && ui.includeSuspected, enabled)
  const results = useEggThiefResults(mid, enabled)
  const items = useMemo(() => {
    const byTarget = new Map(results.data?.items.map(result => [result.target_id, result]))
    return (candidates.data?.items ?? []).map(item => {
      const result = byTarget.get(item.target_id) ?? (item.site_id ? results.index.bySite.get(item.site_id) : undefined)
      return result && (!item.result || eggThiefTime(result.updated_at) >= eggThiefTime(item.result.updated_at)) ? { ...item, result } : item
    })
  }, [candidates.data, results.data, results.index])
  const selected = useMemo(() => enabled && scopeReady ? items.filter(item => eggThiefSelectable(item, ui.includeSuspected) &&
    (ui.choices[item.target_id] ?? eggThiefDefaultSelected(item))) : [], [enabled, scopeReady, items, ui.includeSuspected, ui.choices])
  return { candidates, results, items, selected }
}
