import { zodResolver } from '@hookform/resolvers/zod'
import { useState } from 'react'
import { useForm } from 'react-hook-form'
import { z } from 'zod'
import { ApiError } from '../../api/client'
import { isUnknownOutcome } from '../payments/api'
import { earliestDueDate, useCreateSchedule, type CreateScheduleInput } from './api'

const schema = z.object({
  instalmentCount: z
    .string()
    .trim()
    .regex(/^\d{1,2}$/, 'Enter a whole number from 1 to 60')
    .refine((v) => Number(v) >= 1 && Number(v) <= 60, 'Enter a whole number from 1 to 60'),
  firstDueDate: z.string().regex(/^\d{4}-\d{2}-\d{2}$/, 'Choose the first due date'),
})

type FormValues = z.infer<typeof schema>

const FIELD_BY_CODE: Record<string, keyof FormValues> = {
  invalid_instalment_count: 'instalmentCount',
  instalment_too_small: 'instalmentCount',
  invalid_due_date: 'firstDueDate',
  calendar_not_available: 'firstDueDate',
}

/**
 * Splits the outstanding amount into monthly instalments (ADR 0014). One Idempotency-Key per form; after an
 * unknown outcome the form is frozen and only "Retry" (same request, same key) is offered. A definite refusal
 * does not consume the key on the server, so the operator may correct the values and send again.
 */
export function CreateScheduleForm({ obligationId }: { obligationId: number }) {
  const createSchedule = useCreateSchedule()
  const [idempotencyKey] = useState(() => crypto.randomUUID())
  const [unknownOutcome, setUnknownOutcome] = useState<CreateScheduleInput | null>(null)
  const {
    register,
    handleSubmit,
    setError,
    formState: { errors, isSubmitting },
  } = useForm<FormValues>({
    resolver: zodResolver(schema),
    defaultValues: { instalmentCount: '12', firstDueDate: '' },
  })

  async function send(input: CreateScheduleInput) {
    try {
      await createSchedule.mutateAsync(input)
      setUnknownOutcome(null)
    } catch (error) {
      if (isUnknownOutcome(error)) {
        setUnknownOutcome(input)
        setError('root', {
          message:
            'We do not know yet whether the schedule was created. Retrying is safe: it sends the same ' +
            'request with the same key.',
        })
        return
      }
      setUnknownOutcome(null)
      if (!(error instanceof ApiError)) return
      const field = error.code ? FIELD_BY_CODE[error.code] : undefined
      setError(field ?? 'root', { message: error.message })
    }
  }

  const onSubmit = handleSubmit((values) =>
    send({
      obligationId,
      instalmentCount: Number(values.instalmentCount),
      firstDueDate: values.firstDueDate,
      idempotencyKey,
    }),
  )
  const busy = isSubmitting || createSchedule.isPending

  return (
    <form onSubmit={onSubmit} noValidate className="schedule-form" aria-label="Create schedule">
      <p className="hint">
        No schedule yet. The outstanding amount is split into monthly instalments; a date on a
        weekend or bank holiday moves to the next working day.
      </p>
      <fieldset className="plain inline" disabled={unknownOutcome !== null}>
        <label>
          Instalments
          <input
            {...register('instalmentCount')}
            inputMode="numeric"
            aria-invalid={errors.instalmentCount ? true : undefined}
          />
        </label>
        <label>
          First due date
          <input
            type="date"
            min={earliestDueDate()}
            {...register('firstDueDate')}
            aria-invalid={errors.firstDueDate ? true : undefined}
          />
        </label>
      </fieldset>
      {errors.instalmentCount && <p className="field-error">{errors.instalmentCount.message}</p>}
      {errors.firstDueDate && <p className="field-error">{errors.firstDueDate.message}</p>}
      {errors.root && (
        <p role="alert" className="field-error">
          {errors.root.message}
        </p>
      )}
      <div className="actions start">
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
          <button type="submit" className="primary" disabled={busy}>
            {busy ? 'Creating…' : 'Create schedule'}
          </button>
        )}
      </div>
    </form>
  )
}
