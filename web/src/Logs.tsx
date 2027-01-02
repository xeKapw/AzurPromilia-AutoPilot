import { memo, useEffect, useState } from 'react'
import { Copy, RefreshCw } from 'lucide-react'
import { desktop, request } from './bridge'
import type { Commands, LogLine } from './model'
import { copySession } from './Session'
import { message, t, time } from './text'
import { Loading } from './ui'

function isDiagnostic(key: string) {
  return key === 'session.event' || key === 'session.stop.disconnect' || key.startsWith('device.capture') || key.startsWith('game.letterbox') || key.startsWith('diagnostics.blocked') || key === 'session.blocked' || key === 'session.blackTimeout' || key === 'session.unknownTimeout'
}

const moduleNames = new Map(Object.entries({
  session: 'logs.sessionModule', device: 'logs.device', diagnostics: 'logs.runtime', vision: 'logs.vision',
  nav: 'logs.navigation', home: 'logs.home', task: 'nav.jobs', workflow: 'nav.workflow', patrol: 'task.patrol',
  farm: 'task.farm', farmShiny: 'task.farm_shiny', mill: 'task.mill', hatch: 'task.hatch', egg: 'task.egg', dailyChests: 'nav.dailyChests',
  worldLevel: 'task.worldLevel', duel: 'task.duel',
  kiboRelease: 'task.kiboRelease',
}))

function moduleOf(line: LogLine) {
  return line.key.split('.')[0] || 'other'
}

function moduleName(id: string) {
  const label = moduleNames.get(id)
  return label ? t(label) : id === 'other' ? t('logs.other') : id
}

type Row = LogLine & { raw?: string }

function logText(line: Row) {
  if (line.raw !== undefined) return line.raw
  return [line.time, line.level && t('diagnostics.' + line.level), `[${line.key}]`, t(line.key), line.detail,
    line.level && t(line.hint ?? 'hint.check')].filter(Boolean).join(' ')
}

export const Logs = memo(function Logs({ sessionLines, lines = [], issues = [], history = false, busy, error }: {
  sessionLines?: Row[]; lines?: Row[]; issues?: LogLine[]; history?: boolean; busy?: boolean; error?: string
}) {
  const [sessions, setSessions] = useState(false)
  const [moduleId, setModuleId] = useState('')
  const [level, setLevel] = useState('')
  const [search, setSearch] = useState('')
  if (busy) return <Loading />
  if (error) return <div role="alert" className="muted-row">{error}</div>
  const query = search.trim().toLowerCase()
  const issuesOnly = level === 'issues' || level === 'error' || level === 'warning'
  const source = issuesOnly ? issues : sessions && sessionLines ? sessionLines : lines
  const modules = new Set([...source, ...issues].map(moduleOf))
  if (moduleId) modules.add(moduleId)
  const visible: Row[] = source.filter(line => (!moduleId || moduleOf(line) === moduleId) &&
    (!level || level === 'issues' || (line.level ?? 'info') === level) && (!sessions || isDiagnostic(line.key)) &&
    (!query || `${logText(line)} ${history ? t(line.key) : time(line.time)} ${moduleName(moduleOf(line))}`.toLowerCase().includes(query))).reverse()
  const occurrences = new Map<string, number>()
  return <section className="panel log-panel stack">
    <div className="panel-header stack compact-stack">
      <div className="toolbar log-filters">
        <select aria-label={t('logs.modules')} value={moduleId} onChange={e => setModuleId(e.target.value)}>
          <option value="">{t('logs.modules')}</option>
          {[...modules].sort().map(id => <option key={id} value={id}>{moduleName(id)}</option>)}
        </select>
        {!history && <select aria-label={t('logs.levels')} value={level} onChange={e => setLevel(e.target.value)}>
          <option value="">{t('logs.levels')}</option>
          <option value="issues">{t('diagnostics.filter', { n: issues.length })}</option>
          <option value="error">{t('diagnostics.error')}</option>
          <option value="warning">{t('diagnostics.warning')}</option>
          <option value="info">{t('logs.info')}</option>
        </select>}
        <input type="search" aria-label={t('logs.search')} placeholder={t('logs.search')} value={search} onChange={e => setSearch(e.target.value)} />
      </div>
      <div className="toolbar log-actions">
        <label><input type="checkbox" checked={sessions} onChange={e => setSessions(e.target.checked)} />{t('session.filter')}</label>
        <small>{t('logs.count', { n: visible.length })}</small>
        <button className="link" disabled={!visible.length} onClick={() => void copySession(visible.map(logText).join('\n'))}>
          <Copy size={14} />{t('logs.copy')}
        </button>
      </div>
    </div>
    <div className="panel-scroll" tabIndex={0}>
      {visible.length ? <ol className="log-list copy">
        {visible.map(line => {
          const id = `${line.time}-${line.key}`
          const count = (occurrences.get(id) ?? 0) + 1
          occurrences.set(id, count)
          return <li className={line.level && 'event-' + line.level} key={`${id}-${count}`}>
            {line.time && <time>{history ? line.time : time(line.time)}</time>}
            <div>
              {line.level && <b>{t('diagnostics.' + line.level)} · </b>}
              {line.key && (history ? `${t(line.key)} [${line.key}]` : t(line.key))}
              {isDiagnostic(line.key) && line.detail && <button className="link" onClick={() => void copySession(`${t(line.key)} ${line.detail}`)}>{t('session.copy')}</button>}
              {line.level && <small>{t(line.hint ?? 'hint.check')}</small>}
              {line.detail && <small>{line.detail}</small>}
              {!history && <details><summary>{t('diagnostics.details')}</summary><small>{line.key}</small></details>}
            </div>
          </li>
        })}
      </ol> : <div className="muted-row">{t(source.length ? 'logs.empty' : issuesOnly ? 'diagnostics.noRecent' : 'task.noEvents')}</div>}
    </div>
  </section>
})

function historyLine(raw: string): Row {
  const match = /^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d+) \[([^\]]+)\] ?(.*)$/.exec(raw)
  return { raw, time: match?.[1] ?? '', key: match?.[2] ?? '', detail: match?.[3] ?? raw }
}

function sessionLabel(id: string) {
  return id.replace(/^(\d{4})(\d\d)(\d\d)-(\d\d)(\d\d)(\d\d)-(\d+)-/, '$1-$2-$3 $4:$5:$6.$7 · ')
}

export function HistoryLogs() {
  const [cursor, setCursor] = useState({ session: '', pages: [0] })
  const [page, setPage] = useState<Commands['logHistory'][1]>()
  const [current, setCurrent] = useState('')
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(desktop)
  useEffect(() => {
    if (!desktop) return
    let active = true
    setBusy(true)
    setError('')
    request('logHistory', { session: cursor.session, before: cursor.pages[cursor.pages.length - 1] })
      .then(result => {
        if (!active) return
        if (!cursor.session) setCurrent(result.session)
        setPage(result)
      })
      .catch(reason => { if (active) setError(message(reason)) })
      .finally(() => { if (active) setBusy(false) })
    return () => { active = false }
  }, [cursor])
  const { session, pages } = cursor
  return <>
    <div className="toolbar log-history">
      <label>{t('logs.session')}
        <select disabled={busy || !desktop} value={session} onChange={e => setCursor({ session: e.target.value, pages: [0] })}>
          <option value="">{t('logs.current')}{current && ' · ' + sessionLabel(current)}</option>
          {page?.sessions.filter(id => id !== current).map(id => <option key={id} value={id}>{sessionLabel(id)}</option>)}
        </select>
      </label>
      <button className="button compact" disabled={!desktop || busy} onClick={() => setCursor({ session: error ? '' : session, pages: [0] })}>
        <RefreshCw size={14} />{t('logs.latest')}
      </button>
      <small>{t('logs.page', { n: pages.length })}</small>
      <button className="button compact" disabled={busy || pages.length === 1} onClick={() => setCursor({ session, pages: pages.slice(0, -1) })}>{t('logs.newer')}</button>
      <button className="button compact" disabled={busy || !!error || !page?.before}
        onClick={() => page && setCursor({ session, pages: [...pages, page.before] })}>{t('logs.older')}</button>
    </div>
    <Logs history busy={busy} error={error} lines={page?.lines.map(historyLine)} />
  </>
}
