import { expect, test, type Page } from '@playwright/test'

/**
 * Phase 1 acceptance (docs/spec.md §10): create a payment in the UI, the provider processes it,
 * its webhook reaches the API, and the list shows the final status without a manual reload.
 *
 * The database may already hold payments from earlier runs, so each test uses an amount unlikely to
 * repeat and looks at the newest matching row (the list is newest first).
 */

/** A random amount between $1.00 and $9.99 whose cents are not the provider's decline trigger (.13). */
function successAmount(): string {
  const dollars = 1 + Math.floor(Math.random() * 9)
  let cents = Math.floor(Math.random() * 100)
  if (cents === 13) cents = 14
  return `${dollars}.${String(cents).padStart(2, '0')}`
}

function display(amount: string): string {
  return `$${amount}`
}

async function createPayment(page: Page, amount: string) {
  await page.getByRole('button', { name: 'New payment' }).click()
  const dialog = page.getByRole('dialog', { name: 'New payment' })
  const option = dialog.getByRole('option', { name: /LN-1002/ })
  await expect(option).toBeAttached()
  await dialog.getByLabel('Obligation').selectOption((await option.getAttribute('value'))!)
  await dialog.getByLabel('Amount (USD)').fill(amount)
  await dialog.getByRole('button', { name: 'Create payment' }).click()
  await expect(dialog).toBeHidden()
}

function newestRowWith(page: Page, amount: string) {
  return page.locator('tbody tr', { hasText: display(amount) }).first()
}

test.beforeEach(async ({ page }) => {
  await page.goto('/payments')
  await expect(page.getByText('API: ready')).toBeVisible()
  await expect(page.getByRole('heading', { name: 'Payments' })).toBeVisible()
})

test('a payment approved by the provider becomes Succeeded without reloading', async ({ page }) => {
  const amount = successAmount()

  await createPayment(page, amount)

  const row = newestRowWith(page, amount)
  await expect(row).toBeVisible()
  await expect(row).toContainText('LN-1002')
  await expect(row).toContainText('alice')
  // Processing first, then the webhook flips it; the page polls while a payment is in flight.
  await expect(row.locator('.status:not(.refund)')).toHaveText('Succeeded')
})

test('a payment declined by the provider becomes Failed and shows the reason', async ({ page }) => {
  const amount = `${1 + Math.floor(Math.random() * 9)}.13`

  await createPayment(page, amount)

  const status = newestRowWith(page, amount).locator('.status:not(.refund)')
  await expect(status).toHaveText('Failed')
  await expect(status).toHaveAttribute('title', 'insufficient_funds')
})

test('an amount with more than two decimal places is rejected in the form', async ({ page }) => {
  await page.getByRole('button', { name: 'New payment' }).click()
  const dialog = page.getByRole('dialog', { name: 'New payment' })
  const option = dialog.getByRole('option', { name: /LN-1002/ })
  await expect(option).toBeAttached()
  await dialog.getByLabel('Obligation').selectOption((await option.getAttribute('value'))!)
  await dialog.getByLabel('Amount (USD)').fill('10.005')
  await dialog.getByRole('button', { name: 'Create payment' }).click()

  await expect(dialog.getByText(/at most 2 decimal places/)).toBeVisible()
})

test('the status filter is kept in the URL', async ({ page }) => {
  await page.getByLabel('Status filter').selectOption('Failed')

  await expect(page).toHaveURL(/status=Failed/)
  await page.reload()
  await expect(page.getByLabel('Status filter')).toHaveValue('Failed')
})
