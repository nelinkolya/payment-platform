import { defineConfig, devices } from '@playwright/test'

/**
 * End-to-end: the real React app → Payment.Api → MockPaymentProvider → webhook → UI.
 *
 * The three servers are started here (or reused if already running locally). The database comes from
 * the environment: docker compose / user secrets locally, a SQL Server service container in CI
 * (ConnectionStrings__Payments / ConnectionStrings__Provider). Both services apply migrations on start.
 */
const isCI = !!process.env.CI
const repo = '../..'

export default defineConfig({
  testDir: './tests',
  fullyParallel: false,
  workers: 1,
  forbidOnly: isCI,
  retries: isCI ? 1 : 0,
  timeout: 60_000,
  expect: { timeout: 15_000 },
  reporter: isCI ? [['list'], ['html', { open: 'never' }]] : 'list',
  use: {
    baseURL: 'http://localhost:5180',
    trace: 'retain-on-failure',
    screenshot: 'only-on-failure',
  },
  projects: [{ name: 'chromium', use: { ...devices['Desktop Chrome'] } }],
  webServer: [
    {
      name: 'api',
      command: `dotnet run --project ${repo}/src/Payment.Api --launch-profile http`,
      url: 'http://localhost:5080/health/ready',
      reuseExistingServer: !isCI,
      timeout: 180_000,
      stdout: 'ignore',
      stderr: 'pipe',
    },
    {
      name: 'provider',
      command: `dotnet run --project ${repo}/src/MockPaymentProvider --launch-profile http`,
      url: 'http://localhost:5090/health/ready',
      reuseExistingServer: !isCI,
      timeout: 180_000,
      stdout: 'ignore',
      stderr: 'pipe',
    },
    {
      name: 'web',
      command: `npm run dev --prefix ${repo}/src/Payment.Web`,
      url: 'http://localhost:5180',
      reuseExistingServer: !isCI,
      timeout: 60_000,
    },
  ],
})
