import { useEffect, useMemo, useState } from 'react'
import { useRouteList } from './useRouteList'
import { desktop, request, useActive, useDiscoveryRevision, useRetentionRevision, useRunId, useRunningPlugin } from '../bridge'
import type { Discovery, Home, Job, PageResult } from '../model'
import { patrolDisplay } from './discoveryFilters'
import { report } from '../ui'
import { message } from '../text'
import { scanStart } from './patrolTime'

// 数据库按时间倒序返回。当日记录多于一页时继续读取，跨页期间新增项不能重复出现。
async function readPages<T extends Discovery>(read: (page: number) => Promise<PageResult<T>>, day: number, alive: () => boolean) {
  const items = new Map<number, T>()
  for (let page = 1; alive(); page++) {
    const chunk = await read(page)
    for (const item of chunk.items) {
      if (Date.parse(item.time) >= day) items.set(item.id, item)
    }
    if (!chunk.items.length || page * 100 >= chunk.total || Date.parse(chunk.items.at(-1)!.time) < day) break
  }
  return [...items.values()]
}

export type Result = 'pending' | 'success' | 'failure'
export function useToday(visible: boolean, markRevision: number, allDates: boolean, japanese: boolean) {
  const active = useActive()
  const retentionRevision = useRetentionRevision()
  const discoveryRevision = useDiscoveryRevision()
  const runId = useRunId()
  const patrolRun = useRunningPlugin() === 'patrol' ? runId : 0
  const [records, setRecords] = useState<{ japanese: boolean; day: number; results: Map<string, Result>; marks: Discovery[]; archive?: Discovery[] }>({
    japanese, day: scanStart(), results: new Map(), marks: [],
  })
  const [ready, setReady] = useState(false)
  const [error, setError] = useState('')
  const [version, refresh] = useState(0)
  useEffect(() => {
    if (!desktop || !visible) return
    let timer: ReturnType<typeof setTimeout>
    let live = true, first = true
    const alive = () => live
    async function update() {
      const day = scanStart()
      setRecords(old => old.day === day ? old : { ...old, day, marks: [] })
      try {
        const [results, marks] = await Promise.all([
          request('patrolResults'),
          readPages(page => request('discoveries', { page, size: 100 }), allDates ? 0 : day, alive),
        ])
        if (!live) return
        const cutoff = scanStart()
        setRecords({
          japanese, day: cutoff,
          results: new Map<string, Result>(Object.entries(results).map(([id, ok]) => [id, ok ? 'success' : 'failure'])),
          marks: allDates || cutoff !== day ? marks.filter(mark => Date.parse(mark.time) >= cutoff) : marks,
          archive: allDates ? marks : undefined,
        })
        setError('')
        setReady(true)
      } catch (error) {
        if (!live) return
        if (first) report(error)
        setError(message(error))
        setReady(false)
      }
      // 结束状态有时会先于最后一笔数据库写入，短间隔补读一次。
      const nextReset = day + 86400000
      timer = setTimeout(update, Math.min(nextReset - Date.now() + 50, active ? 4000 : first && runId ? 750 : 60000))
      first = false
    }
    void update()
    return () => { live = false; clearTimeout(timer) }
  }, [active, visible, runId, markRevision, retentionRevision, discoveryRevision, version, allDates, japanese])
  const current = records.japanese === japanese
  const marks = useMemo(() => patrolDisplay(records.marks, patrolRun), [records.marks, patrolRun])
  const archive = useMemo(() => records.archive && patrolDisplay(records.archive, patrolRun), [records.archive, patrolRun])
  return { ...records, marks, archive, results: current ? records.results : new Map<string, Result>(),
    ready: current && ready, error, refresh: () => refresh(n => n + 1) }
}

export function usePatrol(home?: Home) {
  const list = useRouteList(home, 'patrol')
  const [previewId, preview] = useState('')
  const [rounds, setRounds] = useState(1)
  const [resume, setResume] = useState(false)
  const [query, search] = useState('')
  function jobs(selection = list.checked): Job[] {
    return selection.map(route => ({ routeId: route.id, plugin: 'patrol', rounds, resume, category: 'daily' }))
  }
  function clear() {
    list.clear(previewId)
    preview('')
  }
  return { ...list, previewId, preview, jobs, clear, canClear: list.hasSelection || !!previewId,
    rounds, setRounds, resume, setResume, query, search }
}
export type Patrol = ReturnType<typeof usePatrol>
export type Today = ReturnType<typeof useToday>
