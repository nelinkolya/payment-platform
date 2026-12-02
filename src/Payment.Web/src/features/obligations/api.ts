import { useQuery } from '@tanstack/react-query'
import { apiRequest, type Paged } from '../../api/client'
import { useIdentityStore } from '../../identity/identityStore'
import { pollUnless, useLive } from '../../live/liveStore'

/** While payments on an obligation are in flight and live updates are down, its page asks again this often. */
const RESERVED_POLL_MS = 2000

export interface Obligation {
  id: number
  reference: string
  customerId: number
  customerName: string
  status: 'Active' | 'PaidOff'
  principalAmount: number
  outstandingAmount: number
  reservedAmount: number
  availableAmount: number
  currency: string
}

/**
 * Keys include the partner: switching partner must never show the previous partner's cache.
 * Everything about an obligation (its schedule too) sits under `all(partner)`, so invalidating that prefix
 * after a payment refreshes balances and the schedule an early repayment trims.
 */
export const obligationKeys = {
  all: (partner: string) => ['obligations', partner] as const,
  active: (partner: string) => [...obligationKeys.all(partner), 'active'] as const,
  list: (partner: string) => [...obligationKeys.all(partner), 'list'] as const,
  detail: (partner: string, id: number) => [...obligationKeys.all(partner), 'detail', id] as const,
}

export function useActiveObligations(enabled = true) {
  const partner = useIdentityStore((s) => s.identity?.partner)
  return useQuery({
    queryKey: obligationKeys.active(partner ?? ''),
    queryFn: ({ signal }) =>
      apiRequest<Paged<Obligation>>('/api/obligations?status=Active&pageSize=100', { signal }),
    enabled: enabled && partner !== undefined,
  })
}

/** Every obligation of the partner, active and paid off (the seed and tests stay well under 100). */
export function useObligations() {
  const partner = useIdentityStore((s) => s.identity?.partner)
  return useQuery({
    queryKey: obligationKeys.list(partner ?? ''),
    queryFn: ({ signal }) =>
      apiRequest<Paged<Obligation>>('/api/obligations?pageSize=100', { signal }),
    enabled: partner !== undefined,
  })
}

export function useObligation(id: number) {
  const partner = useIdentityStore((s) => s.identity?.partner)
  const live = useLive()
  return useQuery({
    queryKey: obligationKeys.detail(partner ?? '', id),
    queryFn: ({ signal }) => apiRequest<Obligation>(`/api/obligations/${id}`, { signal }),
    enabled: partner !== undefined && Number.isInteger(id),
    // Payments settle in the background (webhooks): opening the page always asks the server again,
    // showing the cached version meanwhile. Live updates (ADR 0018) refresh it on settlement; without them,
    // something reserved means a payment is in flight, so the page polls until it settles.
    staleTime: 0,
    refetchInterval: (query) =>
      (query.state.data?.reservedAmount ?? 0) > 0 ? pollUnless(live, RESERVED_POLL_MS) : false,
  })
}
