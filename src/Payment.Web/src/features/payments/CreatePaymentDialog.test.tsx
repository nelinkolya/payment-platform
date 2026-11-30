import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { describe, expect, it } from 'vitest'
import { renderInApp } from '../../test/render'
import { makePayment, paged, server } from '../../test/server'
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
    renderInApp(<PaymentsPage />, { url: '/payments?status=Failed' })
    await screen.findByText('John Carter')
    await user.click(screen.getByRole('button', { name: 'New payment' }))
    await screen.findByRole('option', { name: /LN-1001/ })

    await fill(user, '10.13')
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    const listCallsAfterCreate = listCalls

    // The filtered list has no in-flight rows, so only the tracker keeps polling; once the payment is
    // final the list is refreshed again.
    await waitFor(() => expect(detailCalls).toBeGreaterThanOrEqual(2), { timeout: 6000 })
    await waitFor(() => expect(listCalls).toBeGreaterThan(listCallsAfterCreate))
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

  it('warns that a network failure leaves the outcome unknown', async () => {
    server.use(http.post('/api/payments', () => HttpResponse.error()))
    const { user } = await openDialog()

    await fill(user, '10')

    expect(await screen.findByRole('alert')).toHaveTextContent('may or may not have been created')
  })
})
