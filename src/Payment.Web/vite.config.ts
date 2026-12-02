import react from '@vitejs/plugin-react'
import { defineConfig } from 'vitest/config'

const apiUrl = process.env.PAYMENT_API_URL ?? 'http://localhost:5080'
const providerUrl = process.env.MOCK_PROVIDER_URL ?? 'http://localhost:5090'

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
      '/hangfire': { target: apiUrl, changeOrigin: true },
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
