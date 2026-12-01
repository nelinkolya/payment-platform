import { useCallback, useMemo } from 'react'
import { useSearchParams } from 'react-router'
import { paymentStatuses, type PaymentFilters, type PaymentStatus } from './api'

export const PAGE_SIZE = 20

/** Numbered pages (OFFSET) or one long scrolled list (keyset + virtualization), phase 5b. */
export type PaymentsView = 'pages' | 'scroll'

function parseStatus(value: string | null): PaymentStatus | undefined {
  return paymentStatuses.find((s) => s === value)
}

function parsePage(value: string | null): number {
  const page = Number(value)
  return Number.isInteger(page) && page > 0 ? page : 1
}

/** The longest search the API accepts. */
export const MAX_SEARCH_LENGTH = 100

/**
 * Applied filters and pagination live in the URL (?status=Failed&q=lopez&page=2): shareable, survive reload,
 * and back/forward work. The URL is the single source of truth; nothing is copied into React state.
 */
export function usePaymentFilters() {
  const [params, setParams] = useSearchParams()

  const filters: PaymentFilters = useMemo(
    () => ({
      status: parseStatus(params.get('status')),
      search: params.get('q')?.trim().slice(0, MAX_SEARCH_LENGTH) || undefined,
      page: parsePage(params.get('page')),
      pageSize: PAGE_SIZE,
    }),
    [params],
  )

  const setStatus = useCallback(
    (status: PaymentStatus | undefined) =>
      setParams((prev) => {
        const next = new URLSearchParams(prev)
        if (status) next.set('status', status)
        else next.delete('status')
        next.delete('page') // a new filter starts from the first page
        return next
      }),
    [setParams],
  )

  /** Applies a search (already debounced by the caller); replaces the history entry instead of adding one. */
  const setSearch = useCallback(
    (search: string | undefined) =>
      setParams(
        (prev) => {
          const next = new URLSearchParams(prev)
          const value = search?.trim()
          if (value) next.set('q', value)
          else next.delete('q')
          next.delete('page') // a new search starts from the first page
          return next
        },
        { replace: true },
      ),
    [setParams],
  )

  const setPage = useCallback(
    (page: number) =>
      setParams((prev) => {
        const next = new URLSearchParams(prev)
        if (page > 1) next.set('page', String(page))
        else next.delete('page')
        return next
      }),
    [setParams],
  )

  const view: PaymentsView = params.get('view') === 'scroll' ? 'scroll' : 'pages'

  const setView = useCallback(
    (next: PaymentsView) =>
      setParams((prev) => {
        const params = new URLSearchParams(prev)
        if (next === 'scroll') params.set('view', 'scroll')
        else params.delete('view')
        params.delete('page') // a position in one view means nothing in the other
        return params
      }),
    [setParams],
  )

  return { filters, setStatus, setSearch, setPage, view, setView }
}
