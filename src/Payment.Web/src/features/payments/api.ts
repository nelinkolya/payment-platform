import { useInfiniteQuery, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { useEffect, useRef } from 'react'
import { ApiError, apiRequest, type Paged } from '../../api/client'
import { useIdentityStore } from '../../identity/identityStore'
import { obligationKeys } from '../obligations/api'
import { pollUnless, useLive } from '../../live/liveStore'

export const paymentStatuses = ['Reserved', 'Processing', 'Unknown', 'Succeeded', 'Failed'] as const
export type PaymentStatus = (typeof paymentStatuses)[number]

export function isFinal(status: PaymentStatus): boolean {
  return status === 'Succeeded' || status === 'Failed'
}

export const refundStatuses = ['Requested', 'Processing', 'Unknown', 'Succeeded', 'Failed'] as const
export type RefundStatus = (typeof refundStatuses)[number]

export function isRefundFinal(status: RefundStatus): boolean {
  return status === 'Succeeded' || status === 'Failed'
}

/** The payment's latest refund (ADR 0009). */
export interface RefundSummary {
  id: string
  status: RefundStatus
  failureReason: string | null
}

export interface Refund {
  id: string
  paymentId: string
  status: RefundStatus
  amount: number
  currency: string
  createdBy: string
  providerRefundId: string | null
  failureReason: string | null
  createdAt: string
  updatedAt: string
}

/** A full refund is possible for a succeeded payment without a refund that is still alive. */
export function isRefundable(payment: Payment): boolean {
  return (
    payment.status === 'Succeeded' && (payment.refund == null || payment.refund.status === 'Failed')
  )
}

/** Anything on the row still waiting for the provider: the payment, or its refund. */
export function isInFlight(payment: Payment): boolean {
  return (
    !isFinal(payment.status) || (payment.refund != null && !isRefundFinal(payment.refund.status))
  )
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
  refund: RefundSummary | null
  /** Set for a scheduled debit (ADR 0016): the instalment it collects. */
  instalmentId?: string | null
  /** Sent on the provider's faster route. */
  faster?: boolean
}

export interface PaymentFilters {
  status: PaymentStatus | undefined
  /** Applied search (customer name fragment or transaction number); undefined when empty. */
  search: string | undefined
  page: number
  pageSize: number
}

/** GET /api/payments/stats: the partner's totals. */
export interface PaymentStats {
  collectedAmount: number
  succeededCount: number
  pendingAmount: number
  pendingCount: number
  failedAmount: number
  failedCount: number
  refundedAmount: number
  refundsInFlight: number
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
  stats: (partner: string) => [...paymentKeys.all(partner), 'stats'] as const,
  scrolls: (partner: string) => [...paymentKeys.all(partner), 'scroll'] as const,
  scroll: (partner: string, filters: ScrollFilters) =>
    [...paymentKeys.scrolls(partner), filters] as const,
}

/** The scrolled list's filters: no page number, the position is the cursor (ADR 0012). */
export interface ScrollFilters {
  status: PaymentStatus | undefined
  search: string | undefined
}

/** One slice of GET /api/payments/scroll. */
export interface CursorPage<T> {
  items: T[]
  nextCursor: string | null
}

export const SCROLL_SLICE_SIZE = 100

/**
 * Keyset pagination as an infinite query: each slice asks for "the next 100 after this cursor", which costs the
 * same at row 500 000 as at row 0 (docs/scenarios/large-lists.md). Not polled: refetching an infinite query
 * refetches every loaded slice; live updates of long lists come with SignalR (phase 7).
 */
export function usePaymentScroll(filters: ScrollFilters) {
  const partner = useIdentityStore((s) => s.identity?.partner)
  return useInfiniteQuery({
    queryKey: paymentKeys.scroll(partner ?? '', filters),
    queryFn: ({ pageParam, signal }) => {
      const params = new URLSearchParams({ pageSize: String(SCROLL_SLICE_SIZE) })
      if (filters.status) params.set('status', filters.status)
      if (filters.search) params.set('search', filters.search)
      if (pageParam) params.set('cursor', pageParam)
      return apiRequest<CursorPage<Payment>>(`/api/payments/scroll?${params}`, { signal })
    },
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.nextCursor,
    enabled: partner !== undefined,
    // Refocusing the tab would refetch every loaded slice, one after another (50 requests after 5 000 rows).
    // Our own changes reset the list instead (resetScrolls), and live updates come with SignalR (phase 7).
    refetchOnWindowFocus: false,
  })
}

/**
 * After our own change (a new payment, a refund, a payment that became final) the scrolled list restarts from
 * its first slice: one request, instead of refetching every slice loaded so far.
 */
function resetScrolls(queryClient: ReturnType<typeof useQueryClient>, partner: string) {
  return queryClient.resetQueries({ queryKey: paymentKeys.scrolls(partner) })
}

/** While any payment on the page is still in flight, poll for its result (SignalR replaces this in phase 7). */
export const IN_FLIGHT_POLL_MS = 2000

export function usePayments(filters: PaymentFilters, enabled = true) {
  const partner = useIdentityStore((s) => s.identity?.partner)
  const live = useLive()
  return useQuery({
    queryKey: paymentKeys.list(partner ?? '', filters),
    queryFn: ({ signal }) => {
      const params = new URLSearchParams({
        page: String(filters.page),
        pageSize: String(filters.pageSize),
      })
      if (filters.status) params.set('status', filters.status)
      if (filters.search) params.set('search', filters.search)
      // The signal aborts this request when its key is no longer wanted (a newer search, another page, the
      // page unmounted): the server then cancels the SQL query too (ADR 0011).
      return apiRequest<Paged<Payment>>(`/api/payments?${params}`, { signal })
    },
    enabled: enabled && partner !== undefined,
    // Keep showing the current page while the next page or filter loads, instead of flashing a
    // spinner — but only for the same partner. Showing another partner's rows, even briefly, is a leak.
    placeholderData: (previous, previousQuery) =>
      previousQuery?.queryKey[1] === partner ? previous : undefined,
    refetchInterval: (query) =>
      query.state.data?.items.some(isInFlight) ? pollUnless(live, IN_FLIGHT_POLL_MS) : false,
  })
}

/**
 * The stats row polls less often than the list: its GROUP BY reads every partner row's index entry, and an
 * Unknown payment can stay pending until reconciliation (docs/scenarios/large-lists.md).
 */
export const STATS_POLL_MS = 10_000

/** Totals for the stats row; polled while anything is still in flight. */
export function usePaymentStats() {
  const partner = useIdentityStore((s) => s.identity?.partner)
  const live = useLive()
  return useQuery({
    queryKey: paymentKeys.stats(partner ?? ''),
    queryFn: ({ signal }) => apiRequest<PaymentStats>('/api/payments/stats', { signal }),
    enabled: partner !== undefined,
    refetchInterval: (query) =>
      query.state.data &&
      (query.state.data.pendingCount > 0 || query.state.data.refundsInFlight > 0)
        ? pollUnless(live, STATS_POLL_MS)
        : false,
  })
}

export interface CreatePaymentInput {
  obligationId: number
  /** Validated decimal string, e.g. "300.50". Sent as a JSON number without passing through a float. */
  amount: string
  /**
   * One per payment intent (one per opening of the form), reused for every retry of it.
   * docs/api-contracts/idempotency.md
   */
  idempotencyKey: string
  /** The provider's faster route (part of the request: changing it under the same key is a 409). */
  faster?: boolean
}

/** One send of a request: every attempt (the automatic retry too) checks the deadline before it goes out. */
export interface PaymentAttempt extends CreatePaymentInput {
  /** Epoch ms after which no attempt may be sent (see pendingPayment.ts). */
  sendBefore?: number
}

/**
 * Did this failure leave the outcome unknown? No answer at all (network), a server error or gateway
 * error (5xx: the server may have committed before failing), a timeout (408) or throttling (429).
 * Only other 4xx answers are definite refusals.
 */
/**
 * Refused locally, before sending: the request is too old to retry safely (the server forgets a key after 24
 * hours, so it would be a new payment). Definite: nothing was sent.
 */
export class RequestTooOldError extends Error {
  constructor() {
    super('The request is too old to retry safely')
    this.name = 'RequestTooOldError'
  }
}

export function isUnknownOutcome(error: unknown): boolean {
  if (error instanceof RequestTooOldError) return false
  if (!(error instanceof ApiError)) return true
  return error.status >= 500 || error.status === 408 || error.status === 429
}

export function useCreatePayment() {
  const queryClient = useQueryClient()
  const partner = useIdentityStore((s) => s.identity?.partner)

  return useMutation({
    mutationFn: async (input: PaymentAttempt) => {
      // Checked per attempt, not once per click: the automatic retry can be paused while the tab is hidden
      // (TanStack Query waits for focus between attempts) and go out much later.
      if (input.sendBefore !== undefined && Date.now() > input.sendBefore)
        throw new RequestTooOldError()
      return apiRequest<Payment>('/api/payments', {
        method: 'POST',
        // Built by hand so "300.50" reaches the server exactly as typed; JSON.stringify(Number(...)) would
        // round-trip through a binary float.
        json: `{"obligationId":${input.obligationId},"amount":${input.amount},"currency":"USD"${
          input.faster ? ',"faster":true' : ''
        }}`,
        headers: { 'Idempotency-Key': input.idempotencyKey },
      })
    },
    // Safe only because the request is idempotent: the retry carries the same key, so the server
    // replays instead of creating a second payment. Definite refusals (other 4xx) are not retried.
    retry: (failureCount, error) => isUnknownOutcome(error) && failureCount < 1,
    retryDelay: 300,
    // Not held back until the browser is online: offline fails at once as an unknown outcome, and the next
    // Retry checks the age again. (A retry can still wait for focus; mutationFn checks the deadline then.)
    networkMode: 'always',
    onSuccess: async (payment) => {
      if (partner) queryClient.setQueryData(paymentKeys.detail(partner, payment.id), payment)
      if (!partner) return
      // The new payment changes both the payments lists and the obligation balances.
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: paymentKeys.lists(partner) }),
        queryClient.invalidateQueries({ queryKey: paymentKeys.stats(partner) }),
        queryClient.invalidateQueries({ queryKey: obligationKeys.all(partner) }),
        resetScrolls(queryClient, partner),
      ])
    },
  })
}

export interface RequestRefundInput {
  paymentId: string
  /** One per refund intent (one per opening of the dialog), reused for every retry of it. */
  idempotencyKey: string
}

export function useRequestRefund() {
  const queryClient = useQueryClient()
  const partner = useIdentityStore((s) => s.identity?.partner)

  return useMutation({
    mutationFn: (input: RequestRefundInput) =>
      apiRequest<Refund>(`/api/payments/${input.paymentId}/refund`, {
        method: 'POST',
        headers: { 'Idempotency-Key': input.idempotencyKey },
      }),
    // Same rule as creating a payment: only an idempotent request may be retried automatically.
    retry: (failureCount, error) => isUnknownOutcome(error) && failureCount < 1,
    retryDelay: 300,
    onSuccess: async (refund) => {
      if (!partner) return
      // The row shows the refund; once it succeeds the obligation's balance changes too.
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: paymentKeys.lists(partner) }),
        queryClient.invalidateQueries({ queryKey: paymentKeys.detail(partner, refund.paymentId) }),
        queryClient.invalidateQueries({ queryKey: paymentKeys.stats(partner) }),
        resetScrolls(queryClient, partner),
        queryClient.invalidateQueries({ queryKey: obligationKeys.all(partner) }),
      ])
    },
  })
}

/**
 * A refund changes the obligation's balance only when it succeeds, which the list sees by polling, not through
 * the refund mutation. When a refund on the page turns Succeeded, refresh the obligations (balances, and a
 * paid-off obligation that is active again).
 */
export function useObligationsFollowRefunds(payments: Payment[] | undefined) {
  const queryClient = useQueryClient()
  const partner = useIdentityStore((s) => s.identity?.partner)
  const settled = useRef(new Set<string>())

  useEffect(() => {
    if (!payments || !partner) return
    let changed = false
    for (const p of payments) {
      if (p.refund?.status === 'Succeeded' && !settled.current.has(p.refund.id)) {
        settled.current.add(p.refund.id)
        changed = true
      }
    }
    if (changed) void queryClient.invalidateQueries({ queryKey: obligationKeys.all(partner) })
  }, [payments, partner, queryClient])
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
  const live = useLive()
  const query = useQuery({
    queryKey: paymentKeys.detail(partner ?? '', id),
    queryFn: ({ signal }) => apiRequest<Payment>(`/api/payments/${id}`, { signal }),
    enabled: partner !== undefined,
    refetchInterval: (q) =>
      q.state.data && isFinal(q.state.data.status) ? false : pollUnless(live, IN_FLIGHT_POLL_MS),
  })

  const final = query.data !== undefined && isFinal(query.data.status)
  useEffect(() => {
    if (!final || !partner) return
    void queryClient.invalidateQueries({ queryKey: paymentKeys.lists(partner) })
    void queryClient.invalidateQueries({ queryKey: paymentKeys.stats(partner) })
    // A final payment changes the obligation: its balance, and a success trims its schedule (ADR 0014).
    void queryClient.invalidateQueries({ queryKey: obligationKeys.all(partner) })
    void resetScrolls(queryClient, partner)
    onFinal()
  }, [final, partner, queryClient, onFinal])
}
