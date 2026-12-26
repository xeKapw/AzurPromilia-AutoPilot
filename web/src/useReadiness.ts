import { useEffect, useRef, useState } from 'react'
import { request } from './bridge'
import type { Commands, SessionCheck } from './model'
import { t } from './text'
import { notify, report } from './ui'

export function useReadiness(ready: boolean, dashboard: boolean, child: boolean, cloud: boolean) {
  const [session, setSession] = useState<SessionCheck | null>()
  const sessionRevision = useRef(0)
  function updateSession(result: SessionCheck) {
    sessionRevision.current++
    setSession(result)
  }
  const [revision, refresh] = useState(0)
  const [check, setCheck] = useState<Commands['readiness'][1] | null>()
  const [prompt, setPrompt] = useState<'required' | 'install'>()
  const [pending, setPending] = useState(false)
  const installing = pending || !!check?.ocr.installing
  const polling = dashboard || !!prompt || !!check?.ocr.installing
  function recheck() {
    setSession(undefined)
    setCheck(undefined)
    refresh(n => n + 1)
  }
  useEffect(() => {
    if (!ready) return
    let live = true, busy = false, checkSession = dashboard && !cloud, timer: ReturnType<typeof setTimeout>
    async function probe() {
      if (document.hidden || busy) return
      clearTimeout(timer)
      busy = true
      const current = sessionRevision.current
      let delay = 5000
      try {
        const next = await request('readiness')
        if (next.display == null && next.runtime && !next.ocr.installing) delay = 15000
        if (live) setCheck(old => JSON.stringify(old) === JSON.stringify(next) ? old : next)
      } catch { if (live) setCheck(null) }
      finally {
        if (live && checkSession && current === sessionRevision.current) {
          checkSession = child
          const result = await request('sessionCheck').catch(() => null)
          if (live && current === sessionRevision.current) setSession(result)
        }
        busy = false
        if (live && polling) timer = setTimeout(probe, delay)
      }
    }
    void probe()
    document.addEventListener('visibilitychange', probe)
    return () => {
      live = false
      clearTimeout(timer)
      document.removeEventListener('visibilitychange', probe)
    }
  }, [ready, cloud, polling, revision, child, dashboard])

  function handleStartError(error: unknown) {
    if (!(error instanceof Error) || error.message !== 'ocr.required') throw error
    recheck()
    setPrompt('required')
  }
  async function install() {
    if (!check || installing || check.ocr.windows) return
    setPending(true)
    setPrompt(undefined)
    try {
      const result = await request('installOcr', { locale: check.ocr.locale })
      if (result.restart) notify(t('ready.ocrRestart'))
      else if (result.available) notify(t('ready.ocrInstalled'))
      else report(new Error('ocr.installFailed'))
    } catch (error) { report(error) }
    finally { setPending(false); recheck() }
  }
  return { check, recheck, session, updateSession, prompt, setPrompt, installing, install, handleStartError }
}
