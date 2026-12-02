import { Link } from 'react-router'
import { formatMoney } from '../../format'
import { useObligations } from './api'

export function ObligationsPage() {
  const obligations = useObligations()

  return (
    <section>
      <div className="toolbar">
        <h2>Obligations</h2>
      </div>
      {obligations.isPending ? (
        <p className="muted">Loading obligations…</p>
      ) : obligations.isError ? (
        <p role="alert" className="error">
          Could not load obligations: {obligations.error.message}
        </p>
      ) : (
        <>
          {obligations.data.totalCount > obligations.data.items.length && (
            // The list is not paged yet: say so instead of silently dropping the rest.
            <p role="status" className="warning">
              Showing the first {obligations.data.items.length} of {obligations.data.totalCount}{' '}
              obligations.
            </p>
          )}
          <table aria-label="Obligations">
            <thead>
              <tr>
                <th>Reference</th>
                <th>Customer</th>
                <th>Status</th>
                <th className="num">Principal</th>
                <th className="num">Outstanding</th>
                <th className="num">Available</th>
              </tr>
            </thead>
            <tbody>
              {obligations.data.items.map((o) => (
                <tr key={o.id}>
                  <td>
                    <Link to={`/obligations/${o.id}`}>{o.reference}</Link>
                  </td>
                  <td>{o.customerName}</td>
                  <td>{o.status === 'PaidOff' ? 'Paid off' : o.status}</td>
                  <td className="num">{formatMoney(o.principalAmount)}</td>
                  <td className="num">{formatMoney(o.outstandingAmount)}</td>
                  <td className="num">{formatMoney(o.availableAmount)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </>
      )}
    </section>
  )
}
