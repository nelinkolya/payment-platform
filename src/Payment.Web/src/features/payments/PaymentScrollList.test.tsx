import { fireEvent, screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterAll, beforeAll, describe, expect, it, vi } from 'vitest'
import * as format from '../../format'
import { renderInApp } from '../../test/render'
import { makePayment, server } from '../../test/server'
import type { CursorPage, Payment } from './api'
import { PaymentScrollList, ROW_HEIGHT } from './PaymentScrollList'
import { PaymentsPage } from './PaymentsPage'

vi.mock('../../format', async (importOriginal) => {
  const original = await importOriginal<typeof import('../../format')>()
  // Called once per rendered row: counting its calls counts row renders.
  return { ...original, formatMoney: vi.fn(original.formatMoney) }
})

const VIEWPORT = { width: 800, height: 400 } // 10 rows of 40 px

// jsdom has no layout: give the scroll viewport a size, as a browser would.
const sizes = {
  clientHeight: Object.getOwnPropertyDescriptor(HTMLElement.prototype, 'clientHeight'),
  clientWidth: Object.getOwnPropertyDescriptor(HTMLElement.prototype, 'clientWidth'),
}
beforeAll(() => {
  for (const [name, value] of [
    ['clientHeight', VIEWPORT.height],
    ['clientWidth', VIEWPORT.width],
  ] as const) {
    Object.defineProperty(HTMLElement.prototype, name, {
      configurable: true,
      get(this: HTMLElement) {
        return this.dataset.testid === 'scroll-viewport' ? value : 0
      },
    })
  }
})
afterAll(() => {
  for (const [name, descriptor] of Object.entries(sizes)) {
    if (descriptor) Object.defineProperty(HTMLElement.prototype, name, descriptor)
  }
})

function slice(from: number, count: number, nextCursor: string | null): CursorPage<Payment> {
  return {
    items: Array.from({ length: count }, (_, i) =>
      makePayment({ id: `p-${from + i}`, customerName: `Customer ${from + i}` }),
    ),
    nextCursor,
  }
}

/** Two slices of 100: the first says there is more (cursor c1), the second is the last. */
function serveTwoSlices() {
  const cursors: (string | null)[] = []
  server.use(
    http.get('/api/payments/scroll', ({ request }) => {
      const cursor = new URL(request.url).searchParams.get('cursor')
      cursors.push(cursor)
      return HttpResponse.json(cursor === 'c1' ? slice(100, 100, null) : slice(0, 100, 'c1'))
    }),
  )
  return cursors
}

function renderedRows() {
  return document.querySelectorAll('[data-payment-id]').length
}

async function scrollToEnd() {
  const viewport = screen.getByTestId('scroll-viewport')
  viewport.scrollTop = 100 * ROW_HEIGHT - VIEWPORT.height
  fireEvent.scroll(viewport)
}

describe('PaymentScrollList (keyset + virtualization)', () => {
  it('keeps only the rows in view in the DOM, however many are loaded', async () => {
    serveTwoSlices()
    renderInApp(<PaymentScrollList filters={{ status: undefined, search: undefined }} />)

    expect(await screen.findByText('100 loaded, more as you scroll')).toBeInTheDocument()
    expect(renderedRows()).toBeGreaterThan(0)
    expect(renderedRows()).toBeLessThanOrEqual(10 + 2 * 8) // the viewport plus the overscan, not 100
  })

  it('asks for the next slice with the cursor when the end comes into view', async () => {
    const cursors = serveTwoSlices()
    renderInApp(<PaymentScrollList filters={{ status: undefined, search: undefined }} />)
    await screen.findByText('100 loaded, more as you scroll')

    await scrollToEnd()

    expect(await screen.findByText('200 loaded, that is all')).toBeInTheDocument()
    expect(cursors).toEqual([null, 'c1'])
    expect(renderedRows()).toBeLessThanOrEqual(10 + 2 * 8)
  })

  it('does not re-render the rows already on screen when a slice is appended (memo)', async () => {
    // The second slice is answered only when the test says so: after the rows on screen are counted.
    let answerSecond!: () => void
    const secondAnswered = new Promise<void>((resolve) => (answerSecond = resolve))
    server.use(
      http.get('/api/payments/scroll', async ({ request }) => {
        if (new URL(request.url).searchParams.get('cursor') === 'c1') {
          await secondAnswered
          return HttpResponse.json(slice(100, 100, null))
        }
        return HttpResponse.json(slice(0, 100, 'c1'))
      }),
    )
    renderInApp(<PaymentScrollList filters={{ status: undefined, search: undefined }} />)
    await screen.findByText('100 loaded, more as you scroll')
    await scrollToEnd()
    await screen.findByText('Customer 99')
    await screen.findByText('Loading more…') // the next slice is on its way
    const onScreen = renderedRows()
    vi.mocked(format.formatMoney).mockClear()

    answerSecond()
    await screen.findByText('200 loaded, that is all') // appended while we stay where we are

    // Only rows that were not there before render (the next few below the loaded end); the ones on screen do not.
    expect(vi.mocked(format.formatMoney).mock.calls.length).toBeLessThan(onScreen)
  })

  it('the Scroll view uses the keyset endpoint only, and keeps it in the URL', async () => {
    let pagedRequests = 0
    const cursors = serveTwoSlices()
    server.use(
      http.get('/api/payments', () => {
        pagedRequests++
        return HttpResponse.json({ items: [], page: 1, pageSize: 20, totalCount: 0 })
      }),
    )
    renderInApp(<PaymentsPage />, { url: '/payments?view=scroll&q=carter' })

    await waitFor(() => expect(cursors).toEqual([null]))
    expect(pagedRequests).toBe(0) // no OFFSET query, no COUNT over the whole table
    expect(screen.getByRole('button', { name: 'Scroll' })).toHaveAttribute('aria-pressed', 'true')
    expect(screen.getByTestId('location')).toHaveTextContent('view=scroll')
  })
})
