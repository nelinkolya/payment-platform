import { useCallback, useState } from 'react'
import { Link } from 'react-router'
import { ApiError } from '../../api/client'
import { formatDateTime, formatMoney } from '../../format'
import {
  isFinal,
  isRefundable,
  paymentStatuses,
  useObligationsFollowRefunds,
  usePaymentUntilFinal,
  usePayments,
  type Payment,
  type PaymentStatus,
} from './api'
import { CreatePaymentDialog } from './CreatePaymentDialog'
import { usePendingPayment } from './pendingPayment'
import { PendingPaymentNotice } from './PendingPaymentNotice'
import { ProviderTransaction } from './ProviderTransaction'
import { TraceLink } from './TraceLink'
import { showTraceLinks } from './traceLinks'
import { RefundDialog } from './RefundDialog'
import { SearchBox } from './SearchBox'
import { StatsRow } from './StatsRow'
import { PaymentScrollList } from './PaymentScrollList'
import { usePaymentFilters } from './usePaymentFilters'

export function PaymentsPage() {
  const { filters, setStatus, setSearch, setPage, view, setView } = usePaymentFilters()
  // Only the view on screen loads: numbered pages (OFFSET, with a total) or the scrolled list (keyset).
  const { data, isPending, isError, error, isPlaceholderData } = usePayments(
    filters,
    view === 'pages',
  )
  // Dialog visibility is local UI state: no other component cares about it.
  const [creating, setCreating] = useState(false)
  // Payments created here that are not final yet; each is followed until it settles.
  const [tracked, setTracked] = useState<string[]>([])
  // A payment request whose outcome is unknown outlives the dialog and the page, with its idempotency key.
  const pending = usePendingPayment()
  const unresolved = pending.unresolved
  const untrack = useCallback((id: string) => setTracked((ids) => ids.filter((x) => x !== id)), [])
  // The payment whose refund dialog is open (local UI state: only its id; the payment itself stays in the
  // query cache), and refund keys with an unknown outcome, per payment: reopening the dialog for that payment
  // resumes the same request instead of starting a new one.
  const [refundingId, setRefundingId] = useState<string | null>(null)
  const refunding = data?.items.find((p) => p.id === refundingId) ?? null
  const [unresolvedRefunds, setUnresolvedRefunds] = useState<Record<string, string>>({})
  const setUnresolvedRefund = useCallback((paymentId: string, key: string | null) => {
    setUnresolvedRefunds((keys) => {
      const next = { ...keys }
      if (key) next[paymentId] = key
      else delete next[paymentId]
      return next
    })
  }, [])

  useObligationsFollowRefunds(data?.items)

  // A kept key only means something while the row shows no refund. Once the server shows one (created by
  // that very attempt, or by someone else), the attempt is resolved: a later refund is a new intent with a
  // new key, never a replay of the old one.
  const resumeKeyFor = (p: Payment) => (p.refund == null ? unresolvedRefunds[p.id] : undefined)

  const totalPages = data ? Math.max(1, Math.ceil(data.totalCount / data.pageSize)) : 1

  return (
    <section className="payments">
      <div className="toolbar">
        <h2>Payments</h2>
        <SearchBox applied={filters.search} onSearch={setSearch} />
        <label>
          Status
          <select
            aria-label="Status filter"
            value={filters.status ?? ''}
            onChange={(e) => setStatus((e.target.value || undefined) as PaymentStatus | undefined)}
          >
            <option value="">All</option>
            {paymentStatuses.map((s) => (
              <option key={s} value={s}>
                {s}
              </option>
            ))}
          </select>
        </label>
        <div className="view-toggle" role="group" aria-label="View">
          <button type="button" aria-pressed={view === 'pages'} onClick={() => setView('pages')}>
            Pages
          </button>
          <button type="button" aria-pressed={view === 'scroll'} onClick={() => setView('scroll')}>
            Scroll
          </button>
        </div>
        {!pending.expired && (
          <button type="button" className="primary" onClick={() => setCreating(true)}>
            {unresolved ? 'Resume payment' : 'New payment'}
          </button>
        )}
      </div>

      <StatsRow />

      {!creating && <PendingPaymentNotice pending={pending} />}

      {view === 'scroll' ? (
        <PaymentScrollList filters={{ status: filters.status, search: filters.search }} />
      ) : isPending ? (
        <p className="muted">Loading payments…</p>
      ) : isError ? (
        <p role="alert" className="error">
          Could not load payments: {error instanceof ApiError ? error.message : 'network error'}
        </p>
      ) : data.items.length === 0 ? (
        <p className="muted">
          No payments{filters.status ? ` with status ${filters.status}` : ''}
          {filters.search ? ` matching “${filters.search}”` : ''}.
        </p>
      ) : (
        <table aria-busy={isPlaceholderData}>
          <thead>
            <tr>
              <th>Created</th>
              <th>Customer</th>
              <th>Obligation</th>
              <th className="num">Amount</th>
              <th>Status</th>
              <th>Provider transaction</th>
              <th>Operator</th>
              <th>Refund</th>
              {showTraceLinks() && <th>Trace</th>}
            </tr>
          </thead>
          <tbody>
            {data.items.map((p) => (
              <tr key={p.id} data-payment-id={p.id}>
                <td>{formatDateTime(p.createdAt)}</td>
                <td>{p.customerName}</td>
                <td>
                  <Link to={`/obligations/${p.obligationId}`}>{p.obligationReference}</Link>
                </td>
                <td className="num">{formatMoney(p.amount)}</td>
                <td>
                  <span
                    className={`status status-${p.status.toLowerCase()}`}
                    title={p.failureReason ?? undefined}
                  >
                    {p.status}
                  </span>
                </td>
                <td>
                  <ProviderTransaction id={p.providerPaymentId} />
                </td>
                <td>{p.createdBy}</td>
                <td>
                  {p.refund && (
                    <span
                      className={`status refund status-${p.refund.status.toLowerCase()}`}
                      title={p.refund.failureReason ?? undefined}
                    >
                      Refund {p.refund.status}
                    </span>
                  )}
                  {isRefundable(p) && (
                    <button
                      type="button"
                      aria-label={`Refund payment of ${formatMoney(p.amount)} to ${p.customerName}`}
                      onClick={() => setRefundingId(p.id)}
                    >
                      {resumeKeyFor(p) ? 'Resume refund' : 'Refund'}
                    </button>
                  )}
                </td>
                {showTraceLinks() && (
                  <td>
                    <TraceLink paymentId={p.id} />
                  </td>
                )}
              </tr>
            ))}
          </tbody>
        </table>
      )}

      {view === 'pages' && data && data.totalCount > 0 && (
        <nav className="pager" aria-label="Pagination">
          <button
            type="button"
            disabled={filters.page <= 1}
            onClick={() => setPage(filters.page - 1)}
          >
            Previous
          </button>
          <span>
            Page {filters.page} of {totalPages} · {data.totalCount} payments
          </span>
          <button
            type="button"
            disabled={filters.page >= totalPages}
            onClick={() => setPage(filters.page + 1)}
          >
            Next
          </button>
        </nav>
      )}

      {creating && (
        <CreatePaymentDialog
          resume={unresolved}
          tracker={pending}
          onClose={() => setCreating(false)}
          onCreated={(payment) => {
            if (!isFinal(payment.status)) setTracked((ids) => [...ids, payment.id])
          }}
        />
      )}
      {refunding && (
        <RefundDialog
          payment={refunding}
          resumeKey={resumeKeyFor(refunding) ?? null}
          onUnresolvedChange={setUnresolvedRefund}
          onClose={() => setRefundingId(null)}
        />
      )}
      {tracked.map((id) => (
        <PaymentTracker key={id} id={id} onFinal={untrack} />
      ))}
    </section>
  )
}

function PaymentTracker({ id, onFinal }: { id: string; onFinal: (id: string) => void }) {
  usePaymentUntilFinal(
    id,
    useCallback(() => onFinal(id), [id, onFinal]),
  )
  return null
}
