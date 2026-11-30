import { useQuery } from '@tanstack/react-query'
import { apiRequest, type Paged } from '../../api/client'
import { useIdentityStore } from '../../identity/identityStore'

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

/** Keys include the partner: switching partner must never show the previous partner's cache. */
export const obligationKeys = {
  all: (partner: string) => ['obligations', partner] as const,
  active: (partner: string) => [...obligationKeys.all(partner), 'active'] as const,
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
