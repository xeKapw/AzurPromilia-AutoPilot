import { useEffect, useMemo, useRef, useState } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import {
  AlertCircle,
  Bot,
  Check,
  CheckCircle2,
  Copy,
  History,
  KeyRound,
  Loader2,
  Plus,
  RefreshCw,
  Send,
  Square,
  Trash2,
  User,
  X,
} from 'lucide-react'
import {
  api,
  type AiApiFormat,
  type AiChatState,
  type AiChatSummary,
  type AiConfig,
  type AiReasoningEffort,
} from '@/lib/api'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Popover, PopoverContent, PopoverTrigger } from '@/components/ui/popover'
import { Select } from '@/components/ui/select'
import { cn } from '@/lib/utils'
import { useUi } from '@/stores/ui'
import { useRouteDraft } from '@/stores/routeDraft'

const FORMAT_OPTIONS: Array<{ value: AiApiFormat; label: string }> = [
  { value: 'openai_chat', label: 'OpenAI Chat Completions (/v1/chat/completions)' },
  { value: 'openai_responses', label: 'OpenAI Responses API (/v1/responses)' },
  { value: 'anthropic', label: 'Anthropic Messages 原生 (/v1/messages)' },
  { value: 'gemini', label: 'Gemini Native generateContent (:generateContent)' },
]

const REASONING_OPTIONS: Array<{ value: AiReasoningEffort; label: string }> = [
  { value: 'default', label: '推理：默认' },
  { value: 'none', label: '推理：关闭' },
  { value: 'low', label: '推理：低' },
  { value: 'medium', label: '推理：中' },
  { value: 'high', label: '推理：高' },
  { value: 'xhigh', label: '推理：极高' },
]

const PRESETS: Array<{ label: string; api_format: AiApiFormat; base_url: string; model: string }> = [
  { label: 'DeepSeek', api_format: 'openai_chat', base_url: 'https://api.deepseek.com/v1', model: 'deepseek-chat' },
  { label: 'Claude 原生', api_format: 'anthropic', base_url: 'https://api.anthropic.com', model: 'claude-sonnet-4-5' },
  { label: 'OpenAI Responses', api_format: 'openai_responses', base_url: 'https://api.openai.com/v1', model: 'gpt-5' },
  { label: 'Gemini 原生', api_format: 'gemini', base_url: 'https://generativelanguage.googleapis.com/v1beta', model: 'gemini-2.5-pro' },
  { label: '本地 Ollama', api_format: 'openai_chat', base_url: 'http://127.0.0.1:11434/v1', model: 'qwen2.5:14b' },
]

const SUGGESTIONS = [
  '汇总一下今天新芽山谷和弗利斯的巡航战报、闪光奇波和漏扫蛋',
  '帮我设置每天凌晨 04:05 自动先跑新芽山谷再切弗利斯城邦全图',
  '帮我检查 APAP 当前配置有没有隐患，顺便看看有没有新版本和路线差异',
  '复核一下最近的报错日志；如果是程序问题，帮我导出诊断包并写好给作者的反馈',
]

async function copyTextToClipboard(text: string): Promise<boolean> {
  try {
    if (navigator.clipboard?.writeText) {
      await navigator.clipboard.writeText(text)
      return true
    }
  } catch {
    /* fallback below */
  }
  try {
    const ta = document.createElement('textarea')
    ta.value = text
    ta.style.position = 'fixed'
    ta.style.opacity = '0'
    document.body.appendChild(ta)
    ta.select()
    const ok = document.execCommand('copy')
    document.body.removeChild(ta)
    return ok
  } catch {
    return false
  }
}

/** 左侧工作台独立「AI 助手」页：极简传统 Agent 对话框 + 可复制 + 模型/推理等级直选 + 历史持久化。 */
export function AiAssistantPage() {
  const qc = useQueryClient()
  const mapId = useUi(s => s.mapId)
  const draftRouteId = useRouteDraft(s => s.route?.id ?? '')

  const [chat, setChat] = useState<AiChatState | null>(null)
  const [chats, setChats] = useState<AiChatSummary[]>([])
  const [historyOpen, setHistoryOpen] = useState(false)
  const [cfg, setCfg] = useState<AiConfig | null>(null)
  const [input, setInput] = useState('')
  const [error, setError] = useState('')
  const [configOpen, setConfigOpen] = useState(false)

  // 发送栏状态：模型 + 推理等级 + 上游模型列表
  const [apiFormat, setApiFormat] = useState<AiApiFormat>('openai_chat')
  const [baseUrl, setBaseUrl] = useState('https://api.deepseek.com/v1')
  const [apiKeyInput, setApiKeyInput] = useState('')
  const [model, setModel] = useState('deepseek-chat')
  const [reasoningEffort, setReasoningEffort] = useState<AiReasoningEffort>('default')
  const [customPrompt, setCustomPrompt] = useState('')
  const [cfgSaving, setCfgSaving] = useState(false)
  const [cfgMsg, setCfgMsg] = useState('')

  const [remoteModels, setRemoteModels] = useState<string[]>([])
  const [modelsLoading, setModelsLoading] = useState(false)
  const [copiedId, setCopiedId] = useState<string | null>(null)

  const bottomRef = useRef<HTMLDivElement>(null)
  const textareaRef = useRef<HTMLTextAreaElement>(null)
  const prevStatusRef = useRef<string>('idle')
  const navGenRef = useRef<number>(0)
  const activeChatIdRef = useRef<string>('default')
  const pollInFlightRef = useRef<boolean>(false)

  const refreshChats = async () => {
    try {
      const res = await api.aiChats()
      setChats(res.chats)
    } catch {
      /* ignore */
    }
  }

  const fetchModels = async () => {
    setModelsLoading(true)
    try {
      const res = await api.aiModels()
      if (Array.isArray(res.models) && res.models.length > 0) {
        setRemoteModels(res.models)
      }
    } catch {
      /* ignore */
    } finally {
      setModelsLoading(false)
    }
  }

  const loadAll = async () => {
    try {
      const [chatRes, listRes, cfgRes] = await Promise.all([api.aiChat('latest'), api.aiChats(), api.aiConfig()])
      setChat(chatRes.chat)
      setChats(listRes.chats)
      setCfg(cfgRes.config)
      setApiFormat(cfgRes.config.api_format || 'openai_chat')
      setBaseUrl(cfgRes.config.base_url)
      setModel(cfgRes.config.model)
      setReasoningEffort(cfgRes.config.reasoning_effort || 'default')
      setCustomPrompt(cfgRes.config.custom_prompt)
      if (cfgRes.config.has_api_key || cfgRes.config.base_url.includes('127.0.0.1') || cfgRes.config.base_url.includes('localhost')) {
        void fetchModels()
      }
    } catch {
      /* ignore */
    }
  }

  useEffect(() => {
    void loadAll()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])

  // 运行中轮询对话状态，结束后刷新历史列表并在改动配置/路线时刷新 React Query
  useEffect(() => {
    activeChatIdRef.current = chat?.chat_id || 'default'
    if (!chat || chat.status !== 'running') {
      if (prevStatusRef.current === 'running') {
        void refreshChats()
        void qc.invalidateQueries({ queryKey: ['schedules'] })
        void qc.invalidateQueries({ queryKey: ['config'] })
        void qc.invalidateQueries({ queryKey: ['appearance'] })
        void qc.invalidateQueries({ queryKey: ['ui-preferences'] })
        void qc.invalidateQueries({ queryKey: ['special-kibo-alarm'] })
        void qc.invalidateQueries({ queryKey: ['gathering'] })
        void qc.invalidateQueries({ queryKey: ['discovery-reviews'] })
        if (chat?.routes_mutated_maps?.length) {
          for (const mid of chat.routes_mutated_maps) {
            void qc.invalidateQueries({ queryKey: ['routes', mid] })
          }
        }
      }
      prevStatusRef.current = chat?.status ?? 'idle'
      return
    }
    prevStatusRef.current = 'running'
    const pollingChatId = chat.chat_id
    const pollingGen = navGenRef.current
    let cancelled = false
    const timer = window.setInterval(async () => {
      if (cancelled || pollInFlightRef.current) return
      pollInFlightRef.current = true
      try {
        const res = await api.aiChat(pollingChatId)
        if (!cancelled && navGenRef.current === pollingGen && activeChatIdRef.current === pollingChatId) {
          setChat(res.chat)
        }
      } catch {
        /* ignore transient poll error */
      } finally {
        pollInFlightRef.current = false
      }
    }, 1200)
    return () => {
      cancelled = true
      window.clearInterval(timer)
    }
  }, [chat?.chat_id, chat?.status, chat?.routes_mutated_maps, qc])

  useEffect(() => {
    bottomRef.current?.scrollIntoView({ behavior: 'smooth' })
  }, [chat?.messages.length, chat?.current_action])

  const isRunning = chat?.status === 'running'
  const activeChatId = chat?.chat_id || 'default'

  const modelOptions = useMemo(() => {
    const set = new Set<string>()
    if (model.trim()) set.add(model.trim())
    for (const m of remoteModels) set.add(m)
    if (set.size <= 1) {
      for (const p of PRESETS) set.add(p.model)
    }
    return Array.from(set).map(m => ({ value: m, label: m }))
  }, [model, remoteModels])

  const handleQuickModelChange = async (nextModel: string) => {
    setModel(nextModel)
    try {
      const res = await api.saveAiConfig({ model: nextModel })
      setCfg(res.config)
    } catch {
      /* ignore */
    }
  }

  const handleQuickEffortChange = async (nextEffort: AiReasoningEffort) => {
    setReasoningEffort(nextEffort)
    try {
      const res = await api.saveAiConfig({ reasoning_effort: nextEffort })
      setCfg(res.config)
    } catch {
      /* ignore */
    }
  }

  const triggerCopy = async (id: string, text: string) => {
    const ok = await copyTextToClipboard(text)
    if (ok) {
      setCopiedId(id)
      window.setTimeout(() => setCopiedId(cur => (cur === id ? null : cur)), 1600)
    }
  }

  const copyConversation = async () => {
    const msgs = chat?.messages ?? []
    if (msgs.length === 0) return
    const md = msgs
      .map(m => {
        const header = m.role === 'user' ? '### 用户' : '### AI 助手'
        const toolsLine =
          m.role === 'assistant' && m.tools && m.tools.length > 0
            ? `\n> 工具：${m.tools.map(t => `${t.ok ? '✓' : '✗'} ${t.label}`).join(' | ')}\n`
            : ''
        return `${header}${toolsLine}\n${m.content || ''}`
      })
      .join('\n\n---\n\n')
    await triggerCopy('__all__', md)
  }

  const send = async (textOverride?: string) => {
    const content = (textOverride ?? input).trim()
    if (!content || isRunning) return
    setError('')
    setInput('')
    try {
      const res = await api.aiSend({
        message: content,
        chat_id: activeChatId,
        map_id: mapId,
        route_id: draftRouteId,
        model,
        reasoning_effort: reasoningEffort,
      })
      setChat(res.chat)
      void refreshChats()
    } catch (err) {
      const msg = err instanceof Error ? err.message : '发送失败'
      setError(msg)
      if (msg.includes('API Key')) setConfigOpen(true)
    }
  }

  const cancel = async () => {
    try {
      const res = await api.aiCancel(activeChatId)
      setChat(res.chat)
    } catch {
      /* ignore */
    }
  }

  const newChat = async () => {
    if (isRunning) return
    setError('')
    const gen = ++navGenRef.current
    try {
      const res = await api.aiNewChat()
      if (navGenRef.current !== gen) return
      activeChatIdRef.current = res.chat.chat_id
      setChat(res.chat)
      setChats(res.chats)
    } catch {
      /* ignore */
    }
  }

  const switchChat = async (chatId: string) => {
    setError('')
    setHistoryOpen(false)
    const gen = ++navGenRef.current
    try {
      const res = await api.aiChat(chatId)
      if (navGenRef.current !== gen) return
      activeChatIdRef.current = res.chat.chat_id
      setChat(res.chat)
    } catch {
      /* ignore */
    }
  }

  const deleteChat = async (chatId: string) => {
    const gen = ++navGenRef.current
    try {
      const res = await api.aiDeleteChat(chatId)
      setChats(res.chats)
      if (navGenRef.current === gen && chatId === activeChatIdRef.current) {
        activeChatIdRef.current = res.chat.chat_id
        setChat(res.chat)
      }
    } catch {
      /* ignore */
    }
  }

  const saveConfig = async (clearKey = false) => {
    setCfgSaving(true)
    setCfgMsg('')
    try {
      const res = await api.saveAiConfig({
        api_format: apiFormat,
        base_url: baseUrl,
        model,
        reasoning_effort: reasoningEffort,
        ...(apiKeyInput.trim() ? { api_key: apiKeyInput.trim() } : {}),
        ...(clearKey ? { clear_api_key: true } : {}),
        custom_prompt: customPrompt,
      })
      setCfg(res.config)
      setApiKeyInput('')
      setCfgMsg(clearKey ? '已清除 API Key' : '已保存（仅存本机，不随诊断包导出）')
      if (!clearKey) {
        void fetchModels()
        window.setTimeout(() => setConfigOpen(false), 600)
      }
    } catch (err) {
      setCfgMsg(err instanceof Error ? err.message : '保存失败')
    } finally {
      setCfgSaving(false)
    }
  }

  const messages = chat?.messages ?? []
  const formatLabel = FORMAT_OPTIONS.find(o => o.value === cfg?.api_format)?.label.split(' (')[0] ?? 'OpenAI Chat'

  return (
    <div className="flex h-full flex-col bg-background">
      {/* 极简顶栏 */}
      <header className="flex shrink-0 items-center justify-between gap-3 border-b px-6 py-3">
        <div className="flex min-w-0 items-center gap-2.5">
          <div className="grid size-8 shrink-0 place-items-center rounded-xl bg-primary/10 text-primary">
            <Bot className="size-4" />
          </div>
          <div className="min-w-0">
            <h1 className="truncate text-sm font-semibold">AI 助手</h1>
            <p className="truncate text-[11px] text-muted-foreground">
              {formatLabel} · {model || '未配置模型'}
              {' · '}
              {cfg?.has_api_key ? `Key ${cfg.api_key_masked}` : '请先配置 API Key'}
            </p>
          </div>
        </div>
        <div className="flex shrink-0 items-center gap-1.5">
          {messages.length > 0 && (
            <Button size="sm" variant="ghost" className="h-8 gap-1.5 text-xs" onClick={() => void copyConversation()}>
              {copiedId === '__all__' ? <Check className="size-3.5 text-emerald-500" /> : <Copy className="size-3.5" />}
              {copiedId === '__all__' ? '已复制' : '复制会话'}
            </Button>
          )}

          <Popover open={historyOpen} onOpenChange={setHistoryOpen}>
            <PopoverTrigger asChild>
              <Button size="sm" variant="ghost" className="h-8 gap-1.5 text-xs">
                <History className="size-3.5" />
                历史
                {chats.filter(c => c.message_count > 0).length > 0 && (
                  <span className="rounded bg-muted px-1 font-mono text-[10px]">
                    {chats.filter(c => c.message_count > 0).length}
                  </span>
                )}
              </Button>
            </PopoverTrigger>
            <PopoverContent align="end" className="w-72 p-2">
              <div className="mb-1.5 px-2 text-[11px] font-medium text-muted-foreground">历史会话（自动保存）</div>
              <div className="max-h-72 space-y-1 overflow-y-auto">
                {chats.map(c => (
                  <div
                    key={c.chat_id}
                    className={cn(
                      'group flex items-center gap-1 rounded-lg px-2 py-1.5 text-xs transition-colors',
                      c.chat_id === activeChatId ? 'bg-primary/10 font-medium text-primary' : 'hover:bg-muted',
                    )}
                  >
                    <button
                      type="button"
                      className="min-w-0 flex-1 truncate text-left"
                      onClick={() => void switchChat(c.chat_id)}
                    >
                      <div className="truncate">{c.title || '新对话'}</div>
                      <div className="text-[10px] font-normal text-muted-foreground">{c.message_count} 条消息</div>
                    </button>
                    <button
                      type="button"
                      aria-label="删除会话"
                      className="rounded p-1 text-muted-foreground opacity-60 hover:bg-destructive/10 hover:text-destructive hover:opacity-100"
                      onClick={() => void deleteChat(c.chat_id)}
                    >
                      <Trash2 className="size-3" />
                    </button>
                  </div>
                ))}
              </div>
            </PopoverContent>
          </Popover>

          <Button size="sm" variant="ghost" className="h-8 gap-1.5 text-xs" disabled={isRunning} onClick={() => void newChat()}>
            <Plus className="size-3.5" />
            新对话
          </Button>

          <Button size="sm" variant="outline" className="h-8 gap-1.5 text-xs" onClick={() => setConfigOpen(true)}>
            <KeyRound className="size-3.5" />
            API 配置
          </Button>
        </div>
      </header>

      {/* 对话主区 */}
      <div className="min-h-0 flex-1 overflow-y-auto px-6 py-6 select-text">
        <div className="mx-auto flex max-w-3xl flex-col gap-5">
          {messages.length === 0 ? (
            <div className="flex flex-col items-center justify-center py-14 text-center">
              <div className="mb-4 grid size-12 place-items-center rounded-2xl bg-primary/10 text-primary">
                <Bot className="size-6" />
              </div>
              <h2 className="text-base font-semibold">直接告诉我你想做什么</h2>
              <p className="mt-1.5 max-w-md text-xs leading-relaxed text-muted-foreground">
                我可以帮你汇总每日战报与漏扫补跑、管理定时跨图联跑、体检并调整 APAP 配置、对比官方新版路线差异、导出诊断包或修复卡点路线。
              </p>
              <div className="mt-6 grid w-full max-w-xl grid-cols-1 gap-2 sm:grid-cols-2">
                {SUGGESTIONS.map(text => (
                  <button
                    key={text}
                    type="button"
                    onClick={() => void send(text)}
                    className="rounded-xl border bg-card px-3.5 py-2.5 text-left text-xs leading-snug text-foreground transition-colors hover:border-primary/40 hover:bg-accent/50"
                  >
                    {text}
                  </button>
                ))}
              </div>
            </div>
          ) : (
            messages.map(m => (
              <div key={m.id} className={cn('group flex gap-3', m.role === 'user' ? 'justify-end' : 'justify-start')}>
                {m.role === 'assistant' && (
                  <div className="mt-0.5 grid size-7 shrink-0 place-items-center rounded-lg bg-primary/10 text-primary">
                    <Bot className="size-4" />
                  </div>
                )}
                <div className={cn('flex max-w-[85%] flex-col gap-1', m.role === 'user' ? 'items-end' : 'items-start')}>
                  <div
                    className={cn(
                      'w-full space-y-2 rounded-2xl px-4 py-2.5 text-sm leading-relaxed select-text',
                      m.role === 'user'
                        ? 'bg-primary text-primary-foreground'
                        : 'border bg-card text-foreground shadow-2xs',
                    )}
                  >
                    {m.role === 'assistant' && m.tools && m.tools.length > 0 && (
                      <div className="flex flex-wrap gap-1.5 pb-0.5">
                        {m.tools.map((t, i) => (
                          <span
                            key={i}
                            className={cn(
                              'inline-flex items-center gap-1 rounded-md px-2 py-0.5 text-[11px]',
                              t.ok ? 'bg-muted text-muted-foreground' : 'bg-destructive/10 text-destructive',
                            )}
                          >
                            {t.ok ? <CheckCircle2 className="size-3 text-emerald-500" /> : <AlertCircle className="size-3" />}
                            {t.label}
                          </span>
                        ))}
                      </div>
                    )}

                    {m.content ? (
                      <div className="whitespace-pre-wrap break-words select-text">{m.content}</div>
                    ) : m.pending ? (
                      <div className="inline-flex items-center gap-2 text-xs text-muted-foreground">
                        <Loader2 className="size-3.5 animate-spin text-primary" />
                        <span>{chat?.current_action || '正在思考…'}</span>
                      </div>
                    ) : null}

                    {m.pending && m.content && chat?.current_action && (
                      <div className="inline-flex items-center gap-1.5 pt-1 text-[11px] text-muted-foreground">
                        <Loader2 className="size-3 animate-spin text-primary" />
                        <span>{chat.current_action}</span>
                      </div>
                    )}
                  </div>

                  {m.content && !m.pending && (
                    <button
                      type="button"
                      onClick={() => void triggerCopy(m.id, m.content)}
                      className="inline-flex items-center gap-1 rounded px-1.5 py-0.5 text-[11px] text-muted-foreground opacity-70 transition-opacity hover:bg-muted hover:text-foreground hover:opacity-100"
                    >
                      {copiedId === m.id ? <Check className="size-3 text-emerald-500" /> : <Copy className="size-3" />}
                      {copiedId === m.id ? '已复制' : '复制'}
                    </button>
                  )}
                </div>
                {m.role === 'user' && (
                  <div className="mt-0.5 grid size-7 shrink-0 place-items-center rounded-lg bg-muted text-muted-foreground">
                    <User className="size-4" />
                  </div>
                )}
              </div>
            ))
          )}
          <div ref={bottomRef} />
        </div>
      </div>

      {/* 底部发送栏（内置模型与推理等级快速切换） */}
      <div className="shrink-0 border-t bg-background px-6 py-3.5">
        <div className="mx-auto max-w-3xl space-y-2">
          {error && (
            <div className="rounded-lg border border-destructive/30 bg-destructive/10 px-3 py-1.5 text-xs text-destructive select-text">
              {error}
            </div>
          )}
          <div className="rounded-2xl border bg-card p-2 shadow-xs focus-within:border-primary/50">
            <textarea
              ref={textareaRef}
              rows={2}
              value={input}
              disabled={isRunning}
              onChange={e => setInput(e.target.value)}
              onKeyDown={e => {
                if (e.key === 'Enter' && !e.shiftKey && !e.nativeEvent.isComposing) {
                  e.preventDefault()
                  void send()
                }
              }}
              placeholder="输入你的需求，比如：帮我检查弗里斯哪条路线卡了并修复…（Enter 发送，Shift+Enter 换行）"
              className="max-h-36 min-h-[44px] w-full resize-none bg-transparent px-2 py-1 text-sm outline-none placeholder:text-muted-foreground"
            />
            <div className="mt-1.5 flex flex-wrap items-center justify-between gap-2 border-t pt-2">
              <div className="flex flex-wrap items-center gap-1.5">
                <div className="flex items-center gap-1">
                  <Select
                    aria-label="选择模型"
                    className="h-7 w-44 font-mono text-[11px]"
                    value={model}
                    disabled={isRunning}
                    onValueChange={v => void handleQuickModelChange(v)}
                    options={modelOptions}
                  />
                  <Button
                    size="icon-sm"
                    variant="ghost"
                    className="size-7"
                    title="从当前接口拉取可用模型列表"
                    aria-label="刷新模型列表"
                    disabled={modelsLoading || isRunning}
                    onClick={() => void fetchModels()}
                  >
                    <RefreshCw className={cn('size-3', modelsLoading && 'animate-spin')} />
                  </Button>
                </div>
                <Select
                  aria-label="推理等级"
                  className="h-7 w-28 text-[11px]"
                  value={reasoningEffort}
                  disabled={isRunning}
                  onValueChange={v => void handleQuickEffortChange(v as AiReasoningEffort)}
                  options={REASONING_OPTIONS}
                />
              </div>

              <div className="flex items-center gap-2">
                {chat && (chat.usage.total_tokens > 0 || (chat.compaction_count ?? 0) > 0) && (
                  <span className="font-mono text-[11px] text-muted-foreground">
                    {chat.usage.total_tokens > 0 ? `Tokens ${chat.usage.total_tokens}` : ''}
                    {(chat.compaction_count ?? 0) > 0
                      ? `${chat.usage.total_tokens > 0 ? ' · ' : ''}已压缩 ${chat.compaction_count} 次`
                      : ''}
                  </span>
                )}
                {isRunning ? (
                  <Button size="icon" variant="destructive" className="size-8 shrink-0 rounded-xl" aria-label="停止" onClick={() => void cancel()}>
                    <Square className="size-3.5" />
                  </Button>
                ) : (
                  <Button size="icon" className="size-8 shrink-0 rounded-xl" aria-label="发送" disabled={!input.trim()} onClick={() => void send()}>
                    <Send className="size-3.5" />
                  </Button>
                )}
              </div>
            </div>
          </div>
        </div>
      </div>

      {/* 极简 API 配置弹窗 */}
      {configOpen && (
        <div className="fixed inset-0 z-[900] flex items-center justify-center bg-black/45 p-4 backdrop-blur-[2px]">
          <div role="dialog" aria-label="AI 接口配置" className="w-full max-w-lg rounded-2xl border bg-background p-5 shadow-2xl">
            <div className="mb-4 flex items-center justify-between">
              <h2 className="text-sm font-semibold">AI 接口配置</h2>
              <Button size="icon-sm" variant="ghost" aria-label="关闭" onClick={() => setConfigOpen(false)}>
                <X className="size-4" />
              </Button>
            </div>
            <div className="space-y-3 text-xs">
              <div className="flex flex-wrap gap-1.5">
                {PRESETS.map(p => (
                  <Button
                    key={p.label}
                    size="sm"
                    variant="outline"
                    className="h-7 text-xs"
                    onClick={() => {
                      setApiFormat(p.api_format)
                      setBaseUrl(p.base_url)
                      setModel(p.model)
                    }}
                  >
                    {p.label}
                  </Button>
                ))}
              </div>
              <div className="space-y-1">
                <span className="font-medium">上游协议格式</span>
                <Select
                  aria-label="上游协议格式"
                  className="h-8 w-full text-xs"
                  value={apiFormat}
                  onValueChange={v => setApiFormat(v as AiApiFormat)}
                  options={FORMAT_OPTIONS}
                />
              </div>
              <label className="block space-y-1">
                <span className="font-medium">Base URL（支持裸域名，自动补全 /v1）</span>
                <Input className="h-8 font-mono text-xs" value={baseUrl} onChange={e => setBaseUrl(e.target.value)} />
              </label>
              <label className="block space-y-1">
                <span className="font-medium">模型 (Model，可直接手填任意模型名)</span>
                <Input className="h-8 font-mono text-xs" value={model} onChange={e => setModel(e.target.value)} />
              </label>
              <label className="block space-y-1">
                <span className="font-medium">
                  API Key
                  {cfg?.has_api_key && <span className="ml-2 font-mono text-[11px] text-emerald-600">已保存：{cfg.api_key_masked}</span>}
                </span>
                <Input
                  type="password"
                  className="h-8 font-mono text-xs"
                  placeholder={cfg?.has_api_key ? '留空保持原 Key；输入新 Key 覆盖' : 'sk-...'}
                  value={apiKeyInput}
                  onChange={e => setApiKeyInput(e.target.value)}
                />
              </label>
              <label className="block space-y-1">
                <span className="font-medium">补充提示词（可选）</span>
                <textarea
                  rows={3}
                  className="w-full rounded-lg border bg-background p-2 text-xs outline-none focus:ring-2 focus:ring-ring"
                  placeholder="可附加你偏好的修复策略，例如：全部用 stop 悬停模式、修完顺便帮我实飞验证。"
                  value={customPrompt}
                  onChange={e => setCustomPrompt(e.target.value)}
                />
              </label>
              <div className="flex items-center justify-between pt-1">
                <span className="text-[11px] text-muted-foreground">{cfgMsg}</span>
                <div className="flex gap-2">
                  {cfg?.has_api_key && (
                    <Button size="sm" variant="ghost" className="h-8 text-xs text-destructive" disabled={cfgSaving} onClick={() => void saveConfig(true)}>
                      清除 Key
                    </Button>
                  )}
                  <Button size="sm" className="h-8 px-4 text-xs" disabled={cfgSaving} onClick={() => void saveConfig(false)}>
                    保存
                  </Button>
                </div>
              </div>
            </div>
          </div>
        </div>
      )}
    </div>
  )
}
