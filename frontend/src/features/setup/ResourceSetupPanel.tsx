import { useState } from 'react'
import { Download, RefreshCw, PackageCheck } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { Checkbox } from '@/components/ui/checkbox'
import { useHealth, useResourceSetup, useResourceSetupStart, useResourceSetupCancel } from '@/lib/queries'

const sourceLink = (value: string) => {
  try { const url = new URL(value); return url.protocol === 'https:' && !url.username && !url.password ? url.href : null } catch { return null }
}
const sizeText = (bytes: number) => bytes >= 1024 * 1024 ? `${(bytes / 1024 / 1024).toFixed(1)} MiB` : `${Math.round(bytes / 1024)} KiB`

export function ResourceSetupPanel() {
  const query = useResourceSetup()
  const health = useHealth()
  const start = useResourceSetupStart()
  const cancel = useResourceSetupCancel()
  const [selection, setSelection] = useState<string[] | null>(null)
  const data = query.data
  const selected = selection ?? data?.packages.filter((item) => item.required && item.available && !item.installed).map((item) => item.id) ?? []
  const running = data?.status === 'running' || data?.status === 'cancelling'
  const locked = !data || data.readonly || data.busy || running || start.isPending
  const packages = data?.packages ?? []
  const chosen = packages.filter((item) => selected.includes(item.id) && item.available && !item.installed)
  const total = chosen.reduce((sum, item) => sum + item.size, 0)
  const error = query.error ?? start.error ?? cancel.error
  return (
    <section aria-labelledby="resource-setup-heading" className="space-y-5">
      <header className="flex items-center justify-between gap-3">
        <h2 id="resource-setup-heading" className="text-xl font-semibold">准备运行资源</h2>
        <Button size="sm" variant="ghost" disabled={query.isFetching} onClick={() => void query.refetch()}><RefreshCw />重新检查</Button>
      </header>
      <p className="text-sm leading-relaxed text-muted-foreground">
        {health.data?.build?.kind === 'frozen' ? '运行环境已随程序提供，无需安装 Python 或 Node.js。' : '源码模式按锁文件安装环境；普通安装包会自带运行环境，无需手动配置。'}
        选择所需资源后统一准备，完成后重启软件。
      </p>
      {error && <p role="alert" className="text-sm text-destructive">{error.message}</p>}
      {!data ? <p role="status" className="text-sm text-muted-foreground">正在检查资源…</p> : <>
        <div className="divide-y rounded-xl border px-4">
          {data.checks.map((item) => <div key={item.key} className="flex items-start justify-between gap-4 py-3 text-sm">
            <div><p className="font-medium">{item.label}</p><p className="mt-1 text-xs text-muted-foreground">{item.detail}</p></div>
            <span className={item.available ? 'shrink-0 text-primary' : 'shrink-0 text-warning'}>{item.available ? '文件已找到' : '待准备'}</span>
          </div>)}
        </div>
        <p role="status" className="text-sm text-muted-foreground">{data.hint}</p>
        {data.busy && <p className="text-sm text-warning">请先停止巡航，再安装资源。</p>}
        {data.readonly && <p className="text-sm text-warning">当前会话只读，不能安装资源。</p>}
        {packages.length > 0 && <div className="divide-y rounded-xl border px-4">
          {packages.map((item) => <label key={item.id} className="flex gap-3 py-4">
            <Checkbox aria-label={item.label} checked={selected.includes(item.id)} disabled={locked || !item.available || item.installed}
              onCheckedChange={(checked) => setSelection(checked ? [...selected.filter((id) => id !== item.id), item.id] : selected.filter((id) => id !== item.id))} />
            <div className="min-w-0 flex-1 space-y-1 text-sm">
              <p className="font-medium">{item.label}<span className="ml-2 text-xs text-muted-foreground">{item.version} · {sizeText(item.size)}</span></p>
              {item.installed && <p className="text-xs text-primary">已安装并通过清单校验</p>}
              <p className="break-all text-xs text-muted-foreground">来源：{sourceLink(item.source_url)
                ? <a href={sourceLink(item.source_url) ?? undefined} target="_blank" rel="noreferrer" className="rounded-sm underline underline-offset-2 outline-none focus-visible:ring-[3px] focus-visible:ring-ring" onClick={(event) => event.stopPropagation()}>{item.source_url}</a>
                : item.source_url || '随程序提供'}</p>
              {item.license_note && <p className="text-xs text-muted-foreground">{item.license_note}</p>}
              {item.reason && <p className="text-xs text-warning">{item.reason}</p>}
              {data.progress.packages?.[item.id] && <div className="space-y-1 pt-2">
                <progress aria-label={`${item.label}下载进度`} className="h-2 w-full accent-primary" value={data.progress.packages[item.id].bytes} max={Math.max(1, data.progress.packages[item.id].total)} />
                <p className="text-xs text-muted-foreground">{sizeText(data.progress.packages[item.id].bytes)} / {sizeText(data.progress.packages[item.id].total)} · {data.progress.packages[item.id].status === 'waiting' ? '等待中' : data.progress.packages[item.id].status === 'verified' ? '校验完成' : '正在准备'}</p>
              </div>}
            </div>
          </label>)}
        </div>}
        {running && <div role="status" className="space-y-2 rounded-xl border p-4">
          <p className="text-sm">{data.status === 'cancelling' ? '正在取消…' : '正在准备资源…'}</p>
          <progress className="h-2 w-full accent-primary" value={data.progress.bytes} max={Math.max(1, data.progress.total)} />
          <p className="truncate text-xs text-muted-foreground">{sizeText(data.progress.bytes)} / {sizeText(data.progress.total)} · {data.progress.file ?? ''}</p>
        </div>}
        {data.error && <p role="alert" className="text-sm text-warning">{data.error}</p>}
        {data.status === 'completed' && <p role="status" className="flex items-center gap-2 text-sm text-primary"><PackageCheck className="size-4" />资源已就绪，重启软件后生效。</p>}
        <div className="flex flex-wrap items-center gap-3">
          <Button disabled={locked || !chosen.length || data.catalog_status !== 'ready'} onClick={() => start.mutate(chosen.map((item) => item.id))}><Download />下载并准备{total ? `（${sizeText(total)}）` : ''}</Button>
          {running && <Button variant="outline" disabled={cancel.isPending || data.status === 'cancelling'} onClick={() => cancel.mutate()}>取消</Button>}
        </div>
        <p className="text-xs leading-relaxed text-muted-foreground">下载前会校验文件完整性，不会覆盖你已有的不同版本资源，也不改动你的配置和记录。已有本地地图可以在地图页的"地图管理"里导入。</p>
      </>}
    </section>
  )
}
