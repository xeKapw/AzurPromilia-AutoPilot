import { create } from 'zustand'
import type { Snapshot } from '@/lib/types'

/** 引擎实时状态：只由 WebSocket（useEngineStream）写入，组件只读。 */
interface EngineState {
  connected: boolean
  snapshot: Snapshot
  lastRun: Snapshot | null
  bootStage: string
  bootError: string
  /** 收到 snapshot 时的本地时间，用于在两次推送之间本地推算 elapsed */
  receivedAt: number
  setConnected: (v: boolean) => void
  setSnapshot: (s: Snapshot) => void
  setBoot: (stage: string, error: string) => void
}

const EMPTY: Snapshot = {
  phase: '连接中',
  running: false,
  paused: false,
  enabled: false,
  info: {},
  elapsed: 0,
  boot_error: '',
}

export const useEngine = create<EngineState>((set) => ({
  connected: false,
  snapshot: EMPTY,
  lastRun: null,
  bootStage: '',
  bootError: '',
  receivedAt: 0,
  setConnected: (connected) => set({ connected }),
  setSnapshot: (snapshot) =>
    set((state) => ({
      snapshot,
      receivedAt: performance.now(),
      lastRun: snapshot.enabled || snapshot.running || snapshot.paused ? snapshot : state.lastRun,
    })),
  setBoot: (bootStage, bootError) => set({ bootStage, bootError }),
}))
