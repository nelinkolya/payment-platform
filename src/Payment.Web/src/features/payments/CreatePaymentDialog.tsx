import { zodResolver } from '@hookform/resolvers/zod'
import { useEffect, useRef } from 'react'
import { useForm, useWatch } from 'react-hook-form'
import { z } from 'zod'
import { ApiError } from '../../api/client'
import { formatMoney } from '../../format'
import { useActiveObligations } from '../obligations/api'
import { useCreatePayment, type Payment } from './api'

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
})

type FormValues = z.infer<typeof schema>

interface Props {
  onClose: () => void
  onCreated?: (payment: Payment) => void
}

/**
 * Form state belongs to React Hook Form; obligations come from the TanStack Query cache.
 * The server is the authority on the available amount: the client check is only a hint.
 */
export function CreatePaymentDialog({ onClose, onCreated }: Props) {
  const dialogRef = useRef<HTMLDialogElement>(null)
  const obligations = useActiveObligations()
  const createPayment = useCreatePayment()

  const {
    register,
    handleSubmit,
    control,
    setError,
    formState: { errors, isSubmitting },
  } = useForm<FormValues>({
    resolver: zodResolver(schema),
    defaultValues: { obligationId: '', amount: '' },
  })

  useEffect(() => {
    const dialog = dialogRef.current
    if (dialog && !dialog.open) dialog.showModal?.()
  }, [])

  const selectedId = useWatch({ control, name: 'obligationId' })
  const selected = obligations.data?.items.find((o) => String(o.id) === selectedId)

  const onSubmit = handleSubmit(async (values) => {
    if (selected && Number(values.amount) > selected.availableAmount) {
      setError('amount', {
        message: `At most ${formatMoney(selected.availableAmount)} is available`,
      })
      return
    }

    try {
      const payment = await createPayment.mutateAsync({
        obligationId: Number(values.obligationId),
        amount: values.amount,
      })
      onCreated?.(payment)
      onClose()
    } catch (error) {
      if (!(error instanceof ApiError)) {
        setError('root', {
          message: 'Network error: the payment may or may not have been created. Check the list.',
        })
        return
      }
      // Server-side rules win: map ProblemDetails back onto the form.
      const amountError = error.fieldErrors.amount?.[0]
      if (amountError) setError('amount', { message: amountError })
      else if (error.code === 'insufficient_available_amount')
        setError('amount', { message: error.message })
      else setError('root', { message: error.message })
    }
  })

  return (
    <dialog
      ref={dialogRef}
      aria-labelledby="create-payment-title"
      onClose={onClose}
      onCancel={onClose}
    >
      <form onSubmit={onSubmit} noValidate>
        <h3 id="create-payment-title">New payment</h3>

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
        {errors.root && (
          <p role="alert" className="field-error">
            {errors.root.message}
          </p>
        )}

        <div className="actions">
          <button type="button" onClick={onClose}>
            Cancel
          </button>
          <button type="submit" className="primary" disabled={isSubmitting}>
            {isSubmitting ? 'Creating…' : 'Create payment'}
          </button>
        </div>
      </form>
    </dialog>
  )
}
