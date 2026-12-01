import { useState } from 'react'
import { formatDate, formatMoney } from '../../format'
import { useCancelInstalment, useSchedule, type Instalment } from './api'
import { CreateScheduleForm } from './CreateScheduleForm'
import { EditInstalmentDialog } from './EditInstalmentDialog'

/** The obligation's payment schedule: create it, then edit or cancel planned instalments. */
export function ScheduleSection({ obligationId }: { obligationId: number }) {
  const schedule = useSchedule(obligationId)
  const cancel = useCancelInstalment()
  // Which instalment the edit dialog is open for: local UI state.
  const [editing, setEditing] = useState<Instalment | null>(null)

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
          <dt>Planned</dt>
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
                {i.status === 'Planned' && (
                  <>
                    <button type="button" onClick={() => setEditing(i)}>
                      Edit
                    </button>
                    <button
                      type="button"
                      aria-label={`Cancel instalment ${i.sequence}`}
                      disabled={cancel.isPending}
                      onClick={() => cancel.mutate({ obligationId, instalmentId: i.id })}
                    >
                      Cancel
                    </button>
                  </>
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
          onClose={() => setEditing(null)}
        />
      )}
    </>
  )
}
