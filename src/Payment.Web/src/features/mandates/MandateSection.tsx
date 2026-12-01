import { zodResolver } from '@hookform/resolvers/zod'
import { useState } from 'react'
import { useForm } from 'react-hook-form'
import { z } from 'zod'
import { ApiError } from '../../api/client'
import { formatDateTime } from '../../format'
import { isUnknownOutcome } from '../payments/api'
import { useCreateMandate, useMandate, useRevokeMandate, type Mandate } from './api'

const schema = z.object({
  accountLast4: z
    .string()
    .trim()
    .regex(/^\d{4}$/, 'Enter the last 4 digits of the bank account'),
})

type FormValues = z.infer<typeof schema>

/** The obligation's direct-debit mandate: register one, see its state, revoke it (ADR 0015). */
export function MandateSection({
  obligationId,
  obligationActive,
}: {
  obligationId: number
  /** Only an active obligation can get a mandate (a paid-off one would answer 409). */
  obligationActive: boolean
}) {
  const mandate = useMandate(obligationId)

  if (mandate.isPending) return <p className="muted">Loading mandate…</p>
  if (mandate.isError)
    return (
      <p role="alert" className="error">
        Could not load the mandate: {mandate.error.message}
      </p>
    )

  const m = mandate.data
  const live = m !== null && (m.status === 'Pending' || m.status === 'Active')
  return (
    <div aria-label="Mandate">
      {m && <MandateState mandate={m} />}
      {!live && obligationActive && (
        <CreateMandateForm key={m?.id ?? 'none'} obligationId={obligationId} />
      )}
      {!live && !obligationActive && <p className="muted">The obligation is paid off.</p>}
    </div>
  )
}

function MandateState({ mandate }: { mandate: Mandate }) {
  const revoke = useRevokeMandate()
  return (
    <div className="mandate">
      <p>
        <span className={`status status-${mandate.status.toLowerCase()}`}>{mandate.status}</span>{' '}
        account ending {mandate.accountLast4}, created by {mandate.createdBy}{' '}
        {formatDateTime(mandate.createdAt)}
        {mandate.status === 'Pending' && ' — registering with the provider…'}
        {mandate.status === 'Failed' && ` — ${mandate.failureReason ?? 'refused'}`}
        {mandate.status === 'Revoked' &&
          ` — revoked by ${mandate.revokedBy ?? '?'}${
            mandate.providerRevokedAt ? '' : ' (provider not yet confirmed)'
          }`}
      </p>
      {mandate.status === 'Active' && (
        <button
          type="button"
          disabled={revoke.isPending}
          onClick={() =>
            revoke.mutate({ obligationId: mandate.obligationId, mandateId: mandate.id })
          }
        >
          {revoke.isPending ? 'Revoking…' : 'Revoke mandate'}
        </button>
      )}
      {revoke.isError && (
        <p role="alert" className="error">
          {revoke.error.message}
        </p>
      )}
    </div>
  )
}

/** One Idempotency-Key per form; after an unknown outcome only "Retry" with the same key is offered. */
function CreateMandateForm({ obligationId }: { obligationId: number }) {
  const create = useCreateMandate()
  const [idempotencyKey] = useState(() => crypto.randomUUID())
  const [unknown, setUnknown] = useState<string | null>(null)
  const {
    register,
    handleSubmit,
    setError,
    formState: { errors, isSubmitting },
  } = useForm<FormValues>({ resolver: zodResolver(schema), defaultValues: { accountLast4: '' } })

  async function send(accountLast4: string) {
    try {
      await create.mutateAsync({ obligationId, accountLast4, idempotencyKey })
      setUnknown(null)
    } catch (error) {
      if (isUnknownOutcome(error)) {
        setUnknown(accountLast4)
        setError('root', {
          message:
            'We do not know yet whether the mandate was created. Retrying is safe (same key).',
        })
        return
      }
      setUnknown(null)
      if (!(error instanceof ApiError)) return
      setError(error.code === 'invalid_account' ? 'accountLast4' : 'root', {
        message: error.message,
      })
    }
  }

  const busy = isSubmitting || create.isPending
  return (
    <form
      aria-label="Create mandate"
      className="schedule-form"
      noValidate
      onSubmit={handleSubmit((values) => send(values.accountLast4))}
    >
      <fieldset className="plain inline" disabled={unknown !== null}>
        <label>
          Account (last 4 digits)
          <input
            {...register('accountLast4')}
            inputMode="numeric"
            autoComplete="off"
            maxLength={4}
            aria-invalid={errors.accountLast4 ? true : undefined}
          />
        </label>
      </fieldset>
      {errors.accountLast4 && <p className="field-error">{errors.accountLast4.message}</p>}
      {errors.root && (
        <p role="alert" className="field-error">
          {errors.root.message}
        </p>
      )}
      <div className="actions start">
        {unknown ? (
          <button
            type="button"
            className="primary"
            disabled={busy}
            onClick={() => void send(unknown)}
          >
            {busy ? 'Retrying…' : 'Retry'}
          </button>
        ) : (
          <button type="submit" className="primary" disabled={busy}>
            {busy ? 'Creating…' : 'Create mandate'}
          </button>
        )}
      </div>
    </form>
  )
}
