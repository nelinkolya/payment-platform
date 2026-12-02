import { useVirtualizer } from '@tanstack/react-virtual'
import { memo, useEffect, useMemo, useRef } from 'react'
import { Link } from 'react-router'
import { ApiError } from '../../api/client'
import { formatDateTime, formatMoney } from '../../format'
import { usePaymentScroll, type Payment, type ScrollFilters } from './api'
import { ProviderTransaction } from './ProviderTransaction'
import { TraceLink } from './TraceLink'
import { showTraceLinks } from './traceLinks'

export const ROW_HEIGHT = 40
const OVERSCAN = 8

interface Props {
  filters: ScrollFilters
}

/**
 * Every payment in one scrolled list (phase 5b). Two things keep it fast at a million rows:
 * - **keyset slices** (`usePaymentScroll`): the next 100 after a cursor, as cheap deep down as at the top;
 * - **virtualization** (TanStack Virtual): only the rows in view (plus a few) exist in the DOM, however many
 *   are loaded. Rows are `memo`: appending a slice does not re-render the rows already on screen.
 */
export function PaymentScrollList({ filters }: Props) {
  const {
    data,
    error,
    isPending,
    hasNextPage,
    isFetchingNextPage,
    isFetchNextPageError,
    fetchNextPage,
  } = usePaymentScroll(filters)
  const rows = useMemo(() => data?.pages.flatMap((page) => page.items) ?? [], [data])
  const viewport = useRef<HTMLDivElement>(null)

  // useVirtualizer returns a mutable object that changes on every scroll, which the React Compiler lint flags.
  // There is no compiler in this build; rows are memoized explicitly (PaymentRow). If the compiler is ever
  // added, this component needs 'use no memo'.
  // oxlint-disable-next-line react/incompatible-library
  const virtualizer = useVirtualizer({
    count: hasNextPage ? rows.length + 1 : rows.length, // the extra row is the "loading more" marker
    getScrollElement: () => viewport.current,
    estimateSize: () => ROW_HEIGHT,
    overscan: OVERSCAN,
  })
  const items = virtualizer.getVirtualItems()

  // Near the end of what is loaded: ask for the next slice (once; TanStack Query dedupes while fetching). Not
  // after a failed slice: the user is still at the end, so this would retry forever. "Retry" asks again.
  const lastIndex = items.at(-1)?.index ?? -1
  useEffect(() => {
    if (
      hasNextPage &&
      !isFetchingNextPage &&
      !isFetchNextPageError &&
      lastIndex >= rows.length - OVERSCAN
    ) {
      void fetchNextPage()
    }
  }, [lastIndex, rows.length, hasNextPage, isFetchingNextPage, isFetchNextPageError, fetchNextPage])

  if (isPending) return <p className="muted">Loading payments…</p>
  if (!data) {
    return (
      <p role="alert" className="error">
        Could not load payments: {error instanceof ApiError ? error.message : 'network error'}
      </p>
    )
  }
  if (rows.length === 0) return <p className="muted">No payments.</p>

  return (
    <div
      className={showTraceLinks() ? 'scroll-list with-trace' : 'scroll-list'}
      role="table"
      aria-label="All payments"
      aria-rowcount={hasNextPage ? -1 : rows.length + 1 /* the header row */}
    >
      <div className="scroll-row scroll-head" role="row">
        <span role="columnheader">Created</span>
        <span role="columnheader">Customer</span>
        <span role="columnheader">Obligation</span>
        <span role="columnheader" className="num">
          Amount
        </span>
        <span role="columnheader">Status</span>
        <span role="columnheader">Provider transaction</span>
        {showTraceLinks() && <span role="columnheader">Trace</span>}
      </div>
      <div ref={viewport} className="scroll-viewport" data-testid="scroll-viewport">
        <div style={{ height: virtualizer.getTotalSize(), position: 'relative' }}>
          {items.map((item) =>
            item.index < rows.length ? (
              <PaymentRow
                key={rows[item.index].id}
                payment={rows[item.index]}
                top={item.start}
                index={item.index}
              />
            ) : (
              <div
                key="loading"
                role="row"
                className="scroll-row muted"
                style={{ transform: `translateY(${item.start}px)` }}
              >
                {isFetchNextPageError ? (
                  <span role="cell">
                    Could not load more:{' '}
                    {error instanceof ApiError ? error.message : 'network error'}.{' '}
                    <button type="button" onClick={() => void fetchNextPage()}>
                      Retry
                    </button>
                  </span>
                ) : (
                  <span role="cell">Loading more…</span>
                )}
              </div>
            ),
          )}
        </div>
      </div>
      <p className="hint">
        {rows.length.toLocaleString()} loaded
        {hasNextPage ? ', more as you scroll' : ', that is all'}
      </p>
    </div>
  )
}

/**
 * One row. memo: its props are the payment object (the same reference across fetched slices, thanks to TanStack
 * Query's structural sharing) and two numbers, so an appended slice leaves it alone.
 */
export const PaymentRow = memo(function PaymentRow({
  payment,
  top,
  index,
}: {
  payment: Payment
  top: number
  index: number
}) {
  return (
    <div
      role="row"
      aria-rowindex={index + 2}
      className="scroll-row"
      data-payment-id={payment.id}
      style={{ transform: `translateY(${top}px)` }}
    >
      <span role="cell">{formatDateTime(payment.createdAt)}</span>
      <span role="cell">{payment.customerName}</span>
      <span role="cell">
        <Link to={`/obligations/${payment.obligationId}`}>{payment.obligationReference}</Link>
      </span>
      <span role="cell" className="num">
        {formatMoney(payment.amount)}
      </span>
      <span role="cell">
        <span className={`status status-${payment.status.toLowerCase()}`}>{payment.status}</span>
      </span>
      <span role="cell">
        <ProviderTransaction id={payment.providerPaymentId} />
      </span>
      {showTraceLinks() && (
        <span role="cell">
          <TraceLink paymentId={payment.id} />
        </span>
      )}
    </div>
  )
})
