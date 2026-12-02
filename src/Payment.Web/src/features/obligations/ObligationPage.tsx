import { useState } from 'react'
import { Link, useParams } from 'react-router'
import { ApiError } from '../../api/client'
import { formatMoney } from '../../format'
import { MandateSection } from '../mandates/MandateSection'
import { CreatePaymentDialog } from '../payments/CreatePaymentDialog'
import { usePendingPayment } from '../payments/pendingPayment'
import { ScheduleSection } from '../schedules/ScheduleSection'
import { useObligation } from './api'

export function ObligationPage() {
  const param = useParams().id ?? ''
  // Only a plain positive integer is an id: Number() would also accept '1e3', ' 1 ' or '-1'.
  const id = /^[1-9]\d*$/.test(param) ? Number(param) : Number.NaN
  const obligation = useObligation(id)
  // Dialog visibility is local UI state. A payment request with an unknown outcome outlives the dialog and
  // the page (shared with the payments page), so "Resume payment" replaces "New payment" until it is resolved.
  const [creating, setCreating] = useState(false)
  const [unresolved, setUnresolved] = usePendingPayment()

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
        <Link to="/obligations">All obligations</Link>
        {/* Resume stays offered even if the obligation got paid off meanwhile: it learns the outcome. */}
        {(unresolved || o.status === 'Active') && (
          <button type="button" className="primary" onClick={() => setCreating(true)}>
            {unresolved ? 'Resume payment' : 'New payment'}
          </button>
        )}
      </div>
      {unresolved && !creating && (
        <p role="status" className="warning">
          A payment of {formatMoney(Number(unresolved.amount))}
          {unresolvedHere ? '' : ' for another obligation'} has no known outcome yet. Use “Resume
          payment” to retry it safely.
        </p>
      )}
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
          // A request left unresolved for another obligation resumes as it was, with that obligation shown.
          obligation={unresolved && !unresolvedHere ? undefined : o}
          resume={unresolved}
          onUnresolvedChange={setUnresolved}
          onClose={() => setCreating(false)}
        />
      )}
    </section>
  )
}
