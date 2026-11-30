import { ApiStatus } from './features/system/ApiStatus'

export default function App() {
  return (
    <>
      <header className="app-header">
        <h1>Payment Platform</h1>
        <ApiStatus />
      </header>
      <main>
        <p>The payments dashboard arrives in phase 1.</p>
      </main>
    </>
  )
}
