import { useQuery } from '@tanstack/react-query'
import { getText } from '../../api/client'

export const systemKeys = {
  all: ['system'] as const,
  health: () => [...systemKeys.all, 'health'] as const,
}

/** Readiness of Payment.Api: it is ready only when its database is reachable. */
export function useApiHealth() {
  return useQuery({
    queryKey: systemKeys.health(),
    queryFn: ({ signal }) => getText('/health/ready', signal),
    refetchInterval: 15_000,
    retry: false,
  })
}
