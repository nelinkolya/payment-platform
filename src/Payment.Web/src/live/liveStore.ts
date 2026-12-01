import { create } from 'zustand'

/**
 * Whether the live-updates connection is up (ADR 0018). Client state, not server state: it says how fresh the
 * cache can be kept. While it is down the queries fall back to polling.
 */
interface LiveState {
  connected: boolean
  setConnected: (connected: boolean) => void
}

export const useLiveStore = create<LiveState>()((set) => ({
  connected: false,
  setConnected: (connected) => set({ connected }),
}))

/** For refetchInterval callbacks: poll only while live updates are not arriving. */
export function pollUnlessLive(intervalMs: number): number | false {
  return useLiveStore.getState().connected ? false : intervalMs
}
