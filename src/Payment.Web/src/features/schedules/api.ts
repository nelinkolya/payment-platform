import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { ApiError, apiRequest } from '../../api/client'
import { useIdentityStore } from '../../identity/identityStore'
import { obligationKeys } from '../obligations/api'
import { isUnknownOutcome } from '../payments/api'
import { pollUnless, useLive } from '../../live/liveStore'

/** ADR 0014/0016: Charging = its scheduled debit is in flight; Missed = the debit was declined (reschedule it). */
export type InstalmentStatus = 'Planned' | 'Charging' | 'Paid' | 'Missed' | 'Cancelled' | 'Removed'

/** What an operator may change or cancel. */
export function isEditable(status: InstalmentStatus): boolean {
  return status === 'Planned' || status === 'Missed'
}

export interface Instalment {
  id: string
  sequence: number
  /** The date the monthly rule produced (YYYY-MM-DD), before moving to a working day. */
  nominalDate: string
  /** The working day it is due (YYYY-MM-DD, business date in America/New_York). */
  dueDate: string
  amount: number
  status: InstalmentStatus
  updatedBy: string | null
  updatedAt: string
  /** The instalment's version (an ETag): sent back as If-Match to change it (ADR 0017). */
  version: string
}

/** GET /api/obligations/{id}/schedule (ADR 0014). */
export interface Schedule {
  id: string
  obligationId: number
  createdBy: string
  createdAt: string
  outstandingAmount: number
  plannedAmount: number
  /** Owed but not planned, e.g. a cancelled instalment. */
  unscheduledAmount: number
  currency: string
  instalments: Instalment[]
}

/** The schedule is part of the obligation: its key sits under `obligationKeys.all`. */
export const scheduleKeys = {
  detail: (partner: string, obligationId: number) =>
    [...obligationKeys.all(partner), 'schedule', obligationId] as const,
}

const CHARGING_POLL_MS = 5_000

/** The obligation's schedule, or null when it has none yet (404). */
export function useSchedule(obligationId: number) {
  const partner = useIdentityStore((s) => s.identity?.partner)
  const live = useLive()
  return useQuery({
    queryKey: scheduleKeys.detail(partner ?? '', obligationId),
    queryFn: async ({ signal }) => {
      try {
        return await apiRequest<Schedule>(`/api/obligations/${obligationId}/schedule`, { signal })
      } catch (error) {
        if (error instanceof ApiError && error.status === 404) return null
        throw error
      }
    },
    enabled: partner !== undefined,
    // An early repayment trims the schedule in the background: refetch whenever the page opens.
    staleTime: 0,
    // A scheduled debit in flight settles in the background (paid or missed): follow it, as the payments list
    // does for its rows in flight. Live updates come with SignalR (phase 7).
    refetchInterval: (query) =>
      query.state.data?.instalments.some((i) => i.status === 'Charging')
        ? pollUnless(live, CHARGING_POLL_MS)
        : false,
  })
}

export interface CreateScheduleInput {
  obligationId: number
  instalmentCount: number
  /** YYYY-MM-DD */
  firstDueDate: string
  /** One per schedule intent (one per form), reused for every retry of it. */
  idempotencyKey: string
}

/** Puts a schedule from a mutation's response into the cache, and refreshes it after a conflict. */
function useScheduleCache() {
  const queryClient = useQueryClient()
  const partner = useIdentityStore((s) => s.identity?.partner)
  return {
    /**
     * Shows the mutation's answer at once, then asks the server again: a fetch already in flight must not
     * overwrite it with an older schedule (cancelled first), and the answer itself may be old (an idempotent
     * replay of the create returns the body stored when the key was first used, before any trimming since).
     */
    store: async (schedule: Schedule) => {
      if (!partner) return
      const queryKey = scheduleKeys.detail(partner, schedule.obligationId)
      await queryClient.cancelQueries({ queryKey })
      queryClient.setQueryData(queryKey, schedule)
      void queryClient.invalidateQueries({ queryKey })
    },
    /**
     * A 409 means the schedule on screen is out of date (another operator created it, an early repayment
     * trimmed it): show the server's version instead of the one that caused the conflict.
     */
    refreshOnConflict: (error: Error, input: { obligationId: number }) => {
      // 409 (a business conflict) and 412 (changed since read, ADR 0017) both mean the screen is out of date.
      if (partner && error instanceof ApiError && (error.status === 409 || error.status === 412)) {
        void queryClient.invalidateQueries({
          queryKey: scheduleKeys.detail(partner, input.obligationId),
        })
      }
    },
  }
}

export function useCreateSchedule() {
  const { store, refreshOnConflict } = useScheduleCache()
  return useMutation({
    mutationFn: (input: CreateScheduleInput) =>
      apiRequest<Schedule>(`/api/obligations/${input.obligationId}/schedule`, {
        method: 'POST',
        json: JSON.stringify({
          instalmentCount: input.instalmentCount,
          firstDueDate: input.firstDueDate,
        }),
        headers: { 'Idempotency-Key': input.idempotencyKey },
      }),
    // Idempotent by key, so an unknown outcome may be retried once with the same key.
    retry: (failureCount, error) => isUnknownOutcome(error) && failureCount < 1,
    retryDelay: 300,
    onSuccess: store,
    onError: refreshOnConflict,
  })
}

export interface ChangeInstalmentInput {
  obligationId: number
  instalmentId: string
  /** YYYY-MM-DD */
  dueDate: string
  /** Validated decimal string; spliced into the JSON as a number without passing through a float. */
  amount: string
  /** The version the change is based on (If-Match). */
  version: string
}

/**
 * Sends the version the operator's change is based on (If-Match): a change made meanwhile by someone else is
 * refused with 412 instead of being overwritten (ADR 0017). Never retried automatically: the operator decides.
 */
export function useChangeInstalment() {
  const { store, refreshOnConflict } = useScheduleCache()
  return useMutation({
    mutationFn: (input: ChangeInstalmentInput) =>
      apiRequest<Schedule>(
        `/api/obligations/${input.obligationId}/schedule/instalments/${input.instalmentId}`,
        {
          method: 'PUT',
          json: `{"dueDate":${JSON.stringify(input.dueDate)},"amount":${input.amount}}`,
          // Without a version (e.g. an old stored answer) send none: the server says 428, not a bogus 412.
          headers: input.version ? { 'If-Match': input.version } : {},
        },
      ),
    onSuccess: store,
    onError: refreshOnConflict,
  })
}

export function useCancelInstalment() {
  const { store, refreshOnConflict } = useScheduleCache()
  return useMutation({
    mutationFn: (input: { obligationId: number; instalmentId: string; version: string }) =>
      apiRequest<Schedule>(
        `/api/obligations/${input.obligationId}/schedule/instalments/${input.instalmentId}/cancel`,
        { method: 'POST', headers: input.version ? { 'If-Match': input.version } : {} },
      ),
    onSuccess: store,
    onError: refreshOnConflict,
  })
}

/**
 * The earliest date a due date may have (YYYY-MM-DD): tomorrow's business date in America/New_York (spec §6),
 * because a due date must be after today. Only a hint for the date picker; the server decides.
 */
export function earliestDueDate(now: Date = new Date()): string {
  // en-CA formats as YYYY-MM-DD.
  const today = new Intl.DateTimeFormat('en-CA', { timeZone: 'America/New_York' }).format(now)
  const next = new Date(`${today}T00:00:00Z`)
  next.setUTCDate(next.getUTCDate() + 1)
  return next.toISOString().slice(0, 10)
}

/**
 * Development only (the dev API exists only in Development): makes an open instalment due today and runs the
 * collection job now (the ordinary run: every due instalment), to watch a scheduled debit without waiting. Live updates (or the schedule's
 * own polling while an instalment is Charging) then show the debit's progress.
 */
export function useMakeDueNow() {
  const queryClient = useQueryClient()
  const partner = useIdentityStore((s) => s.identity?.partner)
  return useMutation({
    // The version shown, as for every instalment change (ADR 0017): a stale screen gets 412, not an overwrite.
    mutationFn: (input: { obligationId: number; instalmentId: string; version: string }) =>
      apiRequest<{ dueDate: string; collectionStarted: boolean }>(
        `/api/dev/obligations/${input.obligationId}/schedule/instalments/${input.instalmentId}/due-now`,
        { method: 'POST', headers: { 'If-Match': input.version } },
      ),
    onSettled: () => {
      if (partner) void queryClient.invalidateQueries({ queryKey: obligationKeys.all(partner) })
    },
  })
}
