import { create } from 'zustand'
import { createJSONStorage, persist } from 'zustand/middleware'

/**
 * Who the dashboard acts as (spec §5): a simulated partner/operator pair, sent as
 * X-Partner-Id / X-Operator-Id on every request.
 *
 * Global client state, so it lives in a small store (persisted to localStorage), not in
 * TanStack Query. Server data never goes in here.
 */
export interface Identity {
  partner: string
  operator: string
}

interface IdentityState {
  identity: Identity | null
  setIdentity: (identity: Identity) => void
}

export const useIdentityStore = create<IdentityState>()(
  persist(
    (set) => ({
      identity: null,
      setIdentity: (identity) => set({ identity }),
    }),
    {
      name: 'payment-platform.identity',
      storage: createJSONStorage(() => localStorage),
    },
  ),
)

/** For non-React code (the fetch wrapper). */
export function currentIdentity(): Identity | null {
  return useIdentityStore.getState().identity
}
