import { act, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { delay, http, HttpResponse } from 'msw'
import { useIdentityStore } from '../../identity/identityStore'
import { describe, expect, it, vi } from 'vitest'
import { renderInApp } from '../../test/render'
import { makePayment, paged, server } from '../../test/server'
import { PaymentsPage } from './PaymentsPage'

/** Records every /api/payments request so tests can assert on query string and headers. */
function capturePaymentRequests(respond: (url: URL) => ReturnType<typeof paged>) {
  const requests: Request[] = []
  server.use(
    http.get('/api/payments', ({ request }) => {
      requests.push(request.clone())
      return HttpResponse.json(respond(new URL(request.url)))
    }),
  )
  return requests
}

describe('PaymentsPage', () => {
  it('lists payments for the current identity', async () => {
    const requests = capturePaymentRequests(() =>
      paged([
        makePayment({ amount: 1234.5, status: 'Failed', failureReason: 'insufficient_funds' }),
      ]),
    )

    renderInApp(<PaymentsPage />)

    const row = (await screen.findByText('John Carter')).closest('tr')!
    expect(within(row).getByText('$1,234.50')).toBeInTheDocument()
    expect(within(row).getByText('Failed')).toHaveAttribute('title', 'insufficient_funds')
    expect(requests[0].headers.get('X-Partner-Id')).toBe('acme')
    expect(requests[0].headers.get('X-Operator-Id')).toBe('alice')
  })

  it('shows each payment’s provider transaction number with a copy button, or a dash without one', async () => {
    capturePaymentRequests(() =>
      paged([
        makePayment({ providerPaymentId: '3f2a6b1c-8d4e-4f5a-9b6c-7d8e9f0a9c1d' }),
        makePayment({ customerName: 'Maria Lopez', providerPaymentId: null, status: 'Reserved' }),
      ]),
    )

    renderInApp(<PaymentsPage />)

    const row = (await screen.findByText('John Carter')).closest('tr')!
    expect(within(row).getByText('3f2a6b1c-8d4e-4f5a-9b6c-7d8e9f0a9c1d')).toBeInTheDocument()
    expect(
      within(row).getByRole('button', { name: 'Copy provider transaction number' }),
    ).toBeInTheDocument()
    expect(within(row).getByRole('link', { name: 'LN-1001' })).toHaveAttribute(
      'href',
      '/obligations/1',
    )
    expect(within(row).getByRole('link', { name: /^Trace of payment / })).toHaveAttribute(
      'href',
      expect.stringContaining('/traces?filters=payment.id%3Aequals%3A'),
    )
    const pending = screen.getByText('Maria Lopez').closest('tr')!
    expect(within(pending).getByText('—')).toBeInTheDocument()
  })

  it('has no trace column in a production build', async () => {
    vi.stubEnv('DEV', false)
    capturePaymentRequests(() => paged([makePayment()]))

    renderInApp(<PaymentsPage />)

    await screen.findByText('John Carter')
    expect(screen.queryByRole('columnheader', { name: 'Trace' })).not.toBeInTheDocument()
    expect(screen.queryByRole('link', { name: /^Trace of payment / })).not.toBeInTheDocument()
    vi.unstubAllEnvs()
  })

  it('keeps the status filter in the URL and resets to the first page', async () => {
    const requests = capturePaymentRequests((url) =>
      paged(
        [makePayment({ status: (url.searchParams.get('status') as 'Failed') ?? 'Succeeded' })],
        1,
        20,
        1,
      ),
    )
    const user = userEvent.setup()
    renderInApp(<PaymentsPage />, { url: '/payments?page=3' })
    await screen.findByText('John Carter')

    await user.selectOptions(screen.getByLabelText('Status filter'), 'Failed')

    await waitFor(() =>
      expect(screen.getByTestId('location')).toHaveTextContent('/payments?status=Failed'),
    )
    await waitFor(() => {
      const last = new URL(requests.at(-1)!.url)
      expect(last.searchParams.get('status')).toBe('Failed')
      expect(last.searchParams.get('page')).toBe('1')
    })
  })

  it('reads filters from the URL on first load', async () => {
    const requests = capturePaymentRequests(() => paged([makePayment()], 2, 20, 45))

    renderInApp(<PaymentsPage />, { url: '/payments?status=Unknown&page=2' })

    expect(await screen.findByText('Page 2 of 3 · 45 payments')).toBeInTheDocument()
    const first = new URL(requests[0].url)
    expect(first.searchParams.get('status')).toBe('Unknown')
    expect(first.searchParams.get('page')).toBe('2')
    expect(screen.getByLabelText('Status filter')).toHaveValue('Unknown')
  })

  it('pages forward through the URL', async () => {
    const requests = capturePaymentRequests((url) =>
      paged([makePayment()], Number(url.searchParams.get('page')), 20, 45),
    )
    const user = userEvent.setup()
    renderInApp(<PaymentsPage />)
    await screen.findByText('Page 1 of 3 · 45 payments')

    await user.click(screen.getByRole('button', { name: 'Next' }))

    expect(await screen.findByText('Page 2 of 3 · 45 payments')).toBeInTheDocument()
    expect(screen.getByTestId('location')).toHaveTextContent('/payments?page=2')
    expect(new URL(requests.at(-1)!.url).searchParams.get('page')).toBe('2')
  })

  it('never shows the previous partner’s payments while the new partner’s list loads', async () => {
    server.use(
      http.get('/api/payments', async ({ request }) => {
        if (request.headers.get('X-Partner-Id') === 'globex') {
          await delay('infinite')
        }
        return HttpResponse.json(paged([makePayment({ customerName: 'John Carter' })]))
      }),
    )
    renderInApp(<PaymentsPage />)
    await screen.findByText('John Carter')

    act(() => useIdentityStore.setState({ identity: { partner: 'globex', operator: 'carol' } }))

    expect(await screen.findByText('Loading payments…')).toBeInTheDocument()
    expect(screen.queryByText('John Carter')).not.toBeInTheDocument()
  })

  it('shows an error when the list cannot be loaded', async () => {
    server.use(
      http.get('/api/payments', () =>
        HttpResponse.json(
          { title: 'Unauthorized', detail: 'Partner is not known.', code: 'unknown_partner' },
          { status: 401 },
        ),
      ),
    )

    renderInApp(<PaymentsPage />)

    expect(await screen.findByRole('alert')).toHaveTextContent('Partner is not known.')
  })
})
