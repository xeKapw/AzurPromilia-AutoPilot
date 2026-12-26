import { CircleCheck, Cloud as CloudIcon, Download, Layers, Monitor, Package, RefreshCw, ScanText, ShieldCheck } from 'lucide-react'
import { request, useActive } from './bridge'
import type { Commands } from './model'
import { mapName, t } from './text'
import { Dialog, IconButton, report } from './ui'
import { useWorkspace } from './workspace'
import { SessionResources } from './Session'

function missingModel(ocr: Commands['readiness'][1]['ocr']) {
  return ocr.engine !== 'windows' && !ocr.model
}

export function OcrDialog() {
  const { resources, configure, savingSettings } = useWorkspace()
  const { prompt, setPrompt, check, installing, install, recheck } = resources
  if (!prompt) return null
  const close = () => setPrompt(undefined)
  const ocr = check?.ocr
  const required = prompt === 'required'
  return <Dialog title={t(required ? 'ready.ocrMissing' : 'ready.ocrInstall')} close={close} footer={<>
    <button className="button" onClick={close}>{t('common.cancel')}</button>
    {required && <button className="button" onClick={() => { close(); configure('general') }}>{t('ready.ocrSettings')}</button>}
    {check === null ? <button className="button primary" onClick={recheck}>{t('ready.recheck')}</button> :
      !ocr?.restart && <button className="button primary" disabled={!ocr || ocr.windows || installing || savingSettings}
        onClick={() => required ? setPrompt('install') : void install()}>
        {t(installing ? 'ready.ocrInstalling' : required ? 'ready.ocrFix' : 'ready.ocrConfirm')}</button>}
  </>}>
    {!ocr ? <p>{t(check === null ? 'ready.error' : 'ready.check')}</p> : <>
      {ocr.locale === 'zh-TW' && <p>{t('settings.twHelp')}</p>}
      {missingModel(ocr) && <p>{t('ready.ocrRepair')}</p>}
      {!ocr.windows && <p>{t(ocr.restart ? 'ready.ocrRestart' : required ? 'ready.ocrRequired' : 'ready.ocrConsent', { locale: ocr.locale })}</p>}
      {ocr.windows && !ocr.blocked && <p>{t('ready.ocrInstalled')}</p>}
    </>}
  </Dialog>
}

export function OcrLine() {
  const { resources, starting, savingSettings } = useWorkspace()
  const active = useActive()
  const { check, installing, setPrompt } = resources
  const ocr = check?.ocr
  const repair = ocr && missingModel(ocr)
  const needsWindows = ocr && ocr.locale !== 'ja-JP' && !ocr.windows
  const issue = ocr && (ocr.blocked || needsWindows || repair)
  return <div className="resource-line resource-ocr" data-issue={issue}>
    <ScanText size={15} />{t('ready.ocr')}
    {!ocr ? <small>{t(check === null ? 'ready.error' : 'ready.check')}</small> : ocr.restart ? null : installing || needsWindows ?
      <button disabled={installing || active || starting || savingSettings} onClick={() => setPrompt('install')}>
        <Download size={13} />{t(installing ? 'ready.ocrInstalling' : 'ready.ocrInstall')}</button> :
      !issue && <span className="resource-pass"><CircleCheck size={14} />{t('ready.pass')}</span>}
    {ocr && issue && <small>
      {ocr.restart ? t('ready.ocrRestart') : ocr.blocked ? t('ready.ocrMissing') : !ocr.windows && t('ready.ocrBackup')}
      {repair && <span>{t('ready.ocrRepair')}</span>}
    </small>}
  </div>
}

export default function Readiness() {
  const { home, cloud, cloudError, downloadingMap, downloadMissingMap, starting, switchingMap, resources } = useWorkspace()
  const active = useActive()
  const { check, recheck } = resources

  const missing = home?.atlases.filter(a => !a.hasImage) ?? []
  const cloudMode = cloud.savedEnabled || cloud.runtimeEnabled
  const unknown = t(check === null ? 'ready.error' : 'ready.check')
  const pass = <span className="resource-pass"><CircleCheck size={14} />{t('ready.pass')}</span>
  return <section className="resources" aria-label={t('ready.title')}>
    <header><ShieldCheck size={17} /><strong>{t('ready.title')}</strong>
      <IconButton icon={RefreshCw} label={t('ready.recheck')} disabled={check === undefined}
        onClick={recheck} />
    </header>
    <div className="resource-list">
    <OcrLine />
    <SessionResources />
    <div className="resource-line" data-issue={check?.runtime === false}>
      <Package size={15} />{t('ready.runtime')}
      {!check ? <small>{unknown}</small> : check.runtime ? pass :
        <button onClick={() => void request('downloadRuntime').catch(report)} title={t('ready.install')}>
          <Download size={13} />{t('ready.download')}</button>}
    </div>
    <div className="resource-line" data-issue={missing.length > 0}>
      <Layers size={15} />{t('ready.maps')}
      {!missing.length ? pass : <div className="resource-maps">{missing.map(a =>
        <button key={a.id} disabled={active || starting || switchingMap || !!downloadingMap}
          title={active ? t('settings.running') : t('ready.getMap', { name: mapName(a.id) })}
          onClick={() => void downloadMissingMap(a.id)}>
          <Download size={13} />{downloadingMap === a.id ? t('ready.loading') : mapName(a.id)}
        </button>)}</div>}
    </div>
    {cloudMode ? <div className="resource-line" data-issue={cloudError || cloud.state === 'error' || cloud.restartRequired}>
      <CloudIcon size={15} />{t('ready.cloud')}
      {!cloud.loaded ? <small>{t(cloudError ? 'cloud.statusError' : 'common.loading')}</small> : cloud.ready ? <span className="resource-pass">
        <CircleCheck size={14} />{t(cloud.labelKey)}</span> :
        <small role="status">{t(cloud.labelKey)}{cloud.detailKey && ` · ${t(cloud.detailKey)}`}</small>}
    </div> : <div className="resource-line" data-issue={check?.display === false}>
      <Monitor size={15} />{t('ready.game')}
      {!check ? <small>{unknown}</small> : check.display == null ? <small>{t('ready.wait')}</small> :
        check.display ? pass : <span className="resource-requirement">{t('ready.window')}</span>}
    </div>}
    </div>
  </section>
}
