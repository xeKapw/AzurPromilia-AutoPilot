import { Download, Trash2, Upload } from 'lucide-react'
import { useRef, useState, type ChangeEvent } from 'react'
import { Panel, Section } from '@/components/shell/Panel'
import { Button } from '@/components/ui/button'
import { describeAction, formatSeconds, keySummary, validateImportText } from '@/lib/action-recording'
import { api } from '@/lib/api'
import { confirmAction } from '@/lib/dialogs'
import { isTaskActive } from '@/lib/patrol-state'
import { useActionRecording, useActionRecordings, useActionRecordingCommand, useHealth } from '@/lib/queries'
import { recordingAllowed } from '@/lib/recording'
import type { ActionRecordingDocument, ActionRecordingSummary } from '@/lib/types'
import { useEngine } from '@/stores/engine'

const MAX_IMPORT_BYTES = 4 * 1024 * 1024

function saveBlob(blob: Blob, filename: string) {
  const url = URL.createObjectURL(blob)
  try {
    const link = document.createElement('a')
    link.href = url
    link.download = filename
    link.click()
  } finally {
    // 浏览器需要一次事件循环后才真正开始下载，稍后再释放。
    setTimeout(() => URL.revokeObjectURL(url), 1000)
  }
}

/**
 * 动作录制面板：只记录按键与时序，导入导出都是普通 JSON，不发游戏输入。
 * 演示/只读会话也能录（只在内存），停止后直接下载；真正落盘与导入需要可写会话。
 */
export function ActionsPanel() {
  const health = useHealth()
  const writable = recordingAllowed(health.data)
  const ready = health.data?.ok === true
  const query = useActionRecordings(true)
  const live = query.data?.recording ?? null
  const items = query.data?.items ?? []
  const command = useActionRecordingCommand()
  const busy = useEngine((s) => isTaskActive(s.snapshot) || s.snapshot.recording_active)
  const [selected, setSelected] = useState<string | null>(null)
  const detail = useActionRecording(selected)
  const [draft, setDraft] = useState<ActionRecordingDocument | null>(null)
  const [pending, setPending] = useState(false)
  const [error, setError] = useState('')
  const [notice, setNotice] = useState('')
  const picker = useRef<HTMLInputElement>(null)

  const run = async (action: () => Promise<void>) => {
    if (pending) return
    setPending(true)
    setError('')
    setNotice('')
    try {
      await action()
    } catch (caught) {
      setError(caught instanceof Error && caught.message ? caught.message : '动作录制操作失败，请重试。')
    } finally {
      setPending(false)
    }
  }

  const exportSaved = async (id: string) => saveBlob(await api.actionRecordingExport(id), `apap-actions-${id}.json`)

  const remove = async (item: ActionRecordingSummary) => {
    if (!(await confirmAction(`删除动作记录「${item.name}」？已导出的文件不受影响。`, { confirmText: '删除' }))) return
    await command.remove.mutateAsync(item.id)
    if (selected === item.id) setSelected(null)
  }

  const pickFile = async (event: ChangeEvent<HTMLInputElement>) => {
    const file = event.target.files?.[0]
    event.target.value = ''
    if (!file) return
    await run(async () => {
      if (file.size > MAX_IMPORT_BYTES) throw new Error('文件超过 4 MB，请改放已导出的动作文件。')
      const check = validateImportText(await file.text())
      if (!check.ok) throw new Error(check.error)
      const result = await command.import.mutateAsync(check.document)
      setNotice(`已导入「${result.item?.name ?? '动作记录'}」`)
      if (result.item) setSelected(result.item.id)
    })
  }

  const stop = () =>
    run(async () => {
      const result = await command.stop.mutateAsync()
      if (result.saved) {
        setDraft(null)
        setSelected(result.item.id)
        setNotice('已保存，可在下方核对时间线或导出。')
      } else {
        setDraft(result.item)
        setNotice('只读会话：本次结果没有写盘，可直接下载这份 JSON。')
      }
    })

  const begin = () =>
    run(async () => {
      setDraft(null)
      setSelected(null)
      await command.start.mutateAsync()
    })

  return (
    <Panel
      title="动作录制"
      subtitle={live ? '正在录制本机按键' : '记录按键与时长，可导出复用'}
      footer={
        <div className="flex flex-wrap gap-2">
          {!live ? (
            <Button size="sm" disabled={!ready || busy || pending} onClick={() => void begin()}>开始录制</Button>
          ) : (
            <>
              <Button size="sm" disabled={pending} onClick={() => void stop()}>停止并保存</Button>
              <Button size="sm" variant="outline" disabled={pending} onClick={() => void run(async () => {
                await command.discard.mutateAsync()
                setDraft(null)
              })}>丢弃本次</Button>
            </>
          )}
          <Button size="sm" variant="outline" disabled={pending || !writable || !!live}
                  onClick={() => picker.current?.click()}>
            <Upload /> 导入
          </Button>
          <input ref={picker} type="file" accept="application/json,.json" className="hidden" onChange={pickFile} />
        </div>
      }
    >
      <Section title="本次录制">
        {live ? (
          <div role="status" className="space-y-1 rounded-lg bg-accent px-3 py-2 text-sm">
            <p className="font-medium">
              {formatSeconds(live.elapsed)} · {live.events} 个按键事件 · {live.total_actions} 个动作
            </p>
            <p className="text-xs text-muted-foreground">开始于 {live.started_at}；只在本机监听，不发游戏输入。</p>
          </div>
        ) : (
          <p className="text-sm text-muted-foreground">
            点「开始录制」后记录键盘与鼠标按键的按下、松开时刻和持续时长。录制期间不能开始巡航。
          </p>
        )}
        {live && live.actions.length > 0 && (
          <ol className="mt-2 max-h-40 space-y-1 overflow-y-auto text-xs">
            {live.actions.slice().reverse().map((action) => (
              <li key={action.id} className="text-muted-foreground">{describeAction(action)}</li>
            ))}
          </ol>
        )}
        {!ready && <p role="status" className="mt-2 text-sm text-warning">尚未确认运行环境，录制不可用。</p>}
        {ready && busy && <p className="mt-2 text-sm text-warning">请先停止巡航与航线录制。</p>}
        {ready && !writable && (
          <p className="mt-2 text-xs text-muted-foreground">
            演示/只读会话：本次录制只在内存，停止后可下载 JSON；落盘与导入需要实机入口。
          </p>
        )}
      </Section>

      {draft && (
        <Section title="本次结果（未写盘）" aside={
          <Button size="sm" variant="outline" onClick={() => saveBlob(
            new Blob([JSON.stringify(draft, null, 2)], { type: 'application/json' }),
            `apap-actions-${draft.id}.json`)}>
            <Download /> 下载 JSON
          </Button>
        }>
          <p className="text-sm font-medium">{draft.name}</p>
          <p className="text-xs text-muted-foreground">
            {formatSeconds(draft.duration)} · {draft.events.length} 个按键事件 · {draft.actions.length} 个动作
          </p>
          <ol className="mt-2 max-h-48 space-y-1 overflow-y-auto text-xs">
            {draft.actions.map((action) => (
              <li key={action.id}>
                <span className="tabular-nums text-muted-foreground">{action.start.toFixed(2)}–{action.end.toFixed(2)}</span>
                {' '}{describeAction(action)}
              </li>
            ))}
          </ol>
          {!!draft.issues.length && (
            <ul className="mt-2 list-disc pl-5 text-xs text-warning">
              {draft.issues.map((issue, index) => <li key={index}>{issue}</li>)}
            </ul>
          )}
        </Section>
      )}

      <Section title="已保存" aside={<span className="text-xs text-muted-foreground">{items.length} 份</span>}>
        {!items.length ? (
          <p className="text-sm text-muted-foreground">
            还没有动作记录。可写会话停止录制后会保存在数据目录的 <code className="text-xs">action-recordings/</code>。
          </p>
        ) : (
          <ul className="divide-y">
            {items.map((item) => (
              <li key={item.id} className="flex items-start gap-2 py-2">
                <button type="button" className="min-w-0 flex-1 text-left outline-none focus-visible:ring-[3px] focus-visible:ring-ring"
                        aria-pressed={selected === item.id} onClick={() => setSelected(item.id)}>
                  <span className="block truncate text-sm font-medium">{item.name}</span>
                  <span className="block text-xs text-muted-foreground">
                    {formatSeconds(item.duration)} · {item.actions} 个动作 · {keySummary(item.keys)}
                    {item.issues > 0 && ` · ${item.issues} 条提示`}
                  </span>
                </button>
                <Button size="icon-sm" variant="ghost" aria-label={`导出 ${item.name}`}
                        disabled={pending} onClick={() => void run(() => exportSaved(item.id))}>
                  <Download />
                </Button>
                <Button size="icon-sm" variant="ghost" aria-label={`删除 ${item.name}`}
                        disabled={pending || !writable} onClick={() => void run(() => remove(item))}>
                  <Trash2 />
                </Button>
              </li>
            ))}
          </ul>
        )}
        {!!query.data?.skipped && (
          <p className="mt-2 text-xs text-warning">{query.data.skipped} 个文件无法解析，已跳过且未改动。</p>
        )}
      </Section>

      {selected && (
        <Section title="动作时间线" aside={
          <Button size="sm" variant="ghost" onClick={() => setSelected(null)}>关闭</Button>
        }>
          {detail.isLoading ? <p className="text-sm text-muted-foreground">正在读取…</p>
            : detail.error ? <p role="alert" className="text-sm text-destructive">{detail.error.message}</p>
              : detail.data && (
                <>
                  <p className="text-sm font-medium">{detail.data.item.name}</p>
                  <p className="text-xs text-muted-foreground">
                    {formatSeconds(detail.data.item.duration)} · {detail.data.item.events.length} 个按键事件 ·
                    {' '}{detail.data.item.actions.length} 个动作
                  </p>
                  <ol className="mt-2 max-h-64 space-y-1 overflow-y-auto text-xs">
                    {detail.data.item.actions.map((action) => (
                      <li key={action.id}>
                        <span className="tabular-nums text-muted-foreground">{action.start.toFixed(2)}–{action.end.toFixed(2)}</span>
                        {' '}{describeAction(action)}
                      </li>
                    ))}
                  </ol>
                  {!!detail.data.item.issues.length && (
                    <ul className="mt-2 list-disc pl-5 text-xs text-warning">
                      {detail.data.item.issues.map((issue, index) => <li key={index}>{issue}</li>)}
                    </ul>
                  )}
                  <Button size="sm" variant="outline" className="mt-3" disabled={pending}
                          onClick={() => void run(() => exportSaved(detail.data!.item.id))}>
                    <Download /> 导出这份
                  </Button>
                </>
              )}
        </Section>
      )}

      {notice && <p role="status" className="mt-4 text-xs text-muted-foreground">{notice}</p>}
      {error && <p role="alert" className="mt-3 text-xs text-destructive">{error}</p>}
      {query.error && <p role="alert" className="mt-3 text-xs text-destructive">{query.error.message}</p>}
    </Panel>
  )
}
