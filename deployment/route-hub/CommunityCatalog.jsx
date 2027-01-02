import React, { useEffect, useState } from 'react'
import { Heart, Puzzle, Download } from 'lucide-react'

const labels = COMMUNITY_LABELS

// Switching accounts, filters or tabs invalidates outstanding reads.
export function usePluginPage(api, path, revision) {
  const [result, set] = useState()
  const [attempt, retry] = useState(0)
  useEffect(() => {
    let active = true
    const timer = setTimeout(() => {
      api(path).then(data => {
        if (active) set({ path, revision, attempt, data })
      }).catch(error => {
        if (active) set({ path, revision, attempt, error: error.message })
      })
    }, path.includes('&q=') ? 180 : 0)
    return () => { active = false; clearTimeout(timer) }
  }, [api, path, revision, attempt])
  const ready = result?.path === path && result.revision === revision && result.attempt === attempt
  const placeholder = !ready ? <div className="empty">{labels['hub.pluginLoading']}</div> :
    result.error && <div className="empty" role="alert">{result.error}
      <button className="button" onClick={() => retry(n => n + 1)}>{labels['hub.pluginRefresh']}</button>
    </div>
  return { data: ready && result.data, placeholder, refresh: () => retry(n => n + 1) }
}

export default function CommunityCatalog({ api, host, nativeCatalog, pluginHost, saved, q, user, run, busy, toast, login, clear, browse, revision }) {
  const path = '/plugins/browse' + (pluginHost ? '?host=' + encodeURIComponent(pluginHost) : '')
  const { data, placeholder, refresh } = usePluginPage(api, path, revision)
  if (placeholder) return placeholder
  const term = q.trim().toLowerCase()
  const items = data.items.filter(item => (!saved || item.saved) &&
    [item.title, item.id, item.author, item.ownerName, item.description, item.version].join(' ').toLowerCase().includes(term))
  function favorite(item) {
    if (!user) return login()
    run(async () => {
      const result = await api('/plugins/favorite/' + encodeURIComponent(item.id) + '?active=' + !item.saved, 'PUT', {})
      toast(labels[result.saved ? 'hub.pluginSaved' : 'hub.pluginUnsaved'])
      refresh()
    })
  }
  if (!items.length) return <div className="empty">
    <Puzzle size={38} />
    <h2>{labels[term ? 'hub.pluginNoMatch' : saved ? 'hub.pluginNoSaved' : 'hub.pluginNone']}</h2>
    {term ? <button className="link" onClick={clear}>{labels['hub.pluginClear']}</button> :
      saved && <button className="link" onClick={browse}>{labels['hub.pluginBrowse']}</button>}
  </div>
  return <section className="panel adminbox plugin-catalog">
    {items.map(item => <article key={item.id} className="catalog-item">
      <div className="catalog-mark"><Puzzle size={24}/></div>
      <div className="grow">
        <div className="line"><strong>{item.title}</strong><span className="rec">v{item.version}</span></div>
        <p>{item.description}</p>
        <small>{labels['hub.pluginOwner']} {item.ownerName || item.author}
          {item.ownerName && item.author !== item.ownerName && <> · {labels['hub.pluginAuthor']} {item.author}</>}
          {' · '}{item.id} · {labels['hub.pluginMinHost']} {item.minHost}</small>
      </div>
      <div className="line catalog-actions">
        <button className={'icon-button heart ' + (item.saved ? 'saved' : '')} disabled={busy}
          aria-pressed={item.saved} title={labels[item.saved ? 'hub.pluginUnsave' : 'hub.pluginSave']}
          onClick={() => favorite(item)}><Heart size={17} fill={item.saved ? 'currentColor' : 'none'}/></button>
        {!host ? <a className="button compact primary" href={'/api/next/plugins/download/' + item.digest}
          download={item.id + '-' + item.version + '.zip'}><Download size={15}/>{labels['hub.pluginZipDownload']}</a> :
          nativeCatalog && !item.requiresUpdate ? <button className="button compact primary" disabled={busy}
            onClick={() => host.postMessage({ type: 'plugins', digest: item.digest })}>
            <Download size={15}/>{labels['hub.pluginInstall']}</button> : <small>{labels['hub.pluginOldClient']}</small>}
      </div>
    </article>)}
  </section>
}
