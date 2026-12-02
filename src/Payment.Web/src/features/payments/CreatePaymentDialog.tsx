import { zodResolver } from '@hookform/resolvers/zod'
import { useEffect, useRef, useState } from 'react'
import { useForm, useWatch } from 'react-hook-form'
import { z } from 'zod'
import { ApiError } from '../../api/client'
import { formatMoney } from '../../format'
import { useActiveObligations, type Obligation } from '../obligations/api'
import {
  isUnknownOutcome,
  RequestTooOldError,
  useCreatePayment,
  type CreatePaymentInput,
  type Payment,
} from './api'
import type { PendingPaymentTracker } from './pendingPayment'

// Amount stays a string from input to request body: no float ever touches it. It is spliced into the
// JSON body as a number, so it must be a valid JSON number: no leading zeros ("01.00" is invalid JSON).
const AMOUNT_PATTERN = /^(0|[1-9]\d{0,14})(\.\d{1,2})?$/

const schema = z.object({
  obligationId: z.string().min(1, 'Choose an obligation'),
  amount: z
    .string()
    .trim()
    .regex(AMOUNT_PATTERN, 'Enter an amount with at most 2 decimal places, e.g. 300.50')
    .refine((value) => Number(value) > 0, 'Amount must be greater than zero'),
  faster: z.boolean(),
})

type FormValues = z.infer<typeof schema>

const TOO_OLD_MESSAGE =
  'This request is too old to retry safely: the server forgets its key after 24 hours, so a retry ' +
  'could pay twice. Check the payments list for it first.'

interface Props {
  onClose: () => void
  onCreated?: (payment: Payment) => void
  /** A request whose outcome is still unknown from an earlier opening: continue it with the same key. */
  resume?: CreatePaymentInput | null
  /**
   * Keeps the request (with its key) from before it is sent until a definite answer, so it survives closing
   * the dialog, leaving the page and reloading the tab (see pendingPayment.ts).
   */
  tracker?: PendingPaymentTracker
  /**
   * Opened from an obligation's page: the payment is for that obligation only, no choice offered. The page
   * passes its own (live) copy, so the dialog never disagrees with the page about the balance or status.
   */
  obligation?: Obligation
}

/**
 * Form state belongs to React Hook Form; obligations come from the TanStack Query cache.
 * The server is the authority on the available amount: the client check is only a hint.
 *
 * Idempotency: the key is created once per payment intent and sent with every attempt. After a failure with
 * an unknown outcome (network, 5xx, 408, 429) the form is frozen and the only way forward is "Retry", which
 * resends exactly the same request with the same key: it either creates the payment or replays the one that
 * was already created. Editing the values would be a different request under the same key (the server
 * answers 409), and closing must not lose the key, so the unresolved request is handed to the page and
 * resumed when the dialog is opened again. While a request is in flight the dialog cannot be closed.
 */
export function CreatePaymentDialog({ onClose, onCreated, resume, tracker, obligation }: Props) {
  const dialogRef = useRef<HTMLDialogElement>(null)
  // The list of choices is needed only when the dialog offers a choice.
  const obligations = useActiveObligations(obligation === undefined)
  const createPayment = useCreatePayment()
  // The request this opening resumed, fixed for the dialog's life: the page's `resume` prop goes null once the
  // request is resolved (e.g. refused), and the form must keep naming the obligation it still targets.
  const [resumedFor] = useState(() => resume ?? null)
  // Lazy initial state: generated once per intent, stable across re-renders and retries.
  const [idempotencyKey] = useState(() => resume?.idempotencyKey ?? crypto.randomUUID())
  // The request whose outcome is unknown; while set, only an identical retry is allowed.
  const [unknownOutcome, setUnknownOutcomeState] = useState<CreatePaymentInput | null>(
    resume ?? null,
  )

  const {
    register,
    handleSubmit,
    control,
    setError,
    formState: { errors, isSubmitting },
  } = useForm<FormValues>({
    resolver: zodResolver(schema),
    defaultValues: resume
      ? {
          obligationId: String(resume.obligationId),
          amount: resume.amount,
          faster: resume.faster ?? false,
        }
      : {
          obligationId: obligation === undefined ? '' : String(obligation.id),
          amount: '',
          faster: false,
        },
  })

  useEffect(() => {
    const dialog = dialogRef.current
    if (dialog && !dialog.open) dialog.showModal?.()
  }, [])

  const selectedId = useWatch({ control, name: 'obligationId' })
  const selected = obligation ?? obligations.data?.items.find((o) => String(o.id) === selectedId)
  // Fixed to an obligation that has since been paid off (the page's copy is live): nothing new can be sent.
  // Retrying an earlier request stays possible: it only learns that request's outcome.
  const closedForNew = obligation !== undefined && obligation.status !== 'Active'

  async function send(input: CreatePaymentInput) {
    // Saved before it is sent: a reload or a closed tab while it is in flight must not lose the key.
    const begun = tracker?.begin(input) ?? 'ok'
    if (begun === 'other-pending') {
      setError('root', {
        message:
          'Another payment has no known outcome yet. Resume that one first: a new payment now could ' +
          'lose track of it.',
      })
      return
    }
    if (begun === 'too-old') {
      setError('root', { message: TOO_OLD_MESSAGE })
      return
    }
    let payment: Payment
    try {
      payment = await createPayment.mutateAsync({
        ...input,
        sendBefore: tracker?.sendBefore(input),
      })
    } catch (error) {
      if (error instanceof RequestTooOldError) {
        // An attempt (e.g. the automatic retry, after the tab was hidden) came too late: nothing was sent.
        tracker?.expire(input)
        setError('root', { message: TOO_OLD_MESSAGE })
        return
      }
      if (isUnknownOutcome(error)) {
        setUnknownOutcomeState(input)
        tracker?.keep(input)
        setError('root', {
          message:
            'We do not know yet whether the payment was created. Retrying is safe: it sends the ' +
            'same request with the same key and cannot create a second payment.',
        })
        return
      }
      // A definite refusal (isUnknownOutcome covers everything that is not an ApiError).
      setUnknownOutcomeState(null)
      tracker?.resolve(input)
      if (!(error instanceof ApiError)) return
      // Server-side rules win: map ProblemDetails back onto the form.
      const amountError = error.fieldErrors.amount?.[0]
      if (amountError) setError('amount', { message: amountError })
      else if (error.code === 'insufficient_available_amount')
        setError('amount', { message: error.message })
      else setError('root', { message: error.message })
      return
    }
    // Outside the request's try: nothing that happens after a 201 may be mistaken for an unknown outcome.
    setUnknownOutcomeState(null)
    tracker?.resolve(input)
    onCreated?.(payment)
    onClose()
  }

  const onSubmit = handleSubmit(async (values) => {
    if (selected && Number(values.amount) > selected.availableAmount) {
      setError('amount', {
        message: `At most ${formatMoney(selected.availableAmount)} is available`,
      })
      return
    }
    await send({
      // Fixed to an obligation: that one, whatever the (unrendered) form field says.
      obligationId: obligation?.id ?? Number(values.obligationId),
      amount: values.amount,
      idempotencyKey,
      faster: values.faster,
    })
  })

  const busy = isSubmitting || createPayment.isPending

  // A request in flight must finish first: closing now would leave its outcome unseen.
  function requestClose() {
    if (!busy) onClose()
  }

  // Reopened with an unresolved request: show why the form is frozen. Only at opening: later the
  // page passes the same request back as `resume`, and the current message must stay.
  const [resumedAtOpening] = useState(() => resume != null)
  useEffect(() => {
    if (resumedAtOpening) {
      setError('root', {
        message:
          'An earlier attempt has no known outcome yet. Retry it (same request, same key) before ' +
          'creating anything else.',
      })
    }
  }, [resumedAtOpening, setError])

  return (
    <dialog
      ref={dialogRef}
      aria-labelledby="create-payment-title"
      onClose={requestClose}
      onCancel={(event) => {
        event.preventDefault()
        requestClose()
      }}
    >
      <form onSubmit={onSubmit} noValidate>
        <h3 id="create-payment-title">New payment</h3>

        <fieldset className="plain" disabled={unknownOutcome !== null}>
          {obligation !== undefined ? (
            <p>
              {obligation.reference} · {obligation.customerName}
              {closedForNew && (
                <span className="field-error"> · paid off: it takes no new payments</span>
              )}
            </p>
          ) : resumedFor ? (
            // A resumed request goes to its stored obligation; that one may no longer be in the active list
            // (paid off since, or beyond the first 100), so it is named here rather than picked in a select.
            <p>
              Obligation:{' '}
              {selected
                ? `${selected.reference} · ${selected.customerName}`
                : `#${resumedFor.obligationId}`}
            </p>
          ) : (
            <label>
              Obligation
              <select
                {...register('obligationId')}
                aria-invalid={errors.obligationId ? true : undefined}
              >
                <option value="">{obligations.isPending ? 'Loading…' : 'Choose…'}</option>
                {obligations.data?.items.map((o) => (
                  <option key={o.id} value={o.id}>
                    {o.reference} · {o.customerName} · {formatMoney(o.availableAmount)} available
                  </option>
                ))}
              </select>
            </label>
          )}
          {errors.obligationId && <p className="field-error">{errors.obligationId.message}</p>}

          <label>
            Amount (USD)
            <input
              {...register('amount')}
              inputMode="decimal"
              autoComplete="off"
              placeholder="0.00"
              aria-invalid={errors.amount ? true : undefined}
            />
          </label>
          {selected && (
            <p className="hint">
              Outstanding {formatMoney(selected.outstandingAmount)}, reserved{' '}
              {formatMoney(selected.reservedAmount)}, available{' '}
              {formatMoney(selected.availableAmount)}
            </p>
          )}
          {errors.amount && <p className="field-error">{errors.amount.message}</p>}
          <label className="checkbox">
            <input type="checkbox" {...register('faster')} />
            Faster payment (decided at once by the provider)
          </label>
        </fieldset>
        {errors.root && (
          <p role="alert" className="field-error">
            {errors.root.message}
          </p>
        )}

        <div className="actions">
          <button type="button" onClick={requestClose} disabled={busy}>
            {unknownOutcome ? 'Close (keep for retry)' : 'Cancel'}
          </button>
          {unknownOutcome ? (
            <button
              type="button"
              className="primary"
              disabled={busy}
              onClick={() => void send(unknownOutcome)}
            >
              {busy ? 'Retrying…' : 'Retry'}
            </button>
          ) : (
            <button type="submit" className="primary" disabled={busy || closedForNew}>
              {busy ? 'Creating…' : 'Create payment'}
            </button>
          )}
        </div>
      </form>
    </dialog>
  )
}
