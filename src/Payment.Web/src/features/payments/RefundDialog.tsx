import { useEffect, useRef, useState } from 'react'
import { ApiError } from '../../api/client'
import { formatMoney } from '../../format'
import { isUnknownOutcome, useRequestRefund, type Payment, type Refund } from './api'

interface Props {
  payment: Payment
  onClose: () => void
  onRequested?: (refund: Refund) => void
  /** The key of an earlier attempt for this payment whose outcome is still unknown: continue it. */
  resumeKey?: string | null
  /** Reports the key of an attempt with an unknown outcome (or null once resolved), so it survives closing. */
  onUnresolvedChange?: (paymentId: string, key: string | null) => void
}

/**
 * A full refund of one succeeded payment (ADR 0009). The same idempotency rules as creating a payment: one key
 * per refund intent (per opening, or resumed), sent with every attempt; after an unknown outcome the only way
 * forward is "Retry" with the same key. The server decides whether the payment can still be refunded.
 */
export function RefundDialog({
  payment,
  onClose,
  onRequested,
  resumeKey,
  onUnresolvedChange,
}: Props) {
  const dialogRef = useRef<HTMLDialogElement>(null)
  const requestRefund = useRequestRefund()
  const [idempotencyKey] = useState(() => resumeKey ?? crypto.randomUUID())
  const [unknownOutcome, setUnknownOutcomeState] = useState(resumeKey != null)
  const [error, setError] = useState<string | null>(
    resumeKey != null
      ? 'An earlier attempt has no known outcome yet. Retry it (same request, same key).'
      : null,
  )

  function setUnknownOutcome(unknown: boolean) {
    setUnknownOutcomeState(unknown)
    onUnresolvedChange?.(payment.id, unknown ? idempotencyKey : null)
  }

  useEffect(() => {
    const dialog = dialogRef.current
    if (dialog && !dialog.open) dialog.showModal?.()
  }, [])

  async function send() {
    setError(null)
    try {
      const refund = await requestRefund.mutateAsync({ paymentId: payment.id, idempotencyKey })
      setUnknownOutcome(false)
      onRequested?.(refund)
      onClose()
    } catch (e) {
      if (isUnknownOutcome(e)) {
        setUnknownOutcome(true)
        setError(
          'We do not know yet whether the refund was requested. Retrying is safe: it sends the same ' +
            'request with the same key and cannot refund twice.',
        )
        return
      }
      setUnknownOutcome(false)
      setError(e instanceof ApiError ? e.message : 'The refund could not be requested.')
    }
  }

  const busy = requestRefund.isPending

  function requestClose() {
    if (!busy) onClose()
  }

  return (
    <dialog
      ref={dialogRef}
      aria-labelledby="refund-title"
      onClose={requestClose}
      onCancel={(event) => {
        event.preventDefault()
        requestClose()
      }}
    >
      <h3 id="refund-title">Refund payment</h3>
      <p>
        Refund {formatMoney(payment.amount)} to {payment.customerName} (obligation{' '}
        {payment.obligationReference})? The full amount goes back to the customer and back onto the
        obligation&apos;s outstanding debt.
      </p>
      {error && (
        <p role="alert" className="field-error">
          {error}
        </p>
      )}
      <div className="actions">
        <button type="button" onClick={requestClose} disabled={busy}>
          {unknownOutcome ? 'Close (keep for retry)' : 'Cancel'}
        </button>
        <button type="button" className="primary" disabled={busy} onClick={() => void send()}>
          {busy ? 'Refunding…' : unknownOutcome ? 'Retry' : 'Refund'}
        </button>
      </div>
    </dialog>
  )
}
