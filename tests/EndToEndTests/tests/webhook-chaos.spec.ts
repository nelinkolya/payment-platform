import { expect, test } from '@playwright/test'

/**
 * Phase 4b: the provider delivers every event three times and the outcome before "processing".
 * The inbox consumes each event once and the state machine refuses the late "processing", so the
 * payment ends Succeeded and stays there.
 */
const provider = 'http://localhost:5090'

test.afterEach(async ({ request }) => {
  await request.post(`${provider}/simulation/reset`)
})

test('duplicate and out-of-order webhooks leave one correct outcome', async ({ page }) => {
  await page.goto('/simulation')
  await page.getByRole('button', { name: 'Reset' }).click()
  await page.getByLabel('Extra copies of each event').fill('2')
  await page.getByLabel('Deliver the outcome before “processing” (out of order)').check()
  await page.getByRole('button', { name: 'Apply' }).click()
  await expect(page.getByRole('button', { name: 'Apply' })).toBeDisabled()

  await page.getByRole('link', { name: 'Payments' }).click()
  await page.getByRole('button', { name: 'New payment' }).click()
  const dialog = page.getByRole('dialog', { name: 'New payment' })
  const option = dialog.getByRole('option', { name: /LN-1002/ })
  await expect(option).toBeAttached()
  await dialog.getByLabel('Obligation').selectOption((await option.getAttribute('value'))!)
  const cents = String(Math.floor(Math.random() * 99))
    .padStart(2, '0')
    .replace('13', '14')
  const amount = `4.${cents}`
  await dialog.getByLabel('Amount (USD)').fill(amount)
  await dialog.getByRole('button', { name: 'Create payment' }).click()
  await expect(dialog).toBeHidden()

  const status = page.locator('tbody tr', { hasText: `$${amount}` }).first().locator('.status:not(.refund)')
  await expect(status).toHaveText('Succeeded')
  // The late "processing" (and its copies) arrive after the outcome: it must not move back.
  await page.waitForTimeout(2000)
  await page.reload()
  await expect(page.locator('tbody tr', { hasText: `$${amount}` }).first().locator('.status:not(.refund)')).toHaveText(
    'Succeeded',
  )
})
