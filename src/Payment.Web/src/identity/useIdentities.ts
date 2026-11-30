import { useQuery } from '@tanstack/react-query'
import { apiRequest } from '../api/client'

export interface OperatorIdentity {
  code: string
  name: string
}

export interface PartnerIdentity {
  code: string
  name: string
  operators: OperatorIdentity[]
}

export const identityKeys = {
  all: ['identities'] as const,
}

/** The simulated partners/operators available in the switcher. Rarely changes: cached for long. */
export function useIdentities() {
  return useQuery({
    queryKey: identityKeys.all,
    queryFn: ({ signal }) => apiRequest<PartnerIdentity[]>('/api/identities', { signal }),
    staleTime: Infinity,
  })
}
