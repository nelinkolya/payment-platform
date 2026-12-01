import { expect, test, type Browser, type Page } from '@playwright/test'

/**
 * Phase 7 (ADR 0017): two operators edit the same instalment in two browsers. Before phase 7 the second save
 * silently overwrote the first (last write wins). Now the second operator is told who changed it and to what,
 * and decides: discard, or save over it knowingly.
 *
 * The database is shared across runs, and an obligation has one schedule: each run creates a fresh obligation
 * through the development-only setup endpoint.
 */

const API = 'http://localhost:5080'

async function operatorPage(browser: Browser, operator: 'alice' | 'bob'): Promise<Page> {
  const context = await browser.newContext()
  // The identity switcher's persisted choice (identityStore): this browser acts as that operator.
  await context.addInitScript((op) => {
    localStorage.setItem(
      'payment-platform.identity',
      JSON.stringify({ state: { identity: { partner: 'acme', operator: op } }, version: 0 }),
    )
  }, operator)
  return context.newPage()
}

test('two operators edit one instalment: the second sees the conflict and decides', async ({
  browser,
  request,
}) => {
  const headers = { 'X-Partner-Id': 'acme', 'X-Operator-Id': 'alice' }
  const created = await request.post(`${API}/api/dev/obligations`, {
    headers,
    data: { principal: 1000 },
  })
  expect(created.ok()).toBeTruthy()
  const { id } = (await created.json()) as { id: number }
  const tomorrow = new Date(Date.now() + 40 * 24 * 3600 * 1000).toISOString().slice(0, 10)
  const schedule = await request.post(`${API}/api/obligations/${id}/schedule`, {
    headers: { ...headers, 'Idempotency-Key': crypto.randomUUID() },
    data: { instalmentCount: 4, firstDueDate: tomorrow },
  })
  expect(schedule.ok()).toBeTruthy()

  const alice = await operatorPage(browser, 'alice')
  const bob = await operatorPage(browser, 'bob')
  for (const page of [alice, bob]) {
    await page.goto(`/obligations/${id}`)
    const row = page.getByRole('table', { name: 'Instalments' }).getByRole('row').nth(2)
    await row.getByRole('button', { name: 'Edit' }).click()
    await expect(page.getByRole('dialog', { name: 'Instalment 2' })).toBeVisible()
  }

  // Both dialogs are open on the same version. Alice saves first.
  const aliceDialog = alice.getByRole('dialog', { name: 'Instalment 2' })
  await aliceDialog.getByLabel('Amount (USD)').fill('200.00')
  await aliceDialog.getByRole('button', { name: 'Save' }).click()
  await expect(aliceDialog).toBeHidden()

  // Bob saves from the old version: refused, and told what Alice did.
  const bobDialog = bob.getByRole('dialog', { name: 'Instalment 2' })
  await bobDialog.getByLabel('Amount (USD)').fill('150.00')
  await bobDialog.getByRole('button', { name: 'Save' }).click()
  await expect(bobDialog.getByText(/alice changed this instalment while you were editing it/)).toBeVisible()
  await expect(bobDialog.getByText(/\$200\.00/)).toBeVisible()

  // Bob decides to keep his: saved over Alice's change, knowingly.
  await bobDialog.getByRole('button', { name: 'Save mine anyway' }).click()
  await expect(bobDialog).toBeHidden()
  const bobRow = bob.getByRole('table', { name: 'Instalments' }).getByRole('row').nth(2)
  await expect(bobRow).toContainText('$150.00')
  await expect(bobRow).toContainText('bob')

  // Alice's page shows Bob's change after a refresh (live updates come in phase 7b).
  await alice.reload()
  await expect(alice.getByRole('table', { name: 'Instalments' }).getByRole('row').nth(2)).toContainText(
    '$150.00',
  )
})
