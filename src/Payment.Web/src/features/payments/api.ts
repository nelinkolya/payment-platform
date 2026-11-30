import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { useEffect } from 'react'
import { apiRequest, type Paged } from '../../api/client'
import { useIdentityStore } from '../../identity/identityStore'
import { obligationKeys } from '../obligations/api'

export const paymentStatuses = ['Reserved', 'Processing', 'Unknown', 'Succeeded', 'Failed'] as const
export type PaymentStatus = (typeof paymentStatuses)[number]

export function isFinal(status: PaymentStatus): boolean {
  return status === 'Succeeded' || status === 'Failed'
}

export interface Payment {
  id: string
  status: PaymentStatus
  amount: number
  currency: string
  obligationId: number
  obligationReference: string
  customerId: number
  customerName: string
  createdBy: string
  providerPaymentId: string | null
  failureReason: string | null
  createdAt: string
  updatedAt: string
}

export interface PaymentFilters {
  status: PaymentStatus | undefined
  page: number
  pageSize: number
}

/**
 * Query key factory. The partner is part of every key, so each partner has its own cache entries.
 * `lists(partner)` is the prefix invalidated after a mutation; `list(...)` is one filtered page.
 */
export const paymentKeys = {
  all: (partner: string) => ['payments', partner] as const,
  lists: (partner: string) => [...paymentKeys.all(partner), 'list'] as const,
  list: (partner: string, filters: PaymentFilters) =>
    [...paymentKeys.lists(partner), filters] as const,
  details: (partner: string) => [...paymentKeys.all(partner), 'detail'] as const,
  detail: (partner: string, id: string) => [...paymentKeys.details(partner), id] as const,
}

/** While any payment on the page is still in flight, poll for its result (SignalR replaces this in phase 6). */
export const IN_FLIGHT_POLL_MS = 2000

export function usePayments(filters: PaymentFilters) {
  const partner = useIdentityStore((s) => s.identity?.partner)
  return useQuery({
    queryKey: paymentKeys.list(partner ?? '', filters),
    queryFn: ({ signal }) => {
      const params = new URLSearchParams({
        page: String(filters.page),
        pageSize: String(filters.pageSize),
      })
      if (filters.status) params.set('status', filters.status)
      return apiRequest<Paged<Payment>>(`/api/payments?${params}`, { signal })
    },
    enabled: partner !== undefined,
    // Keep showing the current page while the next page or filter loads, instead of flashing a
    // spinner — but only for the same partner. Showing another partner's rows, even briefly, is a leak.
    placeholderData: (previous, previousQuery) =>
      previousQuery?.queryKey[1] === partner ? previous : undefined,
    refetchInterval: (query) =>
      query.state.data?.items.some((p) => !isFinal(p.status)) ? IN_FLIGHT_POLL_MS : false,
  })
}

export interface CreatePaymentInput {
  obligationId: number
  /** Validated decimal string, e.g. "300.50". Sent as a JSON number without passing through a float. */
  amount: string
}

export function useCreatePayment() {
  const queryClient = useQueryClient()
  const partner = useIdentityStore((s) => s.identity?.partner)

  return useMutation({
    mutationFn: (input: CreatePaymentInput) =>
      apiRequest<Payment>('/api/payments', {
        method: 'POST',
        // Built by hand so "300.50" reaches the server exactly as typed; JSON.stringify(Number(...)) would
        // round-trip through a binary float.
        json: `{"obligationId":${input.obligationId},"amount":${input.amount},"currency":"USD"}`,
      }),
    onSuccess: async (payment) => {
      if (partner) queryClient.setQueryData(paymentKeys.detail(partner, payment.id), payment)
      if (!partner) return
      // The new payment changes both the payments lists and the obligation balances.
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: paymentKeys.lists(partner) }),
        queryClient.invalidateQueries({ queryKey: obligationKeys.all(partner) }),
      ])
    },
  })
}

/**
 * Follows one payment until it is final, then refreshes the lists.
 *
 * Needed because the list only polls while its own rows are in flight: a payment created under a
 * filter that hides it (e.g. "Failed" while it is Processing) would otherwise never show up.
 */
export function usePaymentUntilFinal(id: string, onFinal: () => void) {
  const queryClient = useQueryClient()
  const partner = useIdentityStore((s) => s.identity?.partner)
  const query = useQuery({
    queryKey: paymentKeys.detail(partner ?? '', id),
    queryFn: ({ signal }) => apiRequest<Payment>(`/api/payments/${id}`, { signal }),
    enabled: partner !== undefined,
    refetchInterval: (q) =>
      q.state.data && isFinal(q.state.data.status) ? false : IN_FLIGHT_POLL_MS,
  })

  const final = query.data !== undefined && isFinal(query.data.status)
  useEffect(() => {
    if (!final || !partner) return
    void queryClient.invalidateQueries({ queryKey: paymentKeys.lists(partner) })
    onFinal()
  }, [final, partner, queryClient, onFinal])
}
