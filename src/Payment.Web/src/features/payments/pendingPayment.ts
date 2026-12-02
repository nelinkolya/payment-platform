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
 * - Key-aware: an answer only ever saves or clears its own key's entry, so a late answer to an earlier request
 *   can neither erase nor replace a newer one.
 * - Kept in sessionStorage: it survives navigation and a reload of the tab.
 * - The server remembers a completed key for 24 hours (docs/api-contracts/idempotency.md); after that a retry
 *   would be a new payment. An older request is no longer sent: the operator checks the payments list and
 *   dismisses it. The age is checked at the moment of sending, not only when a page renders.
 */
export interface PendingPayment {
  input: CreatePaymentInput
  savedAt: number
  /** Found too old when sending: from then on the page offers only the check-and-dismiss notice. */
  expired?: boolean
}

/** Below the server's 24 hours, with a margin for clock differences and a retry in flight. */
export const PENDING_PAYMENT_MAX_AGE_MS = 23 * 60 * 60 * 1000

const isTooOld = (entry: PendingPayment, now: number) =>
  entry.expired === true || now - entry.savedAt > PENDING_PAYMENT_MAX_AGE_MS

interface PendingPaymentState {
  byPartner: Record<string, PendingPayment>
}

export const usePendingPaymentStore = create<PendingPaymentState>()(
  persist(() => ({ byPartner: {} }) as PendingPaymentState, {
    name: 'payment-platform.pending-payment',
    version: 1,
    storage: createJSONStorage(() => sessionStorage),
    migrate: (persisted, version) => {
      // Version 0 held one slot for all partners: keep its request, but with an unknown age it is not
      // retried; the operator checks the list and dismisses it.
      const old = persisted as { pending?: { partner: string; input: CreatePaymentInput } | null }
      if (version === 0 && old.pending)
        return { byPartner: { [old.pending.partner]: { input: old.pending.input, savedAt: 0 } } }
      return { byPartner: {} }
    },
  }),
)

function write(partner: string, entry: PendingPayment | null) {
  try {
    usePendingPaymentStore.setState((s) => {
      const byPartner = { ...s.byPartner }
      if (entry) byPartner[partner] = entry
      else delete byPartner[partner]
      return { byPartner }
    })
  } catch {
    // Storage refused (quota, private mode): the state is still updated in memory for this tab.
  }
}

/** What the payment dialog reports about its request; every call names the request (and so its key). */
export interface PendingPaymentTracker {
  /**
   * About to send `input`: saves it first. Refuses when another request is still unresolved (its key must not
   * be lost) or when this one is too old to retry safely.
   */
  begin: (input: CreatePaymentInput) => 'ok' | 'other-pending' | 'too-old'
  /** The outcome is unknown: keep it, unless the slot now belongs to another request. */
  keep: (input: CreatePaymentInput) => void
  /** A definite answer: forget it, unless the slot now belongs to another request. */
  resolve: (input: CreatePaymentInput) => void
  /** The last moment any attempt of this request may be sent (epoch ms), or undefined if not tracked. */
  sendBefore: (input: CreatePaymentInput) => number | undefined
  /** An attempt was refused locally as too old: the page switches to check-and-dismiss. */
  expire: (input: CreatePaymentInput) => void
}

export interface PendingPaymentHandle extends PendingPaymentTracker {
  /** The current partner's request that can still be retried safely, or null. */
  unresolved: CreatePaymentInput | null
  /** A request too old to retry safely: shown so the operator checks the list, then dismisses it. */
  expired: PendingPayment | null
  dismiss: () => void
}

export function usePendingPayment(): PendingPaymentHandle {
  const partner = useIdentityStore((s) => s.identity?.partner)
  const entry = usePendingPaymentStore((s) => (partner ? s.byPartner[partner] : undefined))
  // "Now" for rendering, as of when the page opened (render stays pure). Sending checks the real clock.
  const [openedAt] = useState(() => Date.now())
  const expired = entry !== undefined && isTooOld(entry, openedAt)
  const current = () => (partner ? usePendingPaymentStore.getState().byPartner[partner] : undefined)
  const sameKey = (e: PendingPayment | undefined, input: CreatePaymentInput) =>
    e?.input.idempotencyKey === input.idempotencyKey

  return {
    unresolved: entry && !expired ? entry.input : null,
    expired: entry && expired ? entry : null,
    begin: (input) => {
      // No partner means no identity, and the request itself would be refused: nothing to keep.
      if (!partner) return 'ok'
      const e = current()
      if (e && !sameKey(e, input)) return 'other-pending'
      if (e && isTooOld(e, Date.now())) {
        // Marked, so the page (whose own clock is its opening time) switches to check-and-dismiss.
        write(partner, { ...e, expired: true })
        return 'too-old'
      }
      write(partner, { input, savedAt: e?.savedAt ?? Date.now() })
      return 'ok'
    },
    keep: (input) => {
      // Only an entry that is still there: begin saved it before sending, so a missing one was resolved
      // meanwhile (a late answer must not bring it back, with a fresh age).
      const e = current()
      if (partner && e && sameKey(e, input)) write(partner, e)
    },
    resolve: (input) => {
      if (partner && sameKey(current(), input)) write(partner, null)
    },
    sendBefore: (input) => {
      const e = current()
      return e && sameKey(e, input) ? e.savedAt + PENDING_PAYMENT_MAX_AGE_MS : undefined
    },
    expire: (input) => {
      const e = current()
      if (partner && e && sameKey(e, input)) write(partner, { ...e, expired: true })
    },
    dismiss: () => {
      if (partner) write(partner, null)
    },
  }
}

/** Tests only: forget pending requests between tests. */
export function resetPendingPayment() {
  usePendingPaymentStore.setState({ byPartner: {} })
}
