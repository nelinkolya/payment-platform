import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { ApiError, apiRequest } from '../../api/client'
import { useIdentityStore } from '../../identity/identityStore'
import { obligationKeys } from '../obligations/api'
import { isUnknownOutcome } from '../payments/api'

export type MandateStatus = 'Pending' | 'Active' | 'Failed' | 'Revoked'

/** GET /api/obligations/{id}/mandate: the obligation's latest mandate (ADR 0015). */
export interface Mandate {
  id: string
  obligationId: number
  status: MandateStatus
  accountLast4: string
  providerMandateId: string | null
  failureReason: string | null
  createdBy: string
  createdAt: string
  revokedBy: string | null
  revokedAt: string | null
  /** When the provider confirmed the revocation; null while the outbox is still telling it. */
  providerRevokedAt: string | null
  updatedAt: string
}

/** Part of the obligation: under `obligationKeys.all`, like the schedule. */
export const mandateKeys = {
  detail: (partner: string, obligationId: number) =>
    [...obligationKeys.all(partner), 'mandate', obligationId] as const,
}

const PENDING_POLL_MS = 2_000
const PENDING_POLLS = 30

/** The latest mandate, or null when the obligation never had one (404). Polls while it is Pending. */
export function useMandate(obligationId: number) {
  const partner = useIdentityStore((s) => s.identity?.partner)
  return useQuery({
    queryKey: mandateKeys.detail(partner ?? '', obligationId),
    queryFn: async ({ signal }) => {
      try {
        return await apiRequest<Mandate>(`/api/obligations/${obligationId}/mandate`, { signal })
      } catch (error) {
        if (error instanceof ApiError && error.status === 404) return null
        throw error
      }
    },
    enabled: partner !== undefined,
    staleTime: 0,
    // Registration happens after the request (outbox): follow it until the provider has answered, but only
    // for a while (counted in our own fetches, not by comparing our clock with the server's createdAt). A
    // mandate still Pending after that waits on outbox retries minutes apart; focus or reload refreshes it.
    refetchInterval: (query) =>
      query.state.data?.status === 'Pending' && query.state.dataUpdateCount < PENDING_POLLS
        ? PENDING_POLL_MS
        : false,
  })
}

export interface CreateMandateInput {
  obligationId: number
  accountLast4: string
  /** One per mandate intent (one per form), reused for every retry of it. */
  idempotencyKey: string
}

function useMandateCache() {
  const queryClient = useQueryClient()
  const partner = useIdentityStore((s) => s.identity?.partner)
  return {
    store: (mandate: Mandate) => {
      if (partner)
        queryClient.setQueryData(mandateKeys.detail(partner, mandate.obligationId), mandate)
    },
    /** A 409 means the mandate on screen is out of date (another operator acted): show the server's. */
    refreshOnConflict: (error: Error, input: { obligationId: number }) => {
      if (partner && error instanceof ApiError && error.status === 409) {
        void queryClient.invalidateQueries({
          queryKey: mandateKeys.detail(partner, input.obligationId),
        })
      }
    },
  }
}

export function useCreateMandate() {
  const { store, refreshOnConflict } = useMandateCache()
  return useMutation({
    mutationFn: (input: CreateMandateInput) =>
      apiRequest<Mandate>(`/api/obligations/${input.obligationId}/mandate`, {
        method: 'POST',
        json: JSON.stringify({ accountLast4: input.accountLast4 }),
        headers: { 'Idempotency-Key': input.idempotencyKey },
      }),
    // Idempotent by key: an unknown outcome may be retried once with the same key.
    retry: (failureCount, error) => isUnknownOutcome(error) && failureCount < 1,
    retryDelay: 300,
    onSuccess: store,
    onError: refreshOnConflict,
  })
}

/**
 * Revokes the mandate on screen, by its id: never "whatever is live now", which after another operator's
 * revoke-and-recreate (or this retry) could be a newer mandate. Idempotent on the server, so a retry is safe.
 */
export function useRevokeMandate() {
  const { store, refreshOnConflict } = useMandateCache()
  return useMutation({
    mutationFn: (input: { obligationId: number; mandateId: string }) =>
      apiRequest<Mandate>(
        `/api/obligations/${input.obligationId}/mandates/${input.mandateId}/revoke`,
        { method: 'POST' },
      ),
    retry: (failureCount, error) => isUnknownOutcome(error) && failureCount < 1,
    retryDelay: 300,
    onSuccess: store,
    onError: refreshOnConflict,
  })
}
