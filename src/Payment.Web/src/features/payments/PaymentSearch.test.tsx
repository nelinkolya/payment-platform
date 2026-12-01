import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { delay, http, HttpResponse } from 'msw'
import { describe, expect, it } from 'vitest'
import { renderInApp } from '../../test/render'
import { emptyStats, makePayment, paged, server } from '../../test/server'
import { PaymentsPage } from './PaymentsPage'
import { SEARCH_DEBOUNCE_MS } from './SearchBox'

interface Seen {
  search: string | null
  aborted: () => boolean
}

/** Records every list request: its search and whether the browser aborted it. */
function recordListRequests(respond: (search: string | null) => Promise<Response> | Response) {
  const seen: Seen[] = []
  server.use(
    http.get('/api/payments', async ({ request }) => {
      const search = new URL(request.url).searchParams.get('search')
      seen.push({ search, aborted: () => request.signal.aborted })
      return respond(search)
    }),
  )
  return seen
}

function rowsFor(search: string | null) {
  return paged([makePayment({ customerName: search ? `Customer for ${search}` : 'John Carter' })])
}

describe('Search with debounce and cancellation', () => {
  it('sends one request per pause in typing and puts the search in the URL', async () => {
    const seen = recordListRequests((search) => HttpResponse.json(rowsFor(search)))
    const user = userEvent.setup()
    renderInApp(<PaymentsPage />)
    await screen.findByText('John Carter')

    await user.type(screen.getByLabelText('Search payments'), 'lopez') // five keystrokes, no pause

    expect(await screen.findByText('Customer for lopez')).toBeInTheDocument()
    expect(seen.map((s) => s.search)).toEqual([null, 'lopez'])
    expect(screen.getByTestId('location')).toHaveTextContent('/payments?q=lopez')
  })

  it('aborts the request for a search that is no longer wanted, and shows only the newest', async () => {
    // The older search answers only when the test says so: after the newer one is on screen.
    let answerCar!: () => void
    const carAnswered = new Promise<void>((resolve) => (answerCar = resolve))
    const seen = recordListRequests(async (search) => {
      if (search === 'car') await carAnswered
      return HttpResponse.json(rowsFor(search))
    })
    const user = userEvent.setup()
    renderInApp(<PaymentsPage />)
    await screen.findByText('John Carter')
    const box = screen.getByLabelText('Search payments')

    await user.type(box, 'car')
    await waitFor(() => expect(seen.map((s) => s.search)).toContain('car')) // applied after the pause
    await user.type(box, 'ter')

    expect(await screen.findByText('Customer for carter')).toBeInTheDocument()
    const older = seen.find((s) => s.search === 'car')!
    expect(older.aborted()).toBe(true) // …it was aborted, so it can never overwrite the newer result
    answerCar()
    await new Promise((resolve) => setTimeout(resolve, 50))
    expect(screen.queryByText('Customer for car')).not.toBeInTheDocument()
    expect(screen.getByText('Customer for carter')).toBeInTheDocument()
  })

  it('aborts an in-flight request when the page unmounts', async () => {
    const seen = recordListRequests(async () => {
      await delay('infinite')
      return HttpResponse.json(paged([]))
    })
    const { unmount } = renderInApp(<PaymentsPage />)
    await waitFor(() => expect(seen).toHaveLength(1))

    unmount() // e.g. navigating away while the list loads

    await waitFor(() => expect(seen[0].aborted()).toBe(true))
  })

  it('takes the search from the URL, so a shared link or back/forward shows the same results', async () => {
    const seen = recordListRequests((search) => HttpResponse.json(rowsFor(search)))
    renderInApp(<PaymentsPage />, { url: '/payments?q=maria&status=Succeeded' })

    expect(await screen.findByText('Customer for maria')).toBeInTheDocument()
    expect(screen.getByLabelText('Search payments')).toHaveValue('maria')
    expect(seen.map((s) => s.search)).toEqual(['maria'])
  })

  it('clearing the search shows everything again from the first page', async () => {
    recordListRequests((search) => HttpResponse.json(rowsFor(search)))
    const user = userEvent.setup()
    renderInApp(<PaymentsPage />, { url: '/payments?q=maria&page=3' })
    await screen.findByText('Customer for maria')

    await user.clear(screen.getByLabelText('Search payments'))

    expect(await screen.findByText('John Carter')).toBeInTheDocument()
    expect(screen.getByTestId('location')).toHaveTextContent(/^\/payments$/)
  })

  it(`waits ${SEARCH_DEBOUNCE_MS} ms after the last keystroke`, async () => {
    const seen = recordListRequests((search) => HttpResponse.json(rowsFor(search)))
    const user = userEvent.setup()
    renderInApp(<PaymentsPage />)
    await screen.findByText('John Carter')

    await user.type(screen.getByLabelText('Search payments'), 'k')
    await new Promise((resolve) => setTimeout(resolve, SEARCH_DEBOUNCE_MS / 2))
    expect(seen.map((s) => s.search)).toEqual([null]) // not yet

    await screen.findByText('Customer for k')
  })
})

describe('Stats row', () => {
  it('shows collected (net of refunds), pending and failed totals', async () => {
    server.use(
      http.get('/api/payments/stats', () =>
        HttpResponse.json({
          ...emptyStats,
          collectedAmount: 300,
          succeededCount: 2,
          refundedAmount: 100,
          pendingAmount: 50,
          pendingCount: 1,
          failedAmount: 200,
          failedCount: 1,
        }),
      ),
    )
    renderInApp(<PaymentsPage />)

    const collected = (await screen.findByText('Collected', { selector: 'dt' })).closest('.stat')!
    await waitFor(() => expect(collected).toHaveTextContent('$300.00'))
    expect(collected).toHaveTextContent('2 payments, $100.00 refunded')
    expect(screen.getByText('Pending', { selector: 'dt' }).closest('.stat')).toHaveTextContent(
      '$50.00',
    )
    expect(screen.getByText('Failed', { selector: 'dt' }).closest('.stat')).toHaveTextContent(
      '$200.00',
    )
  })

  it('says when the totals are unavailable and offers a retry', async () => {
    let fail = true
    server.use(
      http.get('/api/payments/stats', () =>
        fail
          ? HttpResponse.json({ title: 'Oops' }, { status: 500 })
          : HttpResponse.json(emptyStats),
      ),
    )
    const user = userEvent.setup()
    renderInApp(<PaymentsPage />)

    expect(await screen.findByText(/Totals are unavailable/)).toBeInTheDocument()
    fail = false
    await user.click(screen.getByRole('button', { name: 'Retry' }))
    expect(await screen.findByText('Collected', { selector: 'dt' })).toBeInTheDocument()
  })
})
