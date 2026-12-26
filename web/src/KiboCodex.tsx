import { t } from './text'
import { useEffect, useMemo, useState } from 'react'
import { CheckCircle2, Circle, Play, RefreshCw, Search, Sparkles, Square, Swords } from 'lucide-react'
import { desktop, request, useActive } from './bridge'
import type { CodexEntry, CodexState } from './model'
import { Dialog, report } from './ui'

type FilterMode = 'all' | 'unreached' | 'reached' | 'needStarBond' | 'normal' | 'variant' | 'unowned'

const FILTER_LABELS: Record<FilterMode, string> = {
  all: t('codex.all'),
  unreached: t('codex.unreachedFilter'),
  reached: t('codex.reachedFilter'),
  needStarBond: t('codex.needStar'),
  normal: t('codex.normal'),
  variant: t('codex.variant'),
  unowned: t('codex.unowned'),
}

let noticeDismissed = false

export default function KiboCodex() {
  const [showNotice, setShowNotice] = useState(!noticeDismissed)
  function dismissNotice() {
    noticeDismissed = true
    setShowNotice(false)
  }
  const [state, setState] = useState<CodexState>({ entries: [], scanning: false, farming: false, logs: [] })
  const active = useActive()
  const [query, setQuery] = useState('')
  const [filter, setFilter] = useState<FilterMode>('all')
  const [busy, setBusy] = useState(false)
  const [editing, setEditing] = useState<{ entry: CodexEntry; skill: string; star: string } | null>(null)

  async function refresh() {
    try {
      const res = await request('codexList')
      if (res) setState(res)
    } catch (err) {
      report(err)
    }
  }

  useEffect(() => {
    void refresh()
  }, [])

  useEffect(() => {
    if (!state.scanning && !state.farming) return
    const timer = window.setInterval(() => {
      void refresh()
    }, 800)
    return () => window.clearInterval(timer)
  }, [state.scanning, state.farming])

  async function toggleScan() {
    setBusy(true)
    try {
      const res = await request(state.scanning ? 'codexScanStop' : 'codexScanStart')
      if (res) setState(res)
    } catch (err) {
      report(err)
    } finally {
      setBusy(false)
    }
  }

  async function toggleFarm() {
    setBusy(true)
    try {
      const res = await request(state.farming ? 'codexFarmStop' : 'codexFarmStart')
      if (res) setState(res)
    } catch (err) {
      report(err)
    } finally {
      setBusy(false)
    }
  }

  async function saveEntry(entry: CodexEntry, rawSkill: string, rawStar: string) {
    const skillCount = Math.max(0, Math.min(entry.skillGoal || 50, Number.parseInt(rawSkill, 10) || 0))
    const starBondRemaining = Math.max(0, Math.min(5, Number.parseInt(rawStar, 10) || 0))
    try {
      const res = await request('codexSetSkill', { id: entry.id, skillCount, owned: true, starBondRemaining })
      if (res) setState(res)
      setEditing(null)
    } catch (err) {
      report(err)
    }
  }

  const stats = useMemo(() => {
    const total = state.entries.length
    const reached = state.entries.filter(e => e.reached).length
    const needStar = state.entries.filter(e => e.needsStarBond).length
    const variants = state.entries.filter(e => e.isVariant).length
    return { total, reached, unreached: total - reached, needStar, variants }
  }, [state.entries])

  const filtered = useMemo(() => {
    const kw = query.trim().toLowerCase()
    return state.entries.filter(e => {
      if (filter === 'reached' && !e.reached) return false
      if (filter === 'unreached' && e.reached) return false
      if (filter === 'needStarBond' && !e.needsStarBond) return false
      if (filter === 'normal' && e.isVariant) return false
      if (filter === 'variant' && !e.isVariant) return false
      if (filter === 'unowned' && e.owned) return false
      if (kw && !e.id.toLowerCase().includes(kw) && !e.name.toLowerCase().includes(kw) && !e.element.toLowerCase().includes(kw))
        return false
      return true
    })
  }, [state.entries, query, filter])

  return (
    <div className="page page-scroll" style={{ padding: '16px', display: 'flex', flexDirection: 'column', gap: '12px' }}>
      {showNotice && <Dialog title={t('nav.codex')} close={dismissNotice}
        footer={<button className="button primary" onClick={dismissNotice}>{t('dialog.acknowledge')}</button>}>
        <p style={{ fontSize: '1.1em', fontWeight: 600 }}>{t('codex.startNotice')}</p>
      </Dialog>}
      <section className="panel" style={{ padding: '12px 14px', display: 'flex', flexWrap: 'wrap', gap: '10px', alignItems: 'center' }}>
        <div style={{ display: 'flex', alignItems: 'center', gap: '6px', flex: '1 1 200px' }}>
          <Search size={15} style={{ opacity: 0.7 }} />
          <input
            type="text"
            value={query}
            onChange={e => setQuery(e.target.value)}
            placeholder={t('codex.search')}
            style={{ flex: 1, minWidth: 160, padding: '6px 10px', borderRadius: 6, border: '1px solid var(--border, #444)', background: 'transparent', color: 'inherit' }}
          />
        </div>

        <div style={{ display: 'flex', gap: '6px', flexWrap: 'wrap' }}>
          {(Object.keys(FILTER_LABELS) as FilterMode[]).map(key => (
            <button
              key={key}
              className={'button compact' + (filter === key ? ' primary' : '')}
              onClick={() => setFilter(key)}
            >
              {FILTER_LABELS[key]}
              {key === 'needStarBond' ? ` (${stats.needStar})` : ''}
            </button>
          ))}
        </div>

        <div style={{ display: 'flex', gap: '8px', alignItems: 'center', marginLeft: 'auto' }}>
          <small style={{ opacity: 0.85 }}>
            {t('codex.reached')} <b>{stats.reached}</b> · {t('codex.unreached')} <b>{stats.unreached}</b> · {t('codex.needStar')} <b>{stats.needStar}</b> / {stats.total}
          </small>
          <button className="button compact" onClick={() => void refresh()} disabled={busy} title={t('codex.refresh')}>
            <RefreshCw size={14} />
          </button>
          <button
            className={'button compact ' + (state.scanning ? 'stop' : 'primary')}
            disabled={!desktop || busy || (active && !state.scanning) || state.farming}
            onClick={() => void toggleScan()}
          >
            {state.scanning ? <><Square size={13} fill="currentColor" /> {t('codex.stopScan')}</> : <><Play size={13} fill="currentColor" /> {t('codex.scan')}</>}
          </button>
          <button
            className={'button compact ' + (state.farming ? 'stop' : 'primary')}
            disabled={!desktop || busy || (active && !state.farming) || state.scanning}
            onClick={() => void toggleFarm()}
          >
            {state.farming ? <><Square size={13} fill="currentColor" /> {t('codex.stopFarm')}</> : <><Swords size={13} /> {t('codex.farm')}</>}
          </button>
        </div>
      </section>

      {state.logs.length > 0 && (
        <section className="panel" style={{ padding: '10px 12px', maxHeight: 150, overflowY: 'auto', fontFamily: 'monospace', fontSize: 12, lineHeight: 1.5 }}>
          {state.logs.slice(-30).map((line, i) => (
            <div key={i}>{line}</div>
          ))}
        </section>
      )}

      <div style={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fill, minmax(176px, 1fr))', gap: '10px' }}>
        {filtered.map(entry => {
          const pct = Math.min(100, Math.round((entry.skillCount / (entry.skillGoal || 50)) * 100))
          const isEditing = editing?.entry.id === entry.id
          return (
            <div
              key={entry.id}
              className="panel"
              style={{
                padding: '10px',
                display: 'flex',
                flexDirection: 'column',
                gap: '6px',
                opacity: entry.owned || entry.skillCount > 0 ? 1 : 0.78,
                border: entry.reached && !entry.needsStarBond ? '1px solid var(--ok, #34a853)' : undefined,
              }}
            >
              <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', fontSize: 12 }}>
                <span style={{ fontWeight: 700, opacity: 0.85 }}>{entry.id}</span>
                <span style={{ display: 'inline-flex', alignItems: 'center', gap: 3, color: entry.reached ? 'var(--ok, #34a853)' : 'var(--muted, #888)' }}>
                  {entry.reached ? <CheckCircle2 size={13} /> : <Circle size={12} />}
                  {entry.reached ? t('codex.reached') : entry.owned ? t('codex.unreached') : t('codex.unowned')}
                </span>
              </div>

              <div style={{ display: 'flex', justifyContent: 'center', alignItems: 'center', height: 88 }}>
                {entry.image ? (
                  <img
                    src={`https://atlas.next.invalid/codex/${encodeURIComponent(entry.image)}`}
                    alt={entry.name}
                    loading="lazy"
                    style={{ width: 82, height: 82, objectFit: 'contain' }}
                  />
                ) : (
                  <small style={{ opacity: 0.5 }}>{t('codex.missing')}</small>
                )}
              </div>

              <div style={{ textAlign: 'center', fontWeight: 600, fontSize: 13 }}>
                {entry.name}
                {entry.isVariant && <span style={{ marginLeft: 4, fontSize: 11, opacity: 0.75 }}>{t('codex.variantBadge')}</span>}
              </div>

              <div style={{ fontSize: 11, opacity: 0.7, textAlign: 'center' }}>
                {[entry.element, entry.stage].filter(Boolean).join(' · ') || '—'}
              </div>

              <div
                style={{
                  fontSize: 11,
                  textAlign: 'center',
                  padding: '2px 6px',
                  borderRadius: 999,
                  display: 'inline-flex',
                  alignItems: 'center',
                  justifyContent: 'center',
                  gap: 4,
                  background: entry.needsStarBond ? 'rgba(235, 160, 45, 0.18)' : 'rgba(52, 168, 83, 0.16)',
                  color: entry.needsStarBond ? '#d98218' : 'var(--ok, #34a853)',
                  fontWeight: 600,
                }}
              >
                <Sparkles size={11} />
                {entry.needsStarBond ? `${t('codex.needStar')} ${entry.starBondRemaining} ${t('codex.times')}` : t('codex.starDone')}
              </div>

              <div style={{ height: 6, borderRadius: 3, background: 'rgba(128,128,128,0.2)', overflow: 'hidden' }}>
                <div style={{ width: `${pct}%`, height: '100%', background: entry.reached ? 'var(--ok, #34a853)' : 'var(--accent, #4e8df5)' }} />
              </div>

              {isEditing ? (
                <div style={{ display: 'flex', flexDirection: 'column', gap: 4 }}>
                  <div style={{ display: 'flex', gap: 4, alignItems: 'center', fontSize: 11 }}>
                    <span>{t('codex.skill')}</span>
                    <input
                      type="number"
                      min={0}
                      max={entry.skillGoal || 50}
                      value={editing.skill}
                      onChange={e => setEditing({ ...editing, skill: e.target.value })}
                      style={{ width: 46, padding: '2px 4px', fontSize: 12 }}
                      autoFocus
                    />
                    <span>{t('codex.remaining')}</span>
                    <input
                      type="number"
                      min={0}
                      max={5}
                      value={editing.star}
                      onChange={e => setEditing({ ...editing, star: e.target.value })}
                      onKeyDown={e => { if (e.key === 'Enter') void saveEntry(entry, editing.skill, editing.star) }}
                      style={{ width: 38, padding: '2px 4px', fontSize: 12 }}
                    />
                  </div>
                  <div style={{ display: 'flex', gap: 4 }}>
                    <button className="button compact primary" disabled={busy || state.scanning || state.farming} style={{ flex: 1 }} onClick={() => void saveEntry(entry, editing.skill, editing.star)}>{t('codex.save')}</button>
                    <button className="button compact" onClick={() => setEditing(null)}>{t('codex.cancel')}</button>
                  </div>
                </div>
              ) : (
                <button
                  className="button compact"
                  style={{ width: '100%', justifyContent: 'center', fontSize: 12 }}
                  onClick={() => setEditing({ entry, skill: String(entry.skillCount), star: String(entry.starBondRemaining) })}
                  disabled={busy || state.scanning || state.farming} title={t('codex.edit')}
                >
                  {t('codex.activeSkill')} {entry.skillCount}/{entry.skillGoal || 50}
                </button>
              )}
            </div>
          )
        })}
      </div>
    </div>
  )
}
