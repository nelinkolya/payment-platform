import { Link } from 'react-router'
import { formatDateTime, formatMoney } from '../../format'
import type { PendingPaymentHandle } from './pendingPayment'

/**
 * Says why "New payment" is not offered: a request whose outcome is unknown, or one too old to retry.
 * On an obligation's page (`obligationId`) a request for another obligation is resumed on that obligation's
 * page or on the payments page, never here: this page's dialog is fixed to its own obligation.
 */
export function PendingPaymentNotice({
  pending,
  obligationId,
}: {
  pending: PendingPaymentHandle
  obligationId?: number
}) {
  if (pending.expired) {
    const { input, savedAt } = pending.expired
    return (
      <div role="status" className="warning">
        <p>
          A payment of {formatMoney(Number(input.amount))} sent at{' '}
          {formatDateTime(new Date(savedAt).toISOString())} has no known outcome, and it is too old
          to retry safely: the server forgets its key after 24 hours. Check the{' '}
          <Link to="/payments">payments list</Link> for it before paying again.
        </p>
        <button type="button" onClick={pending.dismiss}>
          I have checked: dismiss
        </button>
      </div>
    )
  }
  const input = pending.unresolved
  if (!input) return null
  if (obligationId !== undefined && input.obligationId !== obligationId)
    return (
      <p role="status" className="warning">
        A payment of {formatMoney(Number(input.amount))} for{' '}
        <Link to={`/obligations/${input.obligationId}`}>another obligation</Link> has no known
        outcome yet. Resume it there (or on the <Link to="/payments">payments page</Link>) before
        creating another.
      </p>
    )
  return (
    <p role="status" className="warning">
      A payment of {formatMoney(Number(input.amount))} has no known outcome yet. Use “Resume
      payment” to retry it safely.
    </p>
  )
}
