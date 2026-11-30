import { zodResolver } from '@hookform/resolvers/zod'
import { useEffect } from 'react'
import { useForm } from 'react-hook-form'
import { z } from 'zod'
import { ApiError } from '../../api/client'
import {
  useResetSimulation,
  useSimulation,
  useUpdateSimulation,
  type SimulationSettings,
} from './api'

// An empty input is "missing", not 0: z.coerce.number() would turn '' into 0 and silently apply it.
const number = (min: number, max: number) =>
  z.preprocess(
    (v) => (v === '' || v === null || v === undefined ? undefined : Number(v)),
    z.number({ error: 'Required' }).min(min).max(max),
  )
const int = (min: number, max: number) => number(min, max).pipe(z.number().int())

const schema = z.object({
  latencyMs: int(0, 60_000),
  failNextRequests: int(0, 1000),
  failureRate: number(0, 1),
  failureStatusCode: z.coerce.number().refine((v) => [400, 429, 500, 502, 503].includes(v)),
  retryAfterSeconds: z.preprocess(
    (v) => (v === '' || v === null || v === undefined ? null : Number(v)),
    z.number().int().min(0).max(3600).nullable(),
  ),
  timeoutNextRequests: int(0, 1000),
  timeoutMode: z.enum(['beforeProcessing', 'afterCharge']),
  hangMs: int(0, 120_000),
  processingDelayMs: int(0, 600_000),
  declineCents: int(0, 99),
  duplicateWebhooks: int(0, 10),
  outOfOrderWebhooks: z.boolean(),
})

type FormInput = z.input<typeof schema>

/**
 * Chaos controls for MockPaymentProvider. The form edits a draft (React Hook Form); the server's current
 * settings and counters come from TanStack Query and only replace the draft when the form is pristine.
 */
export function SimulationPage() {
  const simulation = useSimulation()
  const update = useUpdateSimulation()
  const reset = useResetSimulation()
  const form = useForm<FormInput, unknown, SimulationSettings>({ resolver: zodResolver(schema) })
  const {
    register,
    handleSubmit,
    reset: resetForm,
    formState: { errors, isDirty, dirtyFields },
  } = form

  // Server → form, unless the user is in the middle of editing.
  const server = simulation.data?.settings
  useEffect(() => {
    if (server && !isDirty) resetForm(toForm(server))
  }, [server, isDirty, resetForm])

  // Send only what the user changed, on top of the server's latest settings: the "next N" counters
  // count down on the server while the form is open, and resending the stale draft value would re-arm them.
  const onSubmit = handleSubmit(async (draft) => {
    const latest = simulation.data?.settings
    if (!latest) return
    const changed = Object.fromEntries(
      Object.keys(dirtyFields).map((key) => [key, draft[key as keyof SimulationSettings]]),
    ) as Partial<SimulationSettings>
    const view = await update.mutateAsync({ ...latest, ...changed })
    resetForm(toForm(view.settings))
  })

  if (simulation.isPending) return <p className="muted">Loading simulation…</p>
  if (simulation.isError)
    return (
      <p role="alert" className="error">
        Provider unavailable:{' '}
        {simulation.error instanceof ApiError ? simulation.error.message : 'network error'}
      </p>
    )

  const stats = simulation.data.stats
  return (
    <section className="simulation">
      <div className="toolbar">
        <h2>Provider simulation</h2>
        <button
          type="button"
          onClick={async () => {
            const view = await reset.mutateAsync()
            resetForm(toForm(view.settings))
          }}
        >
          Reset
        </button>
      </div>

      <p className="muted" aria-label="Provider counters">
        Requests {stats.paymentRequests} · failed {stats.failed} · timed out {stats.timedOut} ·
        replayed {stats.replayed}
      </p>

      <form onSubmit={onSubmit} className="simulation-form" noValidate>
        <fieldset className="plain">
          <legend>Failures</legend>
          <label>
            Fail next requests
            <input type="number" {...register('failNextRequests')} />
          </label>
          <label>
            Failure rate (0–1)
            <input type="number" step="0.05" {...register('failureRate')} />
          </label>
          <label>
            Failure status
            <select {...register('failureStatusCode')}>
              {[400, 429, 500, 502, 503].map((code) => (
                <option key={code} value={code}>
                  {code}
                </option>
              ))}
            </select>
          </label>
          <label>
            Retry-After (s, for 429/503)
            <input type="number" {...register('retryAfterSeconds')} />
          </label>
        </fieldset>

        <fieldset className="plain">
          <legend>Timeouts</legend>
          <label>
            Time out next requests
            <input type="number" {...register('timeoutNextRequests')} />
          </label>
          <label>
            Timeout mode
            <select {...register('timeoutMode')}>
              <option value="afterCharge">After charge (money moved, response lost)</option>
              <option value="beforeProcessing">Before processing (nothing happened)</option>
            </select>
          </label>
          <label>
            Hang (ms)
            <input type="number" {...register('hangMs')} />
          </label>
        </fieldset>

        <fieldset className="plain">
          <legend>Timing and outcome</legend>
          <label>
            Latency (ms)
            <input type="number" {...register('latencyMs')} />
          </label>
          <label>
            Processing delay before webhook (ms)
            <input type="number" {...register('processingDelayMs')} />
          </label>
          <label>
            Decline amounts ending in cents
            <input type="number" {...register('declineCents')} />
          </label>
        </fieldset>

        <fieldset className="plain">
          <legend>Webhooks</legend>
          <label>
            Extra copies of each event
            <input type="number" {...register('duplicateWebhooks')} />
          </label>
          <label className="inline">
            <input type="checkbox" {...register('outOfOrderWebhooks')} />
            Deliver the outcome before “processing” (out of order)
          </label>
        </fieldset>

        {Object.keys(errors).length > 0 && (
          <p role="alert" className="field-error">
            Check the highlighted values: {Object.keys(errors).join(', ')}
          </p>
        )}
        {update.isError && (
          <p role="alert" className="field-error">
            {update.error instanceof ApiError ? update.error.message : 'Could not save'}
          </p>
        )}

        <div className="actions">
          <button type="submit" className="primary" disabled={update.isPending || !isDirty}>
            {update.isPending ? 'Saving…' : 'Apply'}
          </button>
        </div>
      </form>
    </section>
  )
}

function toForm(settings: SimulationSettings): FormInput {
  return { ...settings, retryAfterSeconds: settings.retryAfterSeconds ?? '' }
}
