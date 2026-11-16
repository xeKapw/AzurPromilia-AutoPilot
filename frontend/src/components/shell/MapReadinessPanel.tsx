import type { ReactNode } from 'react'
import { Panel } from './Panel'
import { Button } from '@/components/ui/button'
import type { useMapReadiness } from '@/lib/queries'
import { mapReadinessText } from '@/lib/map-readiness'
import { useUi } from '@/stores/ui'

/** 只替换页面内容，页面自身的草稿/离开保护hook仍保持挂载。 */
export function MapReadinessPanel({
  title,
  context,
  children,
}: {
  title: string
  context: ReturnType<typeof useMapReadiness>
  children?: ReactNode
}) {
  return (
    <Panel title={title}>
      <p
        role={context.status === 'error' ? 'alert' : 'status'}
        aria-label="地图目录状态"
        className="text-sm leading-relaxed text-muted-foreground"
      >
        {mapReadinessText(context.status)}
        {context.error && <span className="mt-2 block text-destructive">{context.error.message}</span>}
      </p>
      {context.status === 'error' && (
        <Button variant="outline" size="sm" className="mt-3" onClick={() => void context.retry()}>
          重试地图目录
        </Button>
      )}
      <Button variant="outline" size="sm" className="mt-3" onClick={async () => {
        await useUi.getState().setPage('settings')
        if (useUi.getState().page === 'settings') useUi.getState().setSettingsSection('resources')
      }}>准备运行资源</Button>
      {children}
    </Panel>
  )
}
