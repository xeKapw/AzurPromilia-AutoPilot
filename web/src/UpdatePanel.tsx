import { useEffect, useRef, useState } from 'react'
import { request, useActive } from './bridge'
import { t } from './text'
import { Caption, Dialog, Fact, Field, report, useAction } from './ui'
import { useWorkspace } from './workspace'
import type { UpdateProxy } from './model'

const mirrorKey = 'apap.update.mirror'

function proxyPort(text: string) {
  const digits = /^(?:127\.0\.0\.1:)?(\d{1,5})$/.exec(text.trim())?.[1]
  return digits && +digits > 0 && +digits <= 65535 ? +digits : 0
}

function validMirror(value: string) {
  try {
    const url = new URL(value)
    return /^https:\/\//i.test(value) && !/[?#@\\\s]/.test(value) && !value.slice(8).includes('://') &&
      url.hostname.includes('.') && !/^\d+(\.\d+){3}$/.test(url.hostname) && url.hostname !== 'github.com' &&
      !url.pathname.toLowerCase().includes('/releases/download/')
  } catch { return false }
}

export function UpdatePanel() {
  const { home, settingsEdits, savingSettings, updateStatus: status, setUpdateStatus: setStatus } = useWorkspace()
  const active = useActive()
  const { busy, run } = useAction()
  const [confirm, setConfirm] = useState(false)
  const [mode, setMode] = useState('auto')
  const [mirror, setMirror] = useState('')
  const [address, setAddress] = useState<string>()
  const [pendingProxy, setPendingProxy] = useState<UpdateProxy>()
  const saving = useRef<Promise<boolean>>(Promise.resolve(true))
  const [testing, setTesting] = useState(false)
  const [result, setResult] = useState<{ text: string; failed: boolean }>()
  const [custom, setCustom] = useState(() => {
    try { return localStorage.getItem(mirrorKey) ?? '' } catch { return '' }
  })
  const state = status?.state
  const locked = !status || busy || state === 'checking' || state === 'downloading' || state === 'installing'
  const release = status?.release
  const version = release?.preview ? `${release.tag} (${t('update.preview')})` : release?.version
  const mirrors = status?.sources?.filter(host => host !== 'github.com' && host !== 'cnb.cool') ?? []
  const source = mode === 'custom' ? custom.trim() : mode === 'builtin' ? mirror || mirrors[0] : mode
  const invalid = mode === 'custom' && !validMirror(custom.trim())
  const blocked = active || !!settingsEdits || savingSettings
  const proxy = pendingProxy ?? status?.proxy ?? { mode: 'system', port: 7890 }
  const local = proxy.mode === 'http' || proxy.mode === 'socks5'
  const endpoint = address ?? `127.0.0.1:${proxy.port}`
  const unknownMode = !['system', 'direct', 'http', 'socks5'].includes(proxy.mode)
  const badProxy = local && !proxyPort(endpoint) || unknownMode

  function saveProxy(next: UpdateProxy) {
    setAddress(undefined)
    if (next.mode === proxy.mode && next.port === proxy.port) return
    setPendingProxy(next)
    saving.current = saving.current.then(async () => {
      try { setStatus(await request('setUpdateProxy', next)); return true }
      catch (error) { report(error); return false }
      finally { setPendingProxy(current => current === next ? undefined : current) }
    })
  }

  async function saved() {
    const pending = saving.current
    const ok = await pending
    if (pending === saving.current) saving.current = Promise.resolve(true)
    return ok
  }

  const probeId = useRef(0)
  useEffect(() => { probeId.current++; setResult(undefined) }, [source, release?.tag, proxy.mode, endpoint])

  function testSource() {
    void run(async () => {
      if (!await saved()) return
      setTesting(true)
      setResult(undefined)
      try {
        const id = ++probeId.current
        const probe = await request('testUpdateSource', { source })
        if (id !== probeId.current) return
        setResult(probe.available ? { failed: false, text: t('update.testOk', {
          n: probe.available, total: probe.total, host: probe.host ?? '', ms: probe.latencyMs ?? 0,
        }) } : { failed: true, text: t(probe.error ?? 'update.testFailed') })
      } finally { setTesting(false) }
    })
  }

  function start(command: 'checkUpdate' | 'downloadUpdate') {
    if (!status) return
    void run(async () => {
      if (!await saved()) return
      setStatus({ ...status, proxy, bytes: 0, state: command === 'checkUpdate' ? 'checking' : 'downloading' })
      try { setStatus(command === 'checkUpdate' ? await request(command, {}) : await request(command, { source })) }
      catch (error) { setStatus(await request('updateStatus').catch(() => status)); throw error }
    })
  }

  return <section id="software-update" className="panel panel-section stack">
    <Caption side={<button className="link" onClick={() => void request('openReleases').catch(report)}>
      {t('update.page')}
    </button>}>{t('update.title')}</Caption>
    <div className="two">
      <Fact label={t('home.version')}>{home?.releaseTag ?? home?.version}</Fact>
      {release && <Fact label={t('update.latest')}>{version} · {release.published && `${release.published.slice(0, 10)} · `}{t('update.size', { size: (release.size / 1048576).toFixed(1) })}</Fact>}
    </div>
    <div className="update-options">
      <label className="check"><input type="checkbox" checked={status?.autoCheck ?? true} disabled={locked}
        onChange={event => {
          const enabled = event.target.checked
          void run(async () => setStatus(await request('setAutoCheck', { enabled })))
        }} />{t('update.autoCheck')}</label>
      <label className="check"><input type="checkbox" checked={status?.allowPreview ?? false} disabled={locked}
        onChange={event => {
          const enabled = event.target.checked
          void run(async () => setStatus(await request('setPreviewUpdates', { enabled })))
        }} />{t('update.allowPreview')}</label>
      {status?.allowPreview && <small>{t('update.previewHelp')}</small>}
    </div>
    {state === 'current' && <small>{t(status?.allowPreview ? 'update.currentAll' : 'update.current')}</small>}
    {release?.notes && <div className="update-notes">{release.notes}</div>}
    {state !== 'ready' && state !== 'installing' && <div className="update-lines">
      <Field label={t('update.proxy')}>
        <select value={proxy.mode} disabled={locked} onChange={event => {
          saveProxy({ mode: event.target.value as UpdateProxy['mode'], port: proxyPort(endpoint) || proxyPort(String(proxy.port)) || 7890 })
        }}>
          {unknownMode && <option disabled value={proxy.mode}>{t('update.invalidProxy')}</option>}
          {['system', 'direct', 'http', 'socks5'].map(key => <option key={key} value={key}>{t('update.proxy.' + key)}</option>)}
        </select>
      </Field>
      <Field label={t('update.proxyAddress')}>
        <input type="text" spellCheck={false} disabled={locked || !local} value={endpoint}
          aria-invalid={badProxy} placeholder="127.0.0.1:7890" onChange={event => setAddress(event.target.value)}
          onKeyDown={event => { if (event.key === 'Enter') event.currentTarget.blur() }}
          onBlur={() => { if (!badProxy) saveProxy({ mode: proxy.mode, port: proxyPort(endpoint) }) }} />
      </Field>
      <Field label={t('update.line')}>
        <select value={mode} onChange={event => setMode(event.target.value)} disabled={!status?.sources || locked}>
          <option value="auto">{t('update.auto')}</option>
          <option value="cnb.cool">{t('update.cnb')}</option>
          <option value="github.com">{t('update.official')}</option>
          <option value="builtin">{t('update.builtin')}</option>
          <option value="custom">{t('update.custom')}</option>
        </select>
      </Field>
      {mode === 'builtin' ? <Field label={t('update.builtinHost')}>
        <select value={source} disabled={locked} onChange={event => setMirror(event.target.value)}>
          {mirrors.map(host => <option value={host} key={host}>{host}</option>)}
        </select>
      </Field> : <Field label={t('update.customHost')}>
        <input type="url" maxLength={512} spellCheck={false} disabled={locked || mode !== 'custom'}
          value={mode === 'custom' ? custom : ''} placeholder={t(mode === 'custom' ? 'update.example' : 'update.enableCustom')}
          aria-invalid={invalid && !!custom} onChange={event => setCustom(event.target.value)} onBlur={() => {
            try {
              if (!custom.trim()) localStorage.removeItem(mirrorKey)
              else if (!invalid) localStorage.setItem(mirrorKey, custom.trim())
            } catch { /* The address still works for this session. */ }
          }} />
      </Field>}
      <div className="update-test">
      <small role="status" className={badProxy || (invalid && custom) || result?.failed ? 'update-error' : result ? 'update-success' : ''}>
        {badProxy ? t('update.badProxy') : result?.text ?? t(mode === 'auto' ? local ? 'update.proxyHelp' : 'update.autoHelp' : mode !== 'custom' ? 'update.manualHelp' :
          invalid && custom ? 'update.badMirror' : 'update.customHelp')}
      </small>
      <button className="button" disabled={!status?.sources || locked || badProxy || invalid || !source} onClick={testSource}>
        {t(testing ? 'update.testing' : 'update.test')}
      </button>
      </div>
    </div>}
    {status?.state === 'downloading' && <small>{!status.source ? t('update.preparing') : <>
      {status.source} · {status.latencyMs == null ? t('update.connecting') : t('update.transfer', {
        ms: status.latencyMs, speed: ((status.bytesPerSecond ?? 0) / 1048576).toFixed(2),
      })}
      {!!status.switches && t('update.switches', { n: status.switches })}
    </>}</small>}
    <div className="h-stack">
      {status ? <button className="button" disabled={locked || badProxy}
        onClick={() => start('checkUpdate')}>{t(state === 'checking' ? 'update.checking' : 'update.check')}</button>
        : <button className="button" disabled={busy} onClick={() => void run(async () => {
          setStatus(await request('updateStatus'))
        })}>{t('common.retry')}</button>}
      {state === 'available' && <button className="button primary" disabled={busy || badProxy || invalid || !source} onClick={() => start('downloadUpdate')}>{t('update.download')}</button>}
      {state === 'downloading' && release && <>
        <progress className="fill" aria-label={t('update.download')} value={status.bytes} max={release.size} />
        <span>{Math.floor(100 * status.bytes / release.size)}%</span>
        <button className="button" onClick={() => void request('cancelUpdate').catch(report)}>{t('common.cancel')}</button>
      </>}
      {state === 'ready' && (home?.canInstallUpdate ? <>
        <button className="button primary" disabled={blocked || busy} onClick={() => setConfirm(true)}>{t('update.install')}</button>
        {settingsEdits && <small>{t('update.saveFirst')}</small>}
      </> : <small>{t('update.source')}</small>)}
    </div>
    {confirm && <Dialog title={t('update.install')} busy={busy} close={() => setConfirm(false)} footer={<>
      <button className="button" disabled={busy} onClick={() => setConfirm(false)}>{t('common.cancel')}</button>
      <button className="button primary" disabled={blocked || busy} onClick={() => run(async () => {
        try { await request('applyUpdate') } finally { setConfirm(false) }
      })}>{t(busy ? 'update.installing' : 'update.install')}</button>
    </>}><p>{t('update.confirm', { version: version ?? '' })}</p></Dialog>}
  </section>
}
