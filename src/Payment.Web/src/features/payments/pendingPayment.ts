import { useState } from 'react'
import { create } from 'zustand'
import { createJSONStorage, persist } from 'zustand/middleware'
import { useIdentityStore } from '../../identity/identityStore'
import type { CreatePaymentInput } from './api'

/**
 * A payment request whose outcome is not known, with its idempotency key. Client state, not server state: it
 * is the operator's intent, which the server may or may not have acted on.
 *
 * - Saved before the request is sent and cleared on a definite answer (created or refused), so a reload or a
 *   closed tab in the middle of the request cannot lose the key.
 * - One per partner (keys are partner-scoped), shared by every page that creates payments: while it exists
 *   "New payment" becomes "Resume payment", or the same intent could be sent again under a new key and create
 *   a second payment.
 * - Kept in sessionStorage: it survives navigation and a reload of the tab.
 * - The server remembers a completed key for 24 hours (docs/api-contracts/idempotency.md); after that a retry
 *   would be a new payment. An older request is therefore no longer offered for retry: the operator checks the
 *   payments list and dismisses it.
 */
export interface PendingPayment {
  input: CreatePaymentInput
  savedAt: number
}

/** Below the server's 24 hours, with a margin for clock differences and a retry in flight. */
export const PENDING_PAYMENT_MAX_AGE_MS = 23 * 60 * 60 * 1000

interface PendingPaymentState {
  byPartner: Record<string, PendingPayment>
  save: (partner: string, input: CreatePaymentInput) => void
  clear: (partner: string) => void
}

export const usePendingPaymentStore = create<PendingPaymentState>()(
  persist(
    (set) => ({
      byPartner: {},
      // The age counts from the first attempt under the key: retries of the same request keep it.
      save: (partner, input) =>
        set((s) => {
          const existing = s.byPartner[partner]
          const savedAt =
            existing?.input.idempotencyKey === input.idempotencyKey ? existing.savedAt : Date.now()
          return { byPartner: { ...s.byPartner, [partner]: { input, savedAt } } }
        }),
      clear: (partner) =>
        set((s) => {
          const rest = { ...s.byPartner }
          delete rest[partner]
          return { byPartner: rest }
        }),
    }),
    {
      name: 'payment-platform.pending-payment',
      version: 1,
      storage: createJSONStorage(() => sessionStorage),
      // A stored shape from another version is not trusted: dropping it is safer than retrying a guess.
      migrate: () => ({ byPartner: {} }),
    },
  ),
)

export interface PendingPaymentHandle {
  /** The current partner's request that can still be retried safely, or null. */
  unresolved: CreatePaymentInput | null
  /** A request too old to retry safely: shown so the operator checks the list, then dismisses it. */
  expired: PendingPayment | null
  /** For the dialog: the request about to be sent or still unresolved, or null once it is resolved. */
  set: (input: CreatePaymentInput | null) => void
  dismiss: () => void
}

export function usePendingPayment(): PendingPaymentHandle {
  const partner = useIdentityStore((s) => s.identity?.partner)
  const entry = usePendingPaymentStore((s) => (partner ? s.byPartner[partner] : undefined))
  const save = usePendingPaymentStore((s) => s.save)
  const clear = usePendingPaymentStore((s) => s.clear)
  // "Now" as of when the page opened (render stays pure): an hours-long threshold needs no ticking clock.
  const [openedAt] = useState(() => Date.now())
  const isExpired = entry !== undefined && openedAt - entry.savedAt > PENDING_PAYMENT_MAX_AGE_MS
  return {
    unresolved: entry && !isExpired ? entry.input : null,
    expired: entry && isExpired ? entry : null,
    set: (input) => {
      // No partner means no identity: nothing can be sent, so there is nothing to keep.
      if (!partner) return
      if (input) save(partner, input)
      else clear(partner)
    },
    dismiss: () => {
      if (partner) clear(partner)
    },
  }
}

/** Tests only: forget pending requests between tests. */
export function resetPendingPayment() {
  usePendingPaymentStore.setState({ byPartner: {} })
}
