import react from '@vitejs/plugin-react'
import { defineConfig } from 'vitest/config'

const apiUrl = process.env.PAYMENT_API_URL ?? 'http://localhost:5080'
const providerUrl = process.env.MOCK_PROVIDER_URL ?? 'http://localhost:5090'

/**
 * Hangfire's dashboard trusts a loopback caller, and through this proxy every caller reaches the API from
 * loopback. So the proxy itself lets only local callers through: with `--host` (the UI opened from a phone)
 * nobody else on the network gets the dashboard.
 */
function isLocal(address: string | undefined): boolean {
  return address === '127.0.0.1' || address === '::1' || address === '::ffff:127.0.0.1'
}

// https://vite.dev/config/
export default defineConfig({
  plugins: [react()],
  server: {
    port: 5180,
    strictPort: true,
    proxy: {
      '/api': { target: apiUrl, changeOrigin: true },
      '/health': { target: apiUrl, changeOrigin: true },
      '/hubs': { target: apiUrl, changeOrigin: true, ws: true },
      // The API's Hangfire dashboard (Development only, local requests only): linked from the menu in dev builds.
      '^/hangfire(/|$)': {
        target: apiUrl,
        changeOrigin: true,
        bypass: (req, res) => {
          if (isLocal(req.socket.remoteAddress)) return undefined
          if (res) {
            res.statusCode = 403
            res.end('The Hangfire dashboard answers local requests only.')
          }
          return false
        },
      },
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
  },
})
