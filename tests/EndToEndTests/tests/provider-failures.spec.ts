import { expect, test } from '@playwright/test'

/**
 * Phase 4a: the provider fails transiently, the API retries with the same idempotency key, and the
 * customer sees one successful payment. Driven entirely through the dashboard.
 */
const provider = 'http://localhost:5090'

test.afterEach(async ({ request }) => {
  await request.post(`${provider}/simulation/reset`)
})

test('a payment survives two provider 503s thanks to retries', async ({ page }) => {
  await page.goto('/simulation')
  // Wait for the reset to come back: its answer resets the form, and would wipe values typed before it.
  await Promise.all([
    page.waitForResponse((r) => r.url().includes('/simulation/reset') && r.ok()),
    page.getByRole('button', { name: 'Reset' }).click(),
  ])
  await expect(page.getByLabel('Fail next requests')).toHaveValue('0')
  const failNext = page.getByLabel('Fail next requests')
  await failNext.fill('2')
  await page.getByLabel('Failure status').selectOption('503')
  await page.getByRole('button', { name: 'Apply' }).click()
  await expect(page.getByRole('button', { name: 'Apply' })).toBeDisabled() // saved, form pristine

  await page.getByRole('link', { name: 'Payments' }).click()
  await page.getByRole('button', { name: 'New payment' }).click()
  const dialog = page.getByRole('dialog', { name: 'New payment' })
  const option = dialog.getByRole('option', { name: /LN-1002/ })
  await expect(option).toBeAttached()
  await dialog.getByLabel('Obligation').selectOption((await option.getAttribute('value'))!)
  const cents = String(Math.floor(Math.random() * 99)).padStart(2, '0').replace('13', '14')
  const amount = `3.${cents}`
  await dialog.getByLabel('Amount (USD)').fill(amount)
  await dialog.getByRole('button', { name: 'Create payment' }).click()
  await expect(dialog).toBeHidden()

  const row = page.locator('tbody tr', { hasText: `$${amount}` }).first()
  await expect(row.locator('.status:not(.refund)')).toHaveText('Succeeded')

  await page.getByRole('link', { name: 'Provider simulation' }).click()
  await expect(page.getByLabel('Provider counters')).toContainText('failed 2')
})
