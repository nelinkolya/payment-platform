import { zodResolver } from '@hookform/resolvers/zod'
import { useEffect, useRef } from 'react'
import { useForm } from 'react-hook-form'
import { z } from 'zod'
import { ApiError } from '../../api/client'
import { earliestDueDate, useChangeInstalment, type Instalment } from './api'

// The same amount rule as a payment: a string all the way into the JSON body, never a float.
const AMOUNT_PATTERN = /^(0|[1-9]\d{0,14})(\.\d{1,2})?$/

const schema = z.object({
  dueDate: z.string().regex(/^\d{4}-\d{2}-\d{2}$/, 'Choose a date'),
  amount: z
    .string()
    .trim()
    .regex(AMOUNT_PATTERN, 'Enter an amount with at most 2 decimal places, e.g. 250.50')
    .refine((value) => Number(value) > 0, 'Amount must be greater than zero'),
})

type FormValues = z.infer<typeof schema>

const FIELD_BY_CODE: Record<string, keyof FormValues> = {
  invalid_due_date: 'dueDate',
  not_a_business_day: 'dueDate',
  calendar_not_available: 'dueDate',
  invalid_amount: 'amount',
  schedule_exceeds_outstanding: 'amount',
}

interface Props {
  obligationId: number
  instalment: Instalment
  onClose: () => void
}

/**
 * Moves an instalment and/or changes its amount. The server checks the working day and that the plan stays
 * within what is owed. Phase 6: last write wins — the form is not checked against the version it was opened
 * on (phase 7 adds If-Match).
 */
export function EditInstalmentDialog({ obligationId, instalment, onClose }: Props) {
  const dialogRef = useRef<HTMLDialogElement>(null)
  const change = useChangeInstalment()
  const {
    register,
    handleSubmit,
    setError,
    reset,
    getFieldState,
    getValues,
    clearErrors,
    formState: { errors, isSubmitting },
  } = useForm<FormValues>({
    resolver: zodResolver(schema),
    defaultValues: { dueDate: instalment.dueDate, amount: instalment.amount.toFixed(2) },
  })

  // The schedule refreshed while the dialog is open (another operator, a trim): fields still at their original
  // value ("clean" in React Hook Form terms) follow the server, so saving only a new date does not send back
  // an amount that is no longer there; an error on such a field no longer describes it and goes too.
  useEffect(() => {
    const values = { dueDate: instalment.dueDate, amount: instalment.amount.toFixed(2) }
    const before = getValues()
    reset(values, { keepDirtyValues: true, keepErrors: true })
    let outdated = false
    for (const name of ['dueDate', 'amount'] as const) {
      if (
        !getFieldState(name).isDirty &&
        before[name] !== values[name] &&
        getFieldState(name).error
      ) {
        clearErrors(name)
        outdated = true
      }
    }
    // The refusal was about values that are no longer there: say what happened instead of hiding it.
    if (outdated) {
      setError('root', {
        message:
          'The instalment changed meanwhile (another operator or a payment). Check the values and save again.',
      })
    }
  }, [
    instalment.dueDate,
    instalment.amount,
    reset,
    getFieldState,
    getValues,
    clearErrors,
    setError,
  ])

  useEffect(() => {
    const dialog = dialogRef.current
    if (dialog && !dialog.open) dialog.showModal?.()
  }, [])

  const onSubmit = handleSubmit(async (values) => {
    try {
      await change.mutateAsync({
        obligationId,
        instalmentId: instalment.id,
        dueDate: values.dueDate,
        amount: values.amount,
      })
      onClose()
    } catch (error) {
      if (!(error instanceof ApiError)) {
        setError('root', {
          message: 'The change could not be sent. Check the schedule and try again.',
        })
        return
      }
      const field =
        (error.fieldErrors.amount ? 'amount' : undefined) ??
        (error.code ? FIELD_BY_CODE[error.code] : undefined)
      setError(field ?? 'root', { message: error.fieldErrors.amount?.[0] ?? error.message })
    }
  })

  const busy = isSubmitting || change.isPending
  function requestClose() {
    if (!busy) onClose()
  }

  return (
    <dialog
      ref={dialogRef}
      aria-labelledby="edit-instalment-title"
      onClose={requestClose}
      onCancel={(event) => {
        event.preventDefault()
        requestClose()
      }}
    >
      <form onSubmit={onSubmit} noValidate>
        <h3 id="edit-instalment-title">Instalment {instalment.sequence}</h3>
        <fieldset className="plain">
          <label>
            Due date
            <input
              type="date"
              min={earliestDueDate()}
              {...register('dueDate')}
              aria-invalid={errors.dueDate ? true : undefined}
            />
          </label>
          {errors.dueDate && <p className="field-error">{errors.dueDate.message}</p>}
          <label>
            Amount (USD)
            <input
              {...register('amount')}
              inputMode="decimal"
              autoComplete="off"
              aria-invalid={errors.amount ? true : undefined}
            />
          </label>
          {errors.amount && <p className="field-error">{errors.amount.message}</p>}
        </fieldset>
        {errors.root && (
          <p role="alert" className="field-error">
            {errors.root.message}
          </p>
        )}
        <div className="actions">
          <button type="button" onClick={requestClose} disabled={busy}>
            Close
          </button>
          <button type="submit" className="primary" disabled={busy}>
            {busy ? 'Saving…' : 'Save'}
          </button>
        </div>
      </form>
    </dialog>
  )
}
