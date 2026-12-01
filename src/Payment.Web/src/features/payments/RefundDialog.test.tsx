import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { describe, expect, it } from 'vitest'
import { renderInApp } from '../../test/render'
import { makePayment, paged, server } from '../../test/server'
import type { Payment, Refund } from './api'
import { PaymentsPage } from './PaymentsPage'

const succeeded = makePayment({ id: 'pay-1', status: 'Succeeded', amount: 300 })

function refundOf(payment: Payment, overrides: Partial<Refund> = {}): Refund {
  return {
    id: 'ref-1',
    paymentId: payment.id,
    status: 'Processing',
    amount: payment.amount,
    currency: 'USD',
    createdBy: 'alice',
    providerRefundId: 'prov-ref-1',
    failureReason: null,
    createdAt: '2026-12-01T16:00:00Z',
    updatedAt: '2026-12-01T16:00:00Z',
    ...overrides,
  }
}

async function renderPage(payments: Payment[]) {
  server.use(http.get('/api/payments', () => HttpResponse.json(paged(payments))))
  const user = userEvent.setup()
  renderInApp(<PaymentsPage />)
  await screen.findAllByText('John Carter')
  return user
}

async function openRefund(user: ReturnType<typeof userEvent.setup>) {
  await user.click(screen.getByRole('button', { name: /Refund payment of \$300\.00/ }))
  return screen.findByRole('dialog', { name: 'Refund payment' })
}

describe('Refunds on the payments page', () => {
  it('offers a refund only for a succeeded payment without a live refund', async () => {
    await renderPage([
      succeeded,
      makePayment({ id: 'pay-2', status: 'Processing', amount: 20 }),
      makePayment({ id: 'pay-3', status: 'Failed', amount: 30 }),
      makePayment({
        id: 'pay-4',
        amount: 40,
        refund: { id: 'r-4', status: 'Processing', failureReason: null },
      }),
      makePayment({
        id: 'pay-5',
        amount: 50,
        refund: { id: 'r-5', status: 'Failed', failureReason: 'provider_rejected_400' },
      }),
    ])

    const refundButtons = screen.getAllByRole('button', { name: /^Refund payment of/ })
    expect(refundButtons.map((b) => b.closest('tr')?.dataset.paymentId)).toEqual(['pay-1', 'pay-5'])
    const refunding = screen.getByText('Refund Processing')
    expect(refunding.closest('tr')?.dataset.paymentId).toBe('pay-4')
    expect(screen.getByText('Refund Failed')).toHaveAttribute('title', 'provider_rejected_400')
  })

  it('requests the refund with an idempotency key, closes and refreshes the list', async () => {
    const keys: (string | null)[] = []
    let listRequests = 0
    server.use(
      http.post('/api/payments/pay-1/refund', ({ request }) => {
        keys.push(request.headers.get('Idempotency-Key'))
        return HttpResponse.json(refundOf(succeeded), { status: 201 })
      }),
    )
    const user = await renderPage([succeeded])
    server.use(
      http.get('/api/payments', () => {
        listRequests++
        return HttpResponse.json(paged([succeeded]))
      }),
    )
    const dialog = await openRefund(user)
    expect(within(dialog).getByText(/Refund \$300\.00 to John Carter/)).toBeInTheDocument()

    await user.click(within(dialog).getByRole('button', { name: 'Refund' }))

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(keys).toHaveLength(1)
    expect(keys[0]).toMatch(/^[0-9a-f-]{36}$/)
    await waitFor(() => expect(listRequests).toBeGreaterThan(0))
  })

  it('retries an unknown outcome with the same key, also after closing and reopening', async () => {
    const keys: (string | null)[] = []
    let fail = true
    server.use(
      http.post('/api/payments/pay-1/refund', ({ request }) => {
        keys.push(request.headers.get('Idempotency-Key'))
        return fail
          ? HttpResponse.json({ title: 'Bad gateway' }, { status: 502 })
          : HttpResponse.json(refundOf(succeeded), { status: 201 })
      }),
    )
    const user = await renderPage([succeeded])

    let dialog = await openRefund(user)
    await user.click(within(dialog).getByRole('button', { name: 'Refund' }))
    expect(await within(dialog).findByRole('alert')).toHaveTextContent(/do not know yet/)
    // The automatic retry already went out with the same key.
    expect(new Set(keys).size).toBe(1)

    await user.click(within(dialog).getByRole('button', { name: 'Close (keep for retry)' }))
    expect(screen.getByRole('button', { name: /Refund payment of/ })).toHaveTextContent(
      'Resume refund',
    )

    fail = false
    dialog = await openRefund(user)
    await user.click(within(dialog).getByRole('button', { name: 'Retry' }))
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(new Set(keys).size).toBe(1) // every attempt of this one refund carried the same key
  })

  it('uses a new key for a new refund intent', async () => {
    const keys: (string | null)[] = []
    server.use(
      http.post('/api/payments/pay-1/refund', ({ request }) => {
        keys.push(request.headers.get('Idempotency-Key'))
        return HttpResponse.json(
          {
            title: 'Conflict',
            detail: 'Payment already has a refund.',
            code: 'refund_already_requested',
          },
          { status: 409 },
        )
      }),
    )
    const user = await renderPage([succeeded])

    let dialog = await openRefund(user)
    await user.click(within(dialog).getByRole('button', { name: 'Refund' }))
    expect(await within(dialog).findByRole('alert')).toHaveTextContent('already has a refund')
    expect(keys).toHaveLength(1) // a definite refusal is not retried
    await user.click(within(dialog).getByRole('button', { name: 'Cancel' }))

    dialog = await openRefund(user)
    await user.click(within(dialog).getByRole('button', { name: 'Refund' }))
    await within(dialog).findByRole('alert')
    expect(keys).toHaveLength(2)
    expect(keys[0]).not.toBe(keys[1])
  })
})
