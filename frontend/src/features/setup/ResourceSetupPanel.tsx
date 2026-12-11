import { useState } from 'react'
import { Download, ExternalLink, RefreshCw, PackageCheck } from 'lucide-react'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Checkbox } from '@/components/ui/checkbox'
import { PRODUCT_OBT_MAP_RELEASE_URL } from '@/lib/product'
import { useAppRestart, useHealth, useResourceSetup, useResourceSetupStart, useResourceSetupCancel } from '@/lib/queries'

const sourceLink = (value: string) => {
  try { const url = new URL(value); return url.protocol === 'https:' && !url.username && !url.password ? url.href : null } catch { return null }
}
const runtimeHosts = new Set(['aka.ms', 'go.microsoft.com', 'dotnet.microsoft.com', 'developer.microsoft.com', 'learn.microsoft.com'])
const runtimeLink = (value: string) => {
  const href = sourceLink(value)
  if (!href) return null
  const url = new URL(href)
  return runtimeHosts.has(url.hostname) && !url.port ? href : null
}
const sizeText = (bytes: number) => bytes >= 1024 * 1024 ? `${(bytes / 1024 / 1024).toFixed(1)} MiB` : `${Math.round(bytes / 1024)} KiB`
const phaseText = (phase?: string) => ({ downloading: '正在下载', archive: '正在下载资源包', downloading_archive: '正在下载资源包', resuming: '正在继续下载', cache_check: '正在检查已下载内容', retry_wait: '网络中断，正在重试', assembling: '正在生成地图', verifying: '正在校验', installing: '正在安装', completed: '已完成' })[phase ?? ''] ?? '正在准备地图'
const remainingText = (seconds?: number | null) => {
  if (seconds == null || !Number.isFinite(seconds) || seconds < 0) return ''
  return seconds < 60 ? `约 ${Math.max(1, Math.ceil(seconds))} 秒` : `约 ${Math.ceil(seconds / 60)} 分钟`
}

export function ResourceSetupPanel() {
  const query = useResourceSetup()
  const health = useHealth()
  const start = useResourceSetupStart()
  const cancel = useResourceSetupCancel()
  const restart = useAppRestart()
  const [selection, setSelection] = useState<string[] | null>(null)
  const [sourceChoice, setSourceChoice] = useState<string>('bwiki')
  const data = query.data
  const runtimeDependencies = data?.runtime_dependencies ?? []
  const sources = data?.sources ?? [
    { id: 'bwiki', label: 'BWIKI（默认）', url: 'https://wiki.biligame.com/ap/', note: '从 BWIKI 官方瓦片 CDN 下载并本地拼图，国内网络推荐。' },
    { id: 'promilia_wiki', label: 'promilia.wiki', url: 'https://promilia.wiki/map', note: '通过 promilia.wiki 互动地图配方下载瓦片并本地拼图。' },
    { id: 'github', label: 'GitHub Release', url: PRODUCT_OBT_MAP_RELEASE_URL, note: '直接下载 GitHub 公测整图 PNG 并校验 SHA256，免拼图。' },
  ]
  const activeSource = sources.find((s) => s.id === sourceChoice) ?? sources[0]
  const packages = data?.packages.filter((item) => item.kind === 'map') ?? []
  const selected = selection ?? packages.filter((item) => item.available && !item.installed && !item.present).slice(0, 1).map((item) => item.id)
  const running = data?.status === 'running' || data?.status === 'cancelling'
  const locked = !data || data.readonly || data.busy || running || start.isPending
  const chosen = packages.filter((item) => selected.includes(item.id) && item.available && !item.installed)
  const error = query.error ?? start.error ?? cancel.error ?? restart.error
  // 冻结 EXE 才提供自动重启；源码模式只保留手动重启提示。
  const canRestart = data?.status === 'completed' && health.data?.build?.kind === 'frozen'

  return (
    <section aria-labelledby="resource-setup-heading" className="space-y-4">
      <header className="flex items-center justify-between gap-3">
        <h2 id="resource-setup-heading" className="text-xl font-semibold">运行资源</h2>
        <Button size="sm" variant="ghost" disabled={query.isFetching} onClick={() => void query.refetch()}><RefreshCw />重新检测</Button>
      </header>
      {error && <p role="alert" className="text-sm text-destructive">{error.message}</p>}
      {!data ? <p role="status" className="text-sm text-muted-foreground">正在检查资源…</p> : <>
        {/* 顶部：下载地图 */}
        <section aria-labelledby="map-download-heading" className="space-y-3 rounded-xl border bg-card p-4">
          <div className="flex flex-wrap items-center justify-between gap-2">
            <h3 id="map-download-heading" className="text-sm font-semibold">下载地图</h3>
            {data.checks.filter((item) => item.key === 'maps').map((item) => (
              <Badge key={item.key} tone={item.available ? 'success' : 'warning'} dot>
                {item.available ? '底图已就绪' : '待下载'}
              </Badge>
            ))}
          </div>
          <p className="text-xs text-muted-foreground">
            首次使用只需下载至少一张地图底图，完成后重启软件生效；模板、图标与 OCR 已随包提供。
          </p>
          {data.checks.some((item) => item.key !== 'maps' && item.key !== 'nav_mesh' && item.key !== 'egg_thief_routes' && !item.available) && (
            <p role="alert" className="text-xs text-warning">随包文件缺失，请重新解压完整安装包。</p>
          )}
          {data.busy && <p className="text-xs text-warning">请先停止巡航，再安装资源。</p>}
          {data.readonly && <p className="text-xs text-warning">当前会话只读，不能安装资源。</p>}

          <div className="space-y-2 rounded-lg border bg-muted/20 p-3">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <span className="text-xs font-medium">下载源</span>
              <div className="flex flex-wrap gap-1.5" role="radiogroup" aria-label="地图下载源">
                {sources.map((src) => {
                  const isSelected = src.id === activeSource.id
                  return (
                    <button
                      key={src.id}
                      type="button"
                      role="radio"
                      aria-checked={isSelected}
                      disabled={locked}
                      onClick={() => setSourceChoice(src.id)}
                      className={`rounded-md border px-2.5 py-1 text-xs font-medium transition-colors disabled:opacity-50 ${
                        isSelected
                          ? 'border-primary bg-primary/10 text-primary'
                          : 'border-border bg-background text-muted-foreground hover:bg-accent hover:text-foreground'
                      }`}
                    >
                      {src.label}
                    </button>
                  )
                })}
              </div>
            </div>
            <p className="text-xs text-muted-foreground">
              {activeSource.note}
              {sourceLink(activeSource.url) && (
                <a href={sourceLink(activeSource.url) ?? undefined} target="_blank" rel="noreferrer" className="ml-1.5 underline underline-offset-2">
                  {activeSource.url}
                </a>
              )}
            </p>
          </div>

          {packages.length > 0 && <div className="divide-y rounded-lg border px-3">
            {packages.map((item) => <label key={item.id} className="flex items-start gap-3 py-3">
              <Checkbox aria-label={item.label} checked={selected.includes(item.id)} disabled={locked || !item.available || item.installed}
                onCheckedChange={(checked) => setSelection(checked ? [...selected.filter((id) => id !== item.id), item.id] : selected.filter((id) => id !== item.id))} />
              <div className="min-w-0 flex-1 space-y-1 text-sm">
                <div className="flex flex-wrap items-center justify-between gap-2">
                  <p className="font-medium">{item.label}<span className="ml-2 text-xs text-muted-foreground">{sizeText(item.size)}</span></p>
                  {item.installed ? <Badge tone="success" dot>已安装</Badge>
                    : item.present ? <Badge tone="success" dot>已有底图</Badge>
                    : <Badge tone="warning" dot>未下载</Badge>}
                </div>
                {item.reason && <p className="text-xs text-warning">{item.reason}</p>}
                {data.progress.packages?.[item.id] && <div className="space-y-1 pt-1.5">
                  <progress aria-label={`${item.label}下载进度`} className="h-2 w-full accent-primary" value={data.progress.packages[item.id].bytes} max={Math.max(1, data.progress.packages[item.id].total)} />
                  <p className="text-xs text-muted-foreground">
                    {sizeText(data.progress.packages[item.id].bytes)} / {sizeText(data.progress.packages[item.id].total)} · {data.progress.packages[item.id].status === 'waiting' ? '等待中' : data.progress.packages[item.id].status === 'verified' ? '校验完成' : phaseText(data.progress.packages[item.id].phase ?? data.progress.phase)}
                    {data.progress.packages[item.id].tiles_total ? ` · ${data.progress.packages[item.id].tiles_completed ?? 0}/${data.progress.packages[item.id].tiles_total} 块` : ''}
                  </p>
                </div>}
              </div>
            </label>)}
          </div>}

          {running && <div role="status" className="space-y-1.5 rounded-lg border bg-muted/30 p-3">
            <p className="text-xs font-medium">{data.status === 'cancelling' ? '正在取消…' : phaseText(data.progress.phase)}</p>
            <progress className="h-2 w-full accent-primary" value={data.progress.bytes} max={Math.max(1, data.progress.total)} />
            <p className="text-xs text-muted-foreground">
              {sizeText(data.progress.bytes)} / {sizeText(data.progress.total)}
              {data.progress.tiles_total ? ` · ${data.progress.tiles_completed ?? 0}/${data.progress.tiles_total} 块` : ''}
              {data.progress.speed_bps != null && data.progress.speed_bps > 0 ? ` · ${sizeText(data.progress.speed_bps)}/s` : ''}
              {remainingText(data.progress.eta_seconds) ? ` · 剩余${remainingText(data.progress.eta_seconds)}` : ''}
            </p>
          </div>}
          {data.error && <p role="alert" className="text-xs text-warning">{data.error}</p>}
          {data.status === 'completed' && <div role="status" className="space-y-2 text-xs text-primary">
            <p className="flex items-center gap-1.5 font-medium"><PackageCheck className="size-4" />所选地图已准备完成，重启软件后生效。</p>
            {canRestart && <Button size="sm" variant="destructive" disabled={restart.isPending} onClick={() => restart.mutate()}>
              <RefreshCw />{restart.isPending ? '正在重启…' : '重启软件'}
            </Button>}
          </div>}

          <div className="flex flex-wrap items-center gap-2 pt-1">
            <Button size="sm" disabled={locked || !chosen.length || data.catalog_status !== 'ready'} onClick={() => start.mutate({ packageIds: chosen.map((item) => item.id), source: activeSource.id })}>
              <Download />{data.status !== 'completed' && (data.progress.tiles_completed ?? 0) > 0 ? '继续下载' : (chosen.length > 0 && chosen.every((item) => item.present) ? '校验所选地图' : '下载所选地图')}
            </Button>
            <a
              href={PRODUCT_OBT_MAP_RELEASE_URL}
              target="_blank"
              rel="noreferrer"
              className="inline-flex h-8 items-center gap-1.5 rounded-md border px-3 text-xs font-medium text-foreground transition-colors hover:bg-accent"
            >
              <ExternalLink className="size-3.5" />
              GitHub 下载整图
            </a>
            {running && <Button size="sm" variant="outline" disabled={cancel.isPending || data.status === 'cancelling'} onClick={() => cancel.mutate()}>取消</Button>}
          </div>
          <p className="text-xs text-muted-foreground">
            也可手动将整图放入 <code className="font-mono">assets\map\</code> 或在地图页导入。
          </p>
        </section>

        {/* 底部：运行环境（紧凑网格，一格一个环境，参考后台子会话样式） */}
        {runtimeDependencies.length > 0 && <section aria-labelledby="runtime-setup-heading" className="space-y-3 rounded-xl border bg-card p-4">
          <div className="flex flex-wrap items-center justify-between gap-2">
            <h3 id="runtime-setup-heading" className="text-sm font-semibold">运行环境</h3>
            <span className="text-xs text-muted-foreground">安装后点右上角重新检测并重启</span>
          </div>
          <ul className="grid gap-2 sm:grid-cols-2">
            {runtimeDependencies.map((item) => {
              const downloadUrl = runtimeLink(item.download_url)
              const missingRequired = !item.available && item.required
              const tone = item.available ? 'success' : missingRequired ? 'danger' : 'warning'
              const label = item.available ? '已安装' : item.required ? '未安装' : '未安装 · 可选'
              return (
                <li key={item.id} className="flex items-center justify-between gap-2 rounded-lg bg-muted/50 px-3 py-2 text-xs">
                  <div className="min-w-0">
                    <p className="truncate font-medium text-foreground">{item.name}</p>
                    {item.version && <p className="truncate font-mono text-[11px] text-muted-foreground">{item.version}</p>}
                  </div>
                  <div className="flex shrink-0 items-center gap-2">
                    <Badge tone={tone} dot>{label}</Badge>
                    {!item.available && downloadUrl && (
                      <a href={downloadUrl} target="_blank" rel="noreferrer" aria-label={`${item.name} 官网下载`}
                        className="inline-flex items-center gap-1 rounded border px-2 py-0.5 text-[11px] font-medium text-foreground hover:bg-accent">
                        <ExternalLink className="size-3" />下载
                      </a>
                    )}
                  </div>
                </li>
              )
            })}
          </ul>
        </section>}
      </>}
    </section>
  )
}
