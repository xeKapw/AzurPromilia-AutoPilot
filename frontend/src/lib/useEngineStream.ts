import { useEffect } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { isTaskActive } from './patrol-state'
import { refreshLiveData } from './queries'
import { wsUrl } from './api'
import type { ServerEvent } from './types'
import { useEngine } from '@/stores/engine'

/** 连接 /api/ws，把引擎事件写进 useEngine；断线指数退避重连（最长 5s）。 */
export function useEngineStream() {
  const qc = useQueryClient()
  useEffect(() => {
    let socket: WebSocket | null = null
    let retry = 0
    let timer: number | undefined
    let disposed = false
    const { setConnected, setSnapshot, setBoot } = useEngine.getState()

    const connect = () => {
      socket = new WebSocket(wsUrl())
      socket.onopen = () => {
        retry = 0
        setConnected(true)
        refreshLiveData(qc)
      }
      socket.onmessage = (ev) => {
        let msg: ServerEvent
        try {
          msg = JSON.parse(ev.data)
        } catch {
          return
        }
        if (msg.type === 'state') {
          const wasActive = isTaskActive(useEngine.getState().snapshot)
          setSnapshot(msg.data)
          if (wasActive !== isTaskActive(msg.data)) refreshLiveData(qc)
        } else if (msg.type === 'boot') setBoot(msg.stage, msg.error)
      }
      socket.onclose = () => {
        setConnected(false)
        if (disposed) return
        timer = window.setTimeout(connect, Math.min(5000, 300 * 2 ** retry++))
      }
    }
    connect()
    return () => {
      disposed = true
      window.clearTimeout(timer)
      socket?.close()
    }
  }, [qc])
}
