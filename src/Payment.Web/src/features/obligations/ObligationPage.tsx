import { useState } from 'react'
import { Link, useParams } from 'react-router'
import { ApiError } from '../../api/client'
import { formatMoney } from '../../format'
import { MandateSection } from '../mandates/MandateSection'
import type { CreatePaymentInput } from '../payments/api'
import { CreatePaymentDialog } from '../payments/CreatePaymentDialog'
import { ScheduleSection } from '../schedules/ScheduleSection'
import { useObligation } from './api'

export function ObligationPage() {
  const param = useParams().id ?? ''
  // Only a plain positive integer is an id: Number() would also accept '1e3', ' 1 ' or '-1'.
  const id = /^[1-9]\d*$/.test(param) ? Number(param) : Number.NaN
  const obligation = useObligation(id)
  // Dialog visibility is local UI state; a payment request with an unknown outcome outlives the dialog with
  // its idempotency key, so reopening resumes it instead of starting a second payment.
  const [creating, setCreating] = useState(false)
  const [unresolved, setUnresolved] = useState<CreatePaymentInput | null>(null)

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
  return (
    <section>
      <div className="toolbar">
        <h2>
          {o.reference} · {o.customerName}
        </h2>
        <Link to="/obligations">All obligations</Link>
        {o.status === 'Active' && (
          <button type="button" className="primary" onClick={() => setCreating(true)}>
            {unresolved ? 'Resume payment' : 'New payment'}
          </button>
        )}
      </div>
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
          obligationId={o.id}
          resume={unresolved}
          onUnresolvedChange={setUnresolved}
          onClose={() => setCreating(false)}
        />
      )}
    </section>
  )
}
