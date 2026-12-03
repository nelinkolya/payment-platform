import react from '@vitejs/plugin-react'
import { defineConfig } from 'vitest/config'

const apiUrl = process.env.PAYMENT_API_URL ?? 'http://localhost:5080'
const providerUrl = process.env.MOCK_PROVIDER_URL ?? 'http://localhost:5090'
// Aspire Dashboard (docker compose): traces, metrics and logs of all services.
const aspireDashboardUrl = process.env.ASPIRE_DASHBOARD_URL ?? 'http://localhost:18888'

// https://vite.dev/config/
export default defineConfig({
  plugins: [react()],
  // Development tools linked from the menu in dev builds, each opened on its own address (not proxied): the
  // API's Hangfire dashboard answers local requests only, and through a proxy every caller would look local.
  define: {
    __HANGFIRE_DASHBOARD_URL__: JSON.stringify(`${apiUrl}/hangfire`),
    __ASPIRE_DASHBOARD_URL__: JSON.stringify(aspireDashboardUrl),
  },
  server: {
    port: 5180,
    strictPort: true,
    proxy: {
      '/api': { target: apiUrl, changeOrigin: true },
      '/health': { target: apiUrl, changeOrigin: true },
      '/hubs': { target: apiUrl, changeOrigin: true, ws: true },
      // MockPaymentProvider's simulation controls (dev only; the provider has no public UI).
      '/provider': {
        target: providerUrl,
        changeOrigin: true,
        rewrite: (path) => path.replace(/^\/provider/, ''),
      },
    },
  },
  test: {
    environment: 'jsdom',
    setupFiles: ['./src/test/setup.ts'],
    restoreMocks: true,
    unstubEnvs: true, // vi.stubEnv is undone after every test, even a failed one
  },
})
