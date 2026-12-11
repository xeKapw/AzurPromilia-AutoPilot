import { AlertTriangle, X } from 'lucide-react'
import { useState } from 'react'
import { useUi } from '@/stores/ui'

type NoticePage = 'gathering' | 'farm' | 'shinylab' | 'eggthief'

const NOTICE_CONFIG: Record<NoticePage, { storageKey: string; text: string }> = {
  gathering: {
    storageKey: 'apap.preview-notice.gathering',
    text: '该功能模块尚未开发完成，仅供预览',
  },
  farm: {
    storageKey: 'apap.test-notice.farm',
    text: '该功能模块尚未开发完成，仅供测试',
  },
  shinylab: {
    storageKey: 'apap.test-notice.shinylab',
    text: '该功能模块尚未开发完成，仅供测试',
  },
  eggthief: {
    storageKey: 'apap.test-notice.eggthief',
    text: '该功能模块尚未开发完成，仅供测试',
  },
}

const readDismissed = (page: NoticePage) => {
  try {
    return window.localStorage.getItem(NOTICE_CONFIG[page].storageKey) === '1'
  } catch {
    return false
  }
}

export function PreviewNotice() {
  const page = useUi((s) => s.page)
  const active: NoticePage | null = page in NOTICE_CONFIG ? (page as NoticePage) : null
  const [dismissed, setDismissed] = useState<Record<NoticePage, boolean>>(() => ({
    gathering: readDismissed('gathering'),
    farm: readDismissed('farm'),
    shinylab: readDismissed('shinylab'),
    eggthief: readDismissed('eggthief'),
  }))
  if (!active || dismissed[active]) return null
  const close = () => {
    setDismissed((prev) => ({ ...prev, [active]: true }))
    try {
      window.localStorage.setItem(NOTICE_CONFIG[active].storageKey, '1')
    } catch {
      // ignore quota / private mode errors
    }
  }
  return (
    <div
      role="status"
      className="flex min-h-10 min-w-0 max-w-full items-center gap-2 rounded-full border border-amber-400 bg-amber-100 px-4 py-1.5 text-sm text-amber-900 shadow-[0_2px_12px_-2px_rgb(0_0_0/0.18)] backdrop-blur-md dark:border-amber-700 dark:bg-amber-950 dark:text-amber-200"
    >
      <AlertTriangle className="size-4 shrink-0" />
      <span className="min-w-0 break-words">{NOTICE_CONFIG[active].text}</span>
      <button
        type="button"
        aria-label="关闭预览提示"
        onClick={close}
        className="flex size-5 shrink-0 cursor-pointer items-center justify-center rounded-full transition-colors hover:bg-amber-200 focus-visible:ring-[3px] focus-visible:ring-ring focus-visible:outline-none dark:hover:bg-amber-800"
      >
        <X className="size-4" />
      </button>
    </div>
  )
}