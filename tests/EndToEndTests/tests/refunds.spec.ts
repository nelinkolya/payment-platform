import { expect, test } from '@playwright/test'

/**
 * Phase 4e (ADR 0009): a full refund of a succeeded payment, end to end. The API submits it to the real mock
 * provider through the outbox, the provider decides it and sends refund.succeeded, and the row shows the refund
 * without a reload (the page polls while a payment or its refund is in flight).
 *
 * The database is shared across runs: a random amount and the newest matching row, as in payments.spec.ts.
 */

function successAmount(): string {
  const dollars = 1 + Math.floor(Math.random() * 9)
  let cents = Math.floor(Math.random() * 100)
  if (cents === 13) cents = 14 // the provider's decline trigger
  return `${dollars}.${String(cents).padStart(2, '0')}`
}

test.beforeEach(async ({ page }) => {
  await page.goto('/payments')
  await expect(page.getByText('API: ready')).toBeVisible()
  await expect(page.getByRole('heading', { name: 'Payments' })).toBeVisible()
})

test('a succeeded payment can be refunded once, and the refund succeeds', async ({ page }) => {
  const amount = successAmount()

  await page.getByRole('button', { name: 'New payment' }).click()
  const create = page.getByRole('dialog', { name: 'New payment' })
  const option = create.getByRole('option', { name: /LN-1002/ })
  await expect(option).toBeAttached()
  await create.getByLabel('Obligation').selectOption((await option.getAttribute('value'))!)
  await create.getByLabel('Amount (USD)').fill(amount)
  await create.getByRole('button', { name: 'Create payment' }).click()
  await expect(create).toBeHidden()

  const row = page.locator('tbody tr', { hasText: `$${amount}` }).first()
  await expect(row.locator('.status:not(.refund)')).toHaveText('Succeeded')

  await row.getByRole('button', { name: /^Refund payment of/ }).click()
  const refund = page.getByRole('dialog', { name: 'Refund payment' })
  await expect(refund).toContainText(`$${amount}`)
  await refund.getByRole('button', { name: 'Refund' }).click()
  await expect(refund).toBeHidden()

  // Requested/Processing first, then the provider's webhook settles it.
  await expect(row.locator('.status.refund')).toHaveText('Refund Succeeded')
  // Only one refund per payment: the action is gone.
  await expect(row.getByRole('button', { name: /^Refund payment of/ })).toHaveCount(0)
})
