import { chestReceipt, type ChestVisit } from './communityModel'
import { t } from './text'

export function ChestHistory({ history }: { history: ChestVisit[] }) {
  return <section className="sdk-history">
    {!history.length && <p>{t('board.noHistory')}</p>}
    {[...history].reverse().map(h => {
      const { yuni, essence, materials } = chestReceipt(h)
      return <article key={h.id + h.at}>
        <header><strong>#{h.id.split('-').at(-1)}</strong>
          <span className={h.status}>{t('board.' + h.status)}</span>
          {h.mimic && <small>{t('board.mimic')}</small>}
          <time dateTime={h.at}>{new Date(h.at).toLocaleTimeString('zh-CN', { hour12: false })}</time>
        </header>
        {h.status !== 'taken' && <small>{t('board.' + h.reason, undefined, h.reason) ?? h.reason}</small>}
        {(h.status === 'taken' || materials.length > 0) && <div className="sdk-receipt">
          {h.status === 'taken' && (yuni !== undefined
            ? <span className="sdk-yuni">{t('board.yuni')} <strong>{yuni}</strong></span>
            : <small>{t('board.yuniUnread')}</small>)}
          {essence && <span>{t('board.essence')}</span>}
          {materials.map(m => <span key={m.name}>{m.name} ×{m.count}</span>)}
        </div>}
      </article>
    })}
  </section>
}
