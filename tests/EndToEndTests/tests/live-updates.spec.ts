import { expect, test, type Browser, type Page } from '@playwright/test'

/**
 * Phase 7b (ADR 0018): a change made in one browser appears in another without a reload. The list does not
 * poll when nothing on it is in flight, so only the live hint can bring the new row. Then the second browser
 * loses its connection while a change happens: after it reconnects it refetches and shows that change too.
 */

async function operatorPage(browser: Browser, operator: 'alice' | 'bob'): Promise<Page> {
  const context = await browser.newContext()
  await context.addInitScript((op) => {
    localStorage.setItem(
      'payment-platform.identity',
      JSON.stringify({ state: { identity: { partner: 'acme', operator: op } }, version: 0 }),
    )
  }, operator)
  return context.newPage()
}

function amount(): string {
  const cents = 14 + Math.floor(Math.random() * 80) // never .13, the provider's decline trigger
  return `${1 + Math.floor(Math.random() * 9)}.${cents}`
}

async function pay(page: Page, value: string) {
  await page.getByRole('button', { name: 'New payment' }).click()
  const dialog = page.getByRole('dialog', { name: 'New payment' })
  const option = dialog.getByRole('option', { name: /LN-1003/ })
  await expect(option).toBeAttached()
  await dialog.getByLabel('Obligation').selectOption((await option.getAttribute('value'))!)
  await dialog.getByLabel('Amount (USD)').fill(value)
  await dialog.getByRole('button', { name: 'Create payment' }).click()
  await expect(dialog).toBeHidden()
}

test('a payment made in one browser appears in another, also after a lost connection', async ({
  browser,
}) => {
  const alice = await operatorPage(browser, 'alice')
  const bob = await operatorPage(browser, 'bob')
  // Bob shows only succeeded payments: no row in flight, so his page has no reason to poll.
  await bob.goto('/payments?status=Succeeded')
  await alice.goto('/payments')
  await expect(alice.getByText('API: ready')).toBeVisible()

  const first = amount()
  await pay(alice, first)
  await expect(bob.locator('tbody tr', { hasText: `$${first}` })).toBeVisible()

  // Bob's connection drops; Alice pays meanwhile; Bob reconnects and refetches.
  await bob.context().setOffline(true)
  const second = amount()
  await pay(alice, second)
  await expect(
    alice.locator('tbody tr', { hasText: `$${second}` }).locator('.status:not(.refund)'),
  ).toHaveText('Succeeded')
  await bob.context().setOffline(false)
  await expect(bob.locator('tbody tr', { hasText: `$${second}` })).toBeVisible({ timeout: 45_000 })
})
