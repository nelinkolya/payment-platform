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

/**
 * Subscribes the calling query hook to the connection state, so it re-renders when the connection drops or
 * comes back, and TanStack Query recomputes refetchInterval then. Reading the store without subscribing inside
 * the refetchInterval callback would keep an interval computed while live (false) after the connection is
 * gone: no live updates and no polling either.
 */
export function useLive(): boolean {
  return useLiveStore((s) => s.connected)
}

/** Poll only while live updates are not arriving. */
export function pollUnless(live: boolean, intervalMs: number): number | false {
  return live ? false : intervalMs
}
