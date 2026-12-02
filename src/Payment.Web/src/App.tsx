import { NavLink, Navigate, Route, Routes } from 'react-router'
import { ObligationPage } from './features/obligations/ObligationPage'
import { ObligationsPage } from './features/obligations/ObligationsPage'
import { PaymentsPage } from './features/payments/PaymentsPage'
import { SimulationPage } from './features/simulation/SimulationPage'
import { ApiStatus } from './features/system/ApiStatus'
import { useIdentityStore } from './identity/identityStore'
import { IdentitySwitcher } from './identity/IdentitySwitcher'
import { useLiveUpdates } from './live/useLiveUpdates'

export default function App() {
  const hasIdentity = useIdentityStore((s) => s.identity !== null)
  useLiveUpdates()

  return (
    <>
      <header className="app-header">
        <h1>Payment Platform</h1>
        <nav className="app-nav">
          <NavLink to="/payments">Payments</NavLink>
          <NavLink to="/obligations">Obligations</NavLink>
          <NavLink to="/simulation">Provider simulation</NavLink>
          {/* The API's background jobs (Development only): a separate app on the API, in a new tab. */}
          {import.meta.env.DEV && (
            <a href={__HANGFIRE_DASHBOARD_URL__} target="_blank" rel="noreferrer">
              Hangfire ↗
            </a>
          )}
          {/* Traces, metrics and logs of all services (Aspire Dashboard, docker compose). */}
          {import.meta.env.DEV && (
            <a href={__ASPIRE_DASHBOARD_URL__} target="_blank" rel="noreferrer">
              Aspire ↗
            </a>
          )}
        </nav>
        <IdentitySwitcher />
        <ApiStatus />
      </header>
      <main>
        {hasIdentity ? (
          <Routes>
            <Route path="/payments" element={<PaymentsPage />} />
            <Route path="/obligations" element={<ObligationsPage />} />
            <Route path="/obligations/:id" element={<ObligationPage />} />
            <Route path="/simulation" element={<SimulationPage />} />
            <Route path="*" element={<Navigate to="/payments" replace />} />
          </Routes>
        ) : (
          <p className="muted">Loading identities…</p>
        )}
      </main>
    </>
  )
}
