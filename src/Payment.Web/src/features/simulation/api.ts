import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiRequest } from '../../api/client'

/** MockPaymentProvider's runtime simulation settings (docs/api-contracts/mock-provider.md). */
export interface SimulationSettings {
  latencyMs: number
  failNextRequests: number
  failureRate: number
  failureStatusCode: number
  retryAfterSeconds: number | null
  timeoutNextRequests: number
  timeoutMode: 'beforeProcessing' | 'afterCharge'
  hangMs: number
  processingDelayMs: number
  declineCents: number
  duplicateWebhooks: number
  outOfOrderWebhooks: boolean
}

export interface SimulationStats {
  paymentRequests: number
  failed: number
  timedOut: number
  replayed: number
}

export interface SimulationView {
  settings: SimulationSettings
  stats: SimulationStats
}

/** The provider is reached through the dev proxy: /provider/* → MockPaymentProvider. */
const BASE = '/provider/simulation'

/** Not partner-scoped: the simulator is one global piece of server state. */
export const simulationKeys = {
  all: ['simulation'] as const,
}

export function useSimulation() {
  return useQuery({
    queryKey: simulationKeys.all,
    queryFn: ({ signal }) => apiRequest<SimulationView>(`${BASE}/settings`, { signal }),
    // Counters move while payments are made in another tab.
    refetchInterval: 2000,
  })
}

export function useUpdateSimulation() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (settings: SimulationSettings) =>
      apiRequest<SimulationView>(`${BASE}/settings`, {
        method: 'PUT',
        json: JSON.stringify(settings),
      }),
    // The response is the new server state: write it to the cache instead of refetching. Cancel a poll
    // that is already in flight first, or its older answer could land after this one.
    onSuccess: async (view) => {
      await queryClient.cancelQueries({ queryKey: simulationKeys.all })
      queryClient.setQueryData(simulationKeys.all, view)
    },
  })
}

export function useResetSimulation() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: () => apiRequest<SimulationView>(`${BASE}/reset`, { method: 'POST' }),
    onSuccess: async (view) => {
      await queryClient.cancelQueries({ queryKey: simulationKeys.all })
      queryClient.setQueryData(simulationKeys.all, view)
    },
  })
}
