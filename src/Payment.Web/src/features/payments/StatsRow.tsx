import { formatMoney } from '../../format'
import { usePaymentStats } from './api'

/**
 * Collected / Pending / Failed for the current partner. Server state: computed by the database (GROUP BY),
 * cached by TanStack Query, polled while something is in flight and invalidated after mutations.
 */
export function StatsRow() {
  const { data, isPending, isError } = usePaymentStats()

  if (isPending || isError) {
    return (
      <dl className="stats" aria-busy={isPending}>
        <Stat label="Collected" value="…" />
        <Stat label="Pending" value="…" />
        <Stat label="Failed" value="…" />
      </dl>
    )
  }

  return (
    <dl className="stats">
      <Stat
        label="Collected"
        value={formatMoney(data.collectedAmount)}
        detail={
          data.refundedAmount > 0
            ? `${data.succeededCount} payments, ${formatMoney(data.refundedAmount)} refunded`
            : `${data.succeededCount} payments`
        }
      />
      <Stat
        label="Pending"
        value={formatMoney(data.pendingAmount)}
        detail={`${data.pendingCount} payments`}
      />
      <Stat
        label="Failed"
        value={formatMoney(data.failedAmount)}
        detail={`${data.failedCount} payments`}
      />
    </dl>
  )
}

function Stat({ label, value, detail }: { label: string; value: string; detail?: string }) {
  return (
    <div className={`stat stat-${label.toLowerCase()}`}>
      <dt>{label}</dt>
      <dd>
        <span className="stat-value">{value}</span>
        {detail && <span className="muted">{detail}</span>}
      </dd>
    </div>
  )
}
