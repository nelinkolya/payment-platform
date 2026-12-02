import { useState } from 'react'
import { formatDate, formatMoney } from '../../format'
import { isEditable, useCancelInstalment, useMakeDueNow, useSchedule } from './api'
import { CreateScheduleForm } from './CreateScheduleForm'
import { EditInstalmentDialog } from './EditInstalmentDialog'

/** The obligation's payment schedule: create it, then edit or cancel planned instalments. */
export function ScheduleSection({ obligationId }: { obligationId: number }) {
  const schedule = useSchedule(obligationId)
  const cancel = useCancelInstalment()
  const dueNow = useMakeDueNow()
  // Which instalment the edit dialog is open for: only its id (UI state). The instalment itself is read from
  // the query cache, so a refresh (e.g. after a 409) reaches the open dialog too.
  const [editingId, setEditingId] = useState<string | null>(null)
  // Gone or no longer editable (trimmed by an early repayment, cancelled elsewhere): the dialog closes, and
  // the id is forgotten so it cannot reopen by itself later.
  const editing =
    schedule.data?.instalments.find((i) => i.id === editingId && isEditable(i.status)) ?? null
  // Adjusting state while rendering (React's documented pattern), not in an effect: no extra commit.
  if (editingId !== null && schedule.data !== undefined && editing === null) setEditingId(null)

  if (schedule.isPending) return <p className="muted">Loading schedule…</p>
  if (schedule.isError)
    return (
      <p role="alert" className="error">
        Could not load the schedule: {schedule.error.message}
      </p>
    )
  if (schedule.data === null) return <CreateScheduleForm obligationId={obligationId} />

  const s = schedule.data

  return (
    <>
      <dl className="stats" aria-label="Schedule totals">
        <div className="stat">
          <dt>Still to collect</dt>
          <dd className="stat-value">{formatMoney(s.plannedAmount)}</dd>
        </div>
        <div className="stat">
          <dt>Outstanding</dt>
          <dd className="stat-value">{formatMoney(s.outstandingAmount)}</dd>
        </div>
        <div className="stat">
          <dt>Not scheduled</dt>
          <dd className="stat-value">{formatMoney(s.unscheduledAmount)}</dd>
        </div>
      </dl>
      {cancel.isError && (
        <p role="alert" className="error">
          {cancel.error.message}
        </p>
      )}
      {dueNow.isError && (
        <p role="alert" className="error">
          {dueNow.error.message}
        </p>
      )}
      <table aria-label="Instalments">
        <thead>
          <tr>
            <th>#</th>
            <th>Due date</th>
            <th className="num">Amount</th>
            <th>Status</th>
            <th>Changed by</th>
            <th />
          </tr>
        </thead>
        <tbody>
          {s.instalments.map((i) => (
            <tr key={i.id}>
              <td>{i.sequence}</td>
              <td>
                {formatDate(i.dueDate)}
                {i.dueDate !== i.nominalDate && (
                  <span className="hint" title="Moved from a weekend or bank holiday">
                    {' '}
                    (from {formatDate(i.nominalDate)})
                  </span>
                )}
              </td>
              <td className="num">{formatMoney(i.amount)}</td>
              <td>
                <span className={`status status-${i.status.toLowerCase()}`}>{i.status}</span>
              </td>
              <td>{i.updatedBy ?? '—'}</td>
              <td className="row-actions">
                {isEditable(i.status) && (
                  <div>
                    <button type="button" onClick={() => setEditingId(i.id)}>
                      Edit
                    </button>
                    <button
                      type="button"
                      aria-label={`Cancel instalment ${i.sequence}`}
                      disabled={cancel.isPending}
                      onClick={() =>
                        cancel.mutate({ obligationId, instalmentId: i.id, version: i.version })
                      }
                    >
                      Cancel
                    </button>
                    {/* A test tool, in development builds only: see the scheduled debit happen now. */}
                    {import.meta.env.DEV && (
                      <button
                        type="button"
                        className="dev"
                        aria-label={`Make instalment ${i.sequence} due now (development)`}
                        title="Development only: make this instalment due today and run the collection now"
                        disabled={dueNow.isPending}
                        onClick={() =>
                          dueNow.mutate({ obligationId, instalmentId: i.id, version: i.version })
                        }
                      >
                        Due now
                      </button>
                    )}
                  </div>
                )}
              </td>
            </tr>
          ))}
        </tbody>
      </table>
      {editing && (
        <EditInstalmentDialog
          obligationId={obligationId}
          instalment={editing}
          onClose={() => setEditingId(null)}
        />
      )}
    </>
  )
}
