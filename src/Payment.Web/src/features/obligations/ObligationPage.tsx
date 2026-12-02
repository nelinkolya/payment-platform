import { useState } from 'react'
import { Link, useParams } from 'react-router'
import { ApiError } from '../../api/client'
import { formatMoney } from '../../format'
import { MandateSection } from '../mandates/MandateSection'
import { CreatePaymentDialog } from '../payments/CreatePaymentDialog'
import { usePendingPayment } from '../payments/pendingPayment'
import { PendingPaymentNotice } from '../payments/PendingPaymentNotice'
import { ScheduleSection } from '../schedules/ScheduleSection'
import { useObligation } from './api'

/**
 * One page instance per obligation: React Router keeps the element when only `:id` changes (browser
 * back/forward between two obligations), and an open payment dialog must never carry over to another
 * obligation, nor its "creating" state open a dialog there by itself.
 */
export function ObligationPage() {
  const param = useParams().id ?? ''
  return <ObligationDetails key={param} param={param} />
}

function ObligationDetails({ param }: { param: string }) {
  // Only a plain positive integer is an id: Number() would also accept '1e3', ' 1 ' or '-1'.
  const id = /^[1-9]\d*$/.test(param) ? Number(param) : Number.NaN
  const obligation = useObligation(id)
  // Dialog visibility is local UI state. A payment request with an unknown outcome outlives the dialog and
  // the page (shared with the payments page), so "Resume payment" replaces "New payment" until it is resolved.
  const [creating, setCreating] = useState(false)
  const pending = usePendingPayment()
  const unresolved = pending.unresolved

  // Not a number (e.g. /obligations/abc): the query never runs, so "loading" would show forever.
  if (!Number.isInteger(id))
    return (
      <p role="alert" className="error">
        This obligation does not exist. <Link to="/obligations">Back to obligations</Link>
      </p>
    )
  if (obligation.isPending) return <p className="muted">Loading obligation…</p>
  if (obligation.isError)
    return (
      <p role="alert" className="error">
        {obligation.error instanceof ApiError && obligation.error.status === 404
          ? 'This obligation does not exist.'
          : `Could not load the obligation: ${obligation.error.message}`}{' '}
        <Link to="/obligations">Back to obligations</Link>
      </p>
    )

  const o = obligation.data
  const unresolvedHere = unresolved?.obligationId === o.id
  return (
    <section>
      <div className="toolbar">
        <h2>
          {o.reference} · {o.customerName}
        </h2>
        {/* The payments search matches an obligation reference exactly: this obligation's payments. */}
        <Link to={`/payments?q=${encodeURIComponent(o.reference)}`}>
          This obligation’s payments
        </Link>
        <Link to="/obligations">All obligations</Link>
        {/* Resume stays offered even if the obligation got paid off meanwhile: it learns the outcome.
            A request for another obligation is resumed on its own page (see PendingPaymentNotice). */}
        {!pending.expired && (unresolvedHere || (!unresolved && o.status === 'Active')) && (
          <button type="button" className="primary" onClick={() => setCreating(true)}>
            {unresolvedHere ? 'Resume payment' : 'New payment'}
          </button>
        )}
      </div>
      {!creating && <PendingPaymentNotice pending={pending} obligationId={o.id} />}
      <p className="hint">
        {o.status === 'PaidOff' ? 'Paid off' : 'Active'} · principal{' '}
        {formatMoney(o.principalAmount)}, outstanding {formatMoney(o.outstandingAmount)}, reserved{' '}
        {formatMoney(o.reservedAmount)}, available {formatMoney(o.availableAmount)}
      </p>
      <h3>Direct-debit mandate</h3>
      <MandateSection obligationId={o.id} obligationActive={o.status === 'Active'} />
      <h3>Payment schedule</h3>
      <ScheduleSection obligationId={o.id} />
      {creating && (
        <CreatePaymentDialog
          obligation={o}
          resume={unresolvedHere ? unresolved : null}
          tracker={pending}
          onClose={() => setCreating(false)}
        />
      )}
    </section>
  )
}
