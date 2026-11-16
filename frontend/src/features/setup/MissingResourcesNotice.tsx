import { Button } from '@/components/ui/button'
import { useResourceSetup } from '@/lib/queries'
import { useUi } from '@/stores/ui'

export function MissingResourcesNotice() {
  const query = useResourceSetup()
  const missing = query.data?.checks.filter((item) => !item.available) ?? []
  if (!query.error && !missing.length) return null
  return (
    <div role="alert" className="mb-6 rounded-xl border border-destructive/25 bg-destructive/[0.06] px-4 py-3 text-sm">
      <p className="font-medium text-destructive">{query.error ? '无法检查运行资源' : '需要下载运行资源'}</p>
      <p className="mt-1 text-xs leading-relaxed text-muted-foreground">
        {query.error ? '请重新检查资源状态，确认完成后再开始巡航。' : `尚未准备：${missing.map((item) => item.label).join('、')}。可按地图分别下载，完成后重启软件。`}
      </p>
      <Button size="sm" variant="ghost" className="mt-2 h-auto px-0 text-destructive" onClick={async () => {
        await useUi.getState().setPage('settings')
        if (useUi.getState().page === 'settings') useUi.getState().setSettingsSection('resources')
      }}>准备运行资源</Button>
    </div>
  )
}
