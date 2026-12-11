import { AlertTriangle, X } from 'lucide-react'
import { useState } from 'react'
import { useUi } from '@/stores/ui'

/** 采集 / 刷怪刷闪为预览模块，关闭状态按页面分别记忆。 */
const STORAGE_PREFIX = 'apap.preview-notice.'

type PreviewPage = 'gathering' | 'farm'

const readDismissed = (page: PreviewPage) => {
  try {
    return window.localStorage.getItem(`${STORAGE_PREFIX}${page}`) === '1'
  } catch {
    return false
  }
}

export function PreviewNotice() {
  const page = useUi((s) => s.page)
  const active = page === 'gathering' || page === 'farm' ? page : null
  const [dismissed, setDismissed] = useState<Record<PreviewPage, boolean>>(() => ({
    gathering: readDismissed('gathering'),
    farm: readDismissed('farm'),
  }))
  if (!active || dismissed[active]) return null
  const close = () => {
    setDismissed((prev) => ({ ...prev, [active]: true }))
    try {
      window.localStorage.setItem(`${STORAGE_PREFIX}${active}`, '1')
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
      <span className="min-w-0 break-words">该功能模块尚未开发完成，仅供预览</span>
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