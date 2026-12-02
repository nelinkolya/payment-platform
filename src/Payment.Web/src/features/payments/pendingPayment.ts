import { create } from 'zustand'
import { createJSONStorage, persist } from 'zustand/middleware'
import { useIdentityStore } from '../../identity/identityStore'
import type { CreatePaymentInput } from './api'

/**
 * The payment request whose outcome is unknown (network failure, 5xx, 408, 429), with its idempotency key.
 * Client state, not server state: it is the operator's intent, which the server may or may not have seen.
 *
 * One per partner (keys are partner-scoped), shared by every page that creates payments: a request left
 * unresolved on an obligation's page must turn "New payment" on the payments page into "Resume payment" too,
 * or the same intent could be sent again under a new key and create a second payment. Kept in sessionStorage
 * so it also survives navigation and a reload of the tab.
 */
interface PendingPaymentState {
  pending: { partner: string; input: CreatePaymentInput } | null
  setPending: (pending: { partner: string; input: CreatePaymentInput } | null) => void
}

const usePendingPaymentStore = create<PendingPaymentState>()(
  persist(
    (set) => ({
      pending: null,
      setPending: (pending) => set({ pending }),
    }),
    {
      name: 'payment-platform.pending-payment',
      storage: createJSONStorage(() => sessionStorage),
    },
  ),
)

/** The current partner's unresolved payment request, and a setter (null once it is resolved). */
export function usePendingPayment(): [
  CreatePaymentInput | null,
  (input: CreatePaymentInput | null) => void,
] {
  const partner = useIdentityStore((s) => s.identity?.partner)
  const pending = usePendingPaymentStore((s) => s.pending)
  const setPending = usePendingPaymentStore((s) => s.setPending)
  const current = pending && pending.partner === partner ? pending.input : null
  const set = (input: CreatePaymentInput | null) => {
    if (input) {
      if (partner) setPending({ partner, input })
    } else if (current) setPending(null)
  }
  return [current, set]
}

/** Tests only: forget the pending request between tests. */
export function resetPendingPayment() {
  usePendingPaymentStore.setState({ pending: null })
}
