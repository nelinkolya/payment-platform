import { Navigate, Route, Routes } from 'react-router'
import { PaymentsPage } from './features/payments/PaymentsPage'
import { ApiStatus } from './features/system/ApiStatus'
import { useIdentityStore } from './identity/identityStore'
import { IdentitySwitcher } from './identity/IdentitySwitcher'

export default function App() {
  const hasIdentity = useIdentityStore((s) => s.identity !== null)

  return (
    <>
      <header className="app-header">
        <h1>Payment Platform</h1>
        <IdentitySwitcher />
        <ApiStatus />
      </header>
      <main>
        {hasIdentity ? (
          <Routes>
            <Route path="/payments" element={<PaymentsPage />} />
            <Route path="*" element={<Navigate to="/payments" replace />} />
          </Routes>
        ) : (
          <p className="muted">Loading identities…</p>
        )}
      </main>
    </>
  )
}
