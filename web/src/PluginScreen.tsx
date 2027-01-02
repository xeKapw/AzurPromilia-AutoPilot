import { Fragment, type ReactNode } from 'react'
import { screenText, visibleScreen, type ScreenRow } from './communityModel'

// The package composes rows, data bindings and commands. Each workspace supplies
// its own React slots and handlers. Package text is never interpreted as markup.
export function PluginScreen({ rows, visible, data, widgets, command }: {
  rows: ScreenRow[]
  visible: ReadonlySet<string>
  data: Record<string, string | number>
  widgets: Record<string, ReactNode>
  command?: (name: string, label: string) => ReactNode
}) {
  function render(part: string) {
    if (Object.hasOwn(widgets, part)) return widgets[part]
    const [kind, name] = part.split(':', 2)
    const text = screenText(part.slice(kind.length + (kind === 'button' ? name.length + 2 : 1)), data)
    switch (kind) {
      case 'button': return command?.(name, text)
      case 'title': return <h2>{text}</h2>
      case 'muted': return <small>{text}</small>
      case 'strong': return <strong>{text}</strong>
      case 'badge': return <span className="plugin-badge">{text}</span>
      case 'text': return <span>{text}</span>
    }
  }
  return <div className="plugin-screen">{visibleScreen(rows, visible).map(({ items, layout, when }, index) =>
    <section className={'plugin-row plugin-' + layout + (layout === 'tabs' ? ' segments' : '')}
      key={when + '/' + layout + '/' + index}>
      {items.map(item => <Fragment key={item}>{render(item)}</Fragment>)}
    </section>)}</div>
}
