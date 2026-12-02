import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { describe, expect, it } from 'vitest'
import { renderInApp } from '../../test/render'
import { makePayment, paged, server } from '../../test/server'
import { obligationKeys } from '../obligations/api'
import { PaymentsPage } from './PaymentsPage'

async function openDialog() {
  const user = userEvent.setup()
  renderInApp(<PaymentsPage />)
  await screen.findByText('John Carter')
  await user.click(screen.getByRole('button', { name: 'New payment' }))
  const dialog = await screen.findByRole('dialog', { name: 'New payment' })
  await screen.findByRole('option', { name: /LN-1001/ })
  return { user, dialog }
}

async function fill(user: ReturnType<typeof userEvent.setup>, amount: string) {
  await user.selectOptions(screen.getByLabelText('Obligation'), '1')
  await user.type(screen.getByLabelText('Amount (USD)'), amount)
  await user.click(screen.getByRole('button', { name: 'Create payment' }))
}

describe('CreatePaymentDialog', () => {
  it('rejects more than two decimal places before calling the API', async () => {
    let posted = false
    server.use(http.post('/api/payments', () => ((posted = true), HttpResponse.json({}))))
    const { user } = await openDialog()

    await fill(user, '10.005')

    expect(await screen.findByText(/at most 2 decimal places/)).toBeInTheDocument()
    expect(posted).toBe(false)
  })

  it('sends the amount exactly as typed, closes, and refreshes the list', async () => {
    let body = ''
    let listRequests = 0
    server.use(
      http.post('/api/payments', async ({ request }) => {
        body = await request.text()
        return HttpResponse.json(makePayment({ amount: 300.5, status: 'Processing' }), {
          status: 201,
        })
      }),
      http.get('/api/payments', () => {
        listRequests++
        return HttpResponse.json(paged([makePayment()]))
      }),
    )
    const { user } = await openDialog()
    const before = listRequests

    await fill(user, '300.50')

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(body).toBe('{"obligationId":1,"amount":300.50,"currency":"USD"}')
    await waitFor(() => expect(listRequests).toBeGreaterThan(before))
  })

  it('rejects leading zeros, which would make the hand-built JSON body invalid', async () => {
    let posted = false
    server.use(http.post('/api/payments', () => ((posted = true), HttpResponse.json({}))))
    const { user } = await openDialog()

    await fill(user, '01.00')

    expect(await screen.findByText(/at most 2 decimal places/)).toBeInTheDocument()
    expect(posted).toBe(false)
  })

  it('sends a sub-dollar amount as a valid JSON number', async () => {
    let body = ''
    server.use(
      http.post('/api/payments', async ({ request }) => {
        body = await request.text()
        return HttpResponse.json(makePayment({ amount: 0.5, status: 'Succeeded' }), { status: 201 })
      }),
    )
    const { user } = await openDialog()

    await fill(user, '0.50')

    await waitFor(() => expect(body).not.toBe(''))
    expect(JSON.parse(body)).toEqual({ obligationId: 1, amount: 0.5, currency: 'USD' })
    expect(body).toContain('"amount":0.50')
  })

  it('follows a new payment hidden by the current filter and refreshes the list when it settles', async () => {
    const created = makePayment({ id: 'p-new', status: 'Processing' })
    let detailCalls = 0
    let listCalls = 0
    server.use(
      http.get('/api/payments', () => {
        listCalls++
        return HttpResponse.json(paged([makePayment({ status: 'Failed' })]))
      }),
      http.post('/api/payments', () => HttpResponse.json(created, { status: 201 })),
      http.get('/api/payments/p-new', () => {
        detailCalls++
        return HttpResponse.json({ ...created, status: detailCalls >= 2 ? 'Failed' : 'Processing' })
      }),
    )
    const user = userEvent.setup()
    const { queryClient } = renderInApp(<PaymentsPage />, { url: '/payments?status=Failed' })
    await screen.findByText('John Carter')
    await user.click(screen.getByRole('button', { name: 'New payment' }))
    await screen.findByRole('option', { name: /LN-1001/ })

    await fill(user, '10.13')
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    const listCallsAfterCreate = listCalls
    // Fresh again after the create's own invalidation, so the next invalidation is the settled payment's.
    const obligationsKey = obligationKeys.active('acme')
    queryClient.setQueryData(obligationsKey, queryClient.getQueryData(obligationsKey))

    // The filtered list has no in-flight rows, so only the tracker keeps polling; once the payment is
    // final the list is refreshed again.
    await waitFor(() => expect(detailCalls).toBeGreaterThanOrEqual(2), { timeout: 6000 })
    await waitFor(() => expect(listCalls).toBeGreaterThan(listCallsAfterCreate))
    // A final payment changes the obligation (balance, schedule trimmed by a success): refreshed too.
    expect(queryClient.getQueryState(obligationsKey)?.isInvalidated).toBe(true)
  })

  it('shows the server conflict under the amount field', async () => {
    server.use(
      http.post('/api/payments', () =>
        HttpResponse.json(
          {
            title: 'Conflict',
            detail:
              'Payment of 900.00 USD exceeds the available amount 100.00 USD of obligation LN-1001.',
            code: 'insufficient_available_amount',
          },
          { status: 409 },
        ),
      ),
    )
    const { user } = await openDialog()

    await fill(user, '900')

    expect(await screen.findByText(/exceeds the available amount 100.00 USD/)).toBeInTheDocument()
    expect(screen.getByRole('dialog')).toBeInTheDocument()
  })

  it('retries a network failure with the same key, automatically and then manually', async () => {
    const keys: (string | null)[] = []
    let failuresLeft = 2 // the first attempt and the automatic retry both fail
    server.use(
      http.post('/api/payments', ({ request }) => {
        keys.push(request.headers.get('Idempotency-Key'))
        if (failuresLeft-- > 0) return HttpResponse.error()
        return HttpResponse.json(makePayment({ status: 'Processing' }), { status: 201 })
      }),
    )
    const { user } = await openDialog()

    await fill(user, '10')

    expect(await screen.findByRole('alert')).toHaveTextContent('Retrying is safe')
    expect(keys).toHaveLength(2)
    // The outcome is unknown: the values are frozen so a retry can only resend the same request.
    expect(screen.getByLabelText('Amount (USD)')).toBeDisabled()
    expect(screen.queryByRole('button', { name: 'Create payment' })).not.toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Retry' }))

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(keys).toHaveLength(3)
    expect(keys[0]).toMatch(/^[0-9a-f-]{36}$/)
    expect(new Set(keys).size).toBe(1)
  })

  it('treats a 5xx answer as an unknown outcome, like a network failure', async () => {
    let calls = 0
    server.use(
      http.post('/api/payments', () => {
        calls++
        return HttpResponse.json({ title: 'Server error' }, { status: 500 })
      }),
    )
    const { user } = await openDialog()

    await fill(user, '10')

    // The server may have committed before failing: retried once with the same key, then frozen.
    expect(await screen.findByRole('alert')).toHaveTextContent('Retrying is safe')
    expect(calls).toBe(2)
    expect(screen.getByRole('button', { name: 'Retry' })).toBeInTheDocument()
  })

  it('does not retry a definite refusal', async () => {
    let calls = 0
    server.use(
      http.post('/api/payments', () => {
        calls++
        return HttpResponse.json(
          {
            title: 'Conflict',
            detail: 'Obligation LN-1001 is PaidOff.',
            code: 'obligation_not_active',
          },
          { status: 409 },
        )
      }),
    )
    const { user } = await openDialog()

    await fill(user, '10')

    expect(await screen.findByRole('alert')).toHaveTextContent('PaidOff')
    expect(calls).toBe(1)
    expect(screen.getByLabelText('Amount (USD)')).toBeEnabled()
  })

  it('keeps an unresolved request and its key when the dialog is closed and reopened', async () => {
    const keys: (string | null)[] = []
    const bodies: string[] = []
    let failuresLeft = 2
    server.use(
      http.post('/api/payments', async ({ request }) => {
        keys.push(request.headers.get('Idempotency-Key'))
        bodies.push(await request.text())
        if (failuresLeft-- > 0) return HttpResponse.error()
        return HttpResponse.json(makePayment({ status: 'Processing' }), { status: 201 })
      }),
    )
    const { user } = await openDialog()
    await fill(user, '10')
    await screen.findByRole('button', { name: 'Retry' })

    await user.click(screen.getByRole('button', { name: 'Close (keep for retry)' }))
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    expect(screen.getByText(/has no known outcome yet/)).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Resume payment' }))
    expect(await screen.findByRole('alert')).toHaveTextContent('no known outcome')
    expect(screen.getByLabelText('Amount (USD)')).toHaveValue('10')
    expect(screen.getByLabelText('Amount (USD)')).toBeDisabled()
    await user.click(screen.getByRole('button', { name: 'Retry' }))

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(new Set(keys).size).toBe(1)
    expect(new Set(bodies).size).toBe(1)
    expect(screen.getByRole('button', { name: 'New payment' })).toBeInTheDocument()
  })

  it('uses a new key for every opening of the form', async () => {
    const keys: (string | null)[] = []
    server.use(
      http.post('/api/payments', ({ request }) => {
        keys.push(request.headers.get('Idempotency-Key'))
        return HttpResponse.json(makePayment({ status: 'Succeeded' }), { status: 201 })
      }),
    )
    const { user } = await openDialog()
    await fill(user, '10')
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())

    await user.click(screen.getByRole('button', { name: 'New payment' }))
    await screen.findByRole('option', { name: /LN-1001/ })
    await fill(user, '10')
    await waitFor(() => expect(keys).toHaveLength(2))

    expect(keys[0]).not.toBe(keys[1])
  })

  it('sends a faster payment only when asked, as part of the request', async () => {
    let body = ''
    server.use(
      http.post('/api/payments', async ({ request }) => {
        body = await request.text()
        return HttpResponse.json(makePayment({ status: 'Processing', faster: true }), {
          status: 201,
        })
      }),
    )
    const user = userEvent.setup()
    renderInApp(<PaymentsPage />)
    await screen.findByText('John Carter')
    await user.click(screen.getByRole('button', { name: 'New payment' }))
    await screen.findByRole('option', { name: /LN-1001/ })
    await user.click(screen.getByRole('checkbox', { name: /Faster payment/ }))

    await fill(user, '10.00')

    await waitFor(() => expect(body).not.toBe(''))
    expect(JSON.parse(body)).toEqual({ obligationId: 1, amount: 10, currency: 'USD', faster: true })
  })
})
