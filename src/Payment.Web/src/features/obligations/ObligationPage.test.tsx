import { cleanup, fireEvent, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { delay, http, HttpResponse } from 'msw'
import { focusManager, type QueryClient } from '@tanstack/react-query'
import { Link, Route, Routes } from 'react-router'
import { describe, expect, it, vi } from 'vitest'
import { renderInApp } from '../../test/render'
import { makePayment, obligation, paged, server } from '../../test/server'
import { earliestDueDate, type Instalment, type Schedule } from '../schedules/api'
import type { CreatePaymentInput } from '../payments/api'
import { usePendingPaymentStore } from '../payments/pendingPayment'
import { PaymentsPage } from '../payments/PaymentsPage'
import { ObligationPage } from './ObligationPage'

function instalment(sequence: number, overrides: Partial<Instalment> = {}): Instalment {
  return {
    id: `inst-${sequence}`,
    sequence,
    nominalDate: `2027-0${sequence}-15`,
    dueDate: `2027-0${sequence}-15`,
    amount: 250,
    status: 'Planned',
    updatedBy: null,
    updatedAt: '2026-12-01T15:00:00Z',
    version: `"v-${sequence}-1"`,
    ...overrides,
  }
}

function makeSchedule(instalments: Instalment[], overrides: Partial<Schedule> = {}): Schedule {
  const planned = instalments
    .filter((i) => i.status === 'Planned')
    .reduce((sum, i) => sum + i.amount, 0)
  return {
    id: 'sched-1',
    obligationId: 1,
    createdBy: 'alice',
    createdAt: '2026-12-01T15:00:00Z',
    outstandingAmount: 1000,
    plannedAmount: planned,
    unscheduledAmount: 1000 - planned,
    currency: 'USD',
    instalments,
    ...overrides,
  }
}

const fourOf250 = () => [1, 2, 3, 4].map((n) => instalment(n))

/** The server's current schedule: GET answers it, mutation handlers in the tests replace it. */
const state: { schedule: Schedule | null } = { schedule: null }

/** Mutations answer with the new schedule and the UI then asks again: the server must remember it. */
function answer(schedule: Schedule, init?: ResponseInit) {
  state.schedule = schedule
  return HttpResponse.json(schedule, init)
}

let lastQueryClient: QueryClient | null = null

function renderPage(schedule: Schedule | null) {
  state.schedule = schedule
  server.use(
    http.get('/api/obligations/1', () => HttpResponse.json(obligation)),
    http.get('/api/obligations/1/schedule', () =>
      state.schedule
        ? HttpResponse.json(state.schedule)
        : HttpResponse.json({ status: 404, code: 'not_found' }, { status: 404 }),
    ),
  )
  const user = userEvent.setup()
  lastQueryClient = renderInApp(
    <Routes>
      <Route path="/obligations/:id" element={<ObligationPage />} />
    </Routes>,
    { url: '/obligations/1' },
  ).queryClient
  return user
}

async function fillCreateForm(count: string, firstDate: string) {
  const form = await screen.findByRole('form', { name: 'Create schedule' })
  const countInput = within(form).getByLabelText('Instalments')
  fireEvent.change(countInput, { target: { value: count } })
  fireEvent.change(within(form).getByLabelText('First due date'), { target: { value: firstDate } })
  return form
}

describe('Obligation page: payment schedule', () => {
  it('offers to create a schedule and sends it with an idempotency key', async () => {
    const requests: { key: string | null; body: unknown }[] = []
    server.use(
      http.post('/api/obligations/1/schedule', async ({ request }) => {
        requests.push({ key: request.headers.get('Idempotency-Key'), body: await request.json() })
        return answer(
          makeSchedule([
            instalment(1),
            instalment(2, { nominalDate: '2027-02-15', dueDate: '2027-02-16' }),
            instalment(3),
            instalment(4),
          ]),
          { status: 201 },
        )
      }),
    )
    const user = renderPage(null)

    const form = await fillCreateForm('4', '2027-01-15')
    await user.click(within(form).getByRole('button', { name: 'Create schedule' }))

    const table = await screen.findByRole('table', { name: 'Instalments' })
    expect(requests).toEqual([
      { key: expect.any(String), body: { instalmentCount: 4, firstDueDate: '2027-01-15' } },
    ])
    expect(within(table).getAllByRole('row')).toHaveLength(5)
    // A date moved off a holiday shows where it came from.
    expect(within(table).getByText(/from Mon, Feb 15, 2027/)).toBeInTheDocument()
    expect(screen.getByLabelText('Schedule totals')).toHaveTextContent('Still to collect$1,000.00')
  })

  it('after an unknown outcome, retries the same request with the same key', async () => {
    const keys: (string | null)[] = []
    let fail = true
    server.use(
      http.post('/api/obligations/1/schedule', ({ request }) => {
        keys.push(request.headers.get('Idempotency-Key'))
        if (fail) return HttpResponse.json({ status: 503 }, { status: 503 })
        return answer(makeSchedule(fourOf250()), { status: 201 })
      }),
    )
    const user = renderPage(null)
    const form = await fillCreateForm('4', '2027-01-15')
    await user.click(within(form).getByRole('button', { name: 'Create schedule' }))

    expect(await screen.findByRole('alert')).toHaveTextContent(/do not know yet/)
    expect(within(form).getByLabelText('Instalments')).toBeDisabled()

    fail = false
    await user.click(within(form).getByRole('button', { name: 'Retry' }))

    await screen.findByRole('table', { name: 'Instalments' })
    expect(keys.length).toBeGreaterThanOrEqual(3) // two failed attempts (one automatic retry), then success
    expect(new Set(keys).size).toBe(1)
  })

  it('shows a refused date next to the date field', async () => {
    server.use(
      http.post('/api/obligations/1/schedule', () =>
        HttpResponse.json(
          { status: 400, code: 'invalid_due_date', detail: 'The date must be after today.' },
          { status: 400 },
        ),
      ),
    )
    const user = renderPage(null)
    const form = await fillCreateForm('4', '2026-12-01')
    await user.click(within(form).getByRole('button', { name: 'Create schedule' }))

    expect(await within(form).findByText('The date must be after today.')).toBeInTheDocument()
    expect(within(form).getByLabelText('First due date')).toHaveAttribute('aria-invalid', 'true')
  })

  it('edits an instalment and maps a server refusal onto the field', async () => {
    const bodies: unknown[] = []
    server.use(
      http.put('/api/obligations/1/schedule/instalments/inst-2', async ({ request }) => {
        const body = (await request.json()) as { dueDate: string; amount: number }
        bodies.push(body)
        if (body.dueDate === '2027-02-20')
          return HttpResponse.json(
            { status: 400, code: 'not_a_business_day', detail: '2027-02-20 is a weekend.' },
            { status: 400 },
          )
        return answer(
          makeSchedule([
            instalment(1),
            instalment(2, {
              dueDate: body.dueDate,
              nominalDate: body.dueDate,
              amount: body.amount,
              updatedBy: 'alice',
            }),
            instalment(3),
            instalment(4),
          ]),
        )
      }),
    )
    const user = renderPage(makeSchedule(fourOf250()))
    const table = await screen.findByRole('table', { name: 'Instalments' })
    await user.click(
      within(within(table).getAllByRole('row')[2]).getByRole('button', { name: 'Edit' }),
    )

    const dialog = await screen.findByRole('dialog', { name: 'Instalment 2' })
    fireEvent.change(within(dialog).getByLabelText('Due date'), { target: { value: '2027-02-20' } })
    await user.clear(within(dialog).getByLabelText('Amount (USD)'))
    await user.type(within(dialog).getByLabelText('Amount (USD)'), '100.50')
    await user.click(within(dialog).getByRole('button', { name: 'Save' }))
    expect(await within(dialog).findByText('2027-02-20 is a weekend.')).toBeInTheDocument()

    fireEvent.change(within(dialog).getByLabelText('Due date'), { target: { value: '2027-02-19' } })
    await user.click(within(dialog).getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(bodies.at(-1)).toEqual({ dueDate: '2027-02-19', amount: 100.5 })
    const row = within(table).getAllByRole('row')[2]
    expect(row).toHaveTextContent('$100.50')
    expect(row).toHaveTextContent('alice')
  })

  it('cancels an instalment; a cancelled one has no actions', async () => {
    server.use(
      http.post('/api/obligations/1/schedule/instalments/inst-1/cancel', () =>
        answer(
          makeSchedule([
            instalment(1, { status: 'Cancelled', updatedBy: 'alice' }),
            ...fourOf250().slice(1),
          ]),
        ),
      ),
    )
    const user = renderPage(makeSchedule(fourOf250()))

    await user.click(await screen.findByRole('button', { name: 'Cancel instalment 1' }))

    const row = (await screen.findByText('Cancelled')).closest('tr')!
    expect(within(row).queryByRole('button')).not.toBeInTheDocument()
    expect(screen.getByLabelText('Schedule totals')).toHaveTextContent('Not scheduled$250.00')
  })

  it('after a conflict shows the server’s schedule instead of the stale one', async () => {
    let reads = 0
    server.use(
      http.get('/api/obligations/1', () => HttpResponse.json(obligation)),
      http.get('/api/obligations/1/schedule', () => {
        reads++
        // The second read: an early repayment trimmed the schedule meanwhile.
        return HttpResponse.json(
          reads === 1
            ? makeSchedule(fourOf250())
            : makeSchedule([
                instalment(1),
                instalment(2, { amount: 150 }),
                instalment(3, { status: 'Removed' }),
                instalment(4, { status: 'Removed' }),
              ]),
        )
      }),
      http.put('/api/obligations/1/schedule/instalments/inst-2', () =>
        HttpResponse.json(
          {
            status: 409,
            code: 'schedule_exceeds_outstanding',
            detail: 'Planned would exceed 400.',
          },
          { status: 409 },
        ),
      ),
    )
    const user = userEvent.setup()
    renderInApp(
      <Routes>
        <Route path="/obligations/:id" element={<ObligationPage />} />
      </Routes>,
      { url: '/obligations/1' },
    )
    const table = await screen.findByRole('table', { name: 'Instalments' })
    await user.click(
      within(within(table).getAllByRole('row')[2]).getByRole('button', { name: 'Edit' }),
    )
    const dialog = await screen.findByRole('dialog', { name: 'Instalment 2' })
    await user.click(within(dialog).getByRole('button', { name: 'Save' }))

    // The refusal was about an amount that is no longer there: the dialog says the instalment changed.
    expect(await within(dialog).findByText(/The instalment changed meanwhile/)).toBeInTheDocument()
    expect(within(dialog).getByLabelText('Amount (USD)')).toHaveValue('150.00')
    await waitFor(() => expect(within(table).getAllByText('Removed')).toHaveLength(2))
    expect(reads).toBe(2)
  })
})

describe('Obligation page: development tools', () => {
  it('"Due now" asks the dev API to make the instalment due and run the collection, then refreshes', async () => {
    let called = ''
    let ifMatch: string | null = null
    let reads = 0
    const user = renderPage(makeSchedule(fourOf250()))
    server.use(
      http.post(
        '/api/dev/obligations/1/schedule/instalments/:id/due-now',
        ({ params, request }) => {
          called = String(params.id)
          ifMatch = request.headers.get('If-Match')
          state.schedule = makeSchedule([
            instalment(1, { status: 'Charging', dueDate: '2026-12-02' }),
            ...[2, 3, 4].map((n) => instalment(n)),
          ])
          return HttpResponse.json({ dueDate: '2026-12-02', collectionStarted: true })
        },
      ),
      http.get('/api/obligations/1/schedule', () => {
        reads++
        return HttpResponse.json(state.schedule)
      }),
    )
    await screen.findByRole('table', { name: 'Instalments' })
    const readsBefore = reads

    await user.click(
      screen.getByRole('button', { name: 'Make instalment 1 due now (development)' }),
    )

    await waitFor(() => expect(called).toBe('inst-1'))
    expect(ifMatch).toBe('"v-1-1"') // the version on screen (ADR 0017)
    const row = (await screen.findByText('Charging')).closest('tr')!
    expect(within(row).getByText(/Dec 2, 2026/)).toBeInTheDocument()
    expect(reads).toBeGreaterThan(readsBefore) // refetched after the change
  })
})

describe('earliestDueDate', () => {
  it('is tomorrow in New York, not in UTC', () => {
    // 04:30 UTC on 1 Dec is still 30 Nov in New York: the earliest due date is 1 Dec.
    expect(earliestDueDate(new Date('2026-12-01T04:30:00Z'))).toBe('2026-12-01')
    expect(earliestDueDate(new Date('2026-12-31T20:00:00Z'))).toBe('2027-01-01')
  })
})

describe('Obligation page: edge cases', () => {
  it.each(['abc', '1e3', '-1', '0'])('says id %s does not exist instead of loading', async (id) => {
    renderInApp(
      <Routes>
        <Route path="/obligations/:id" element={<ObligationPage />} />
      </Routes>,
      { url: `/obligations/${id}` },
    )

    expect(await screen.findByRole('alert')).toHaveTextContent('This obligation does not exist.')
  })

  it('closes the edit dialog when a refresh shows the instalment is no longer planned', async () => {
    let reads = 0
    server.use(
      http.get('/api/obligations/1', () => HttpResponse.json(obligation)),
      http.get('/api/obligations/1/schedule', () => {
        reads++
        return HttpResponse.json(
          reads === 1
            ? makeSchedule(fourOf250())
            : makeSchedule([
                instalment(1),
                instalment(2, { status: 'Removed' }),
                instalment(3),
                instalment(4),
              ]),
        )
      }),
      http.put('/api/obligations/1/schedule/instalments/inst-2', () =>
        HttpResponse.json(
          { status: 409, code: 'instalment_not_planned', detail: 'Instalment 2 is Removed.' },
          { status: 409 },
        ),
      ),
    )
    const user = userEvent.setup()
    renderInApp(
      <Routes>
        <Route path="/obligations/:id" element={<ObligationPage />} />
      </Routes>,
      { url: '/obligations/1' },
    )
    const table = await screen.findByRole('table', { name: 'Instalments' })
    await user.click(
      within(within(table).getAllByRole('row')[2]).getByRole('button', { name: 'Edit' }),
    )
    const dialog = await screen.findByRole('dialog', { name: 'Instalment 2' })
    await user.click(within(dialog).getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
  })

  it('shows the server’s current schedule after a replayed create, not the old stored answer', async () => {
    // The server replays the body stored when the key was first used; the schedule was trimmed since.
    const trimmed = makeSchedule([
      instalment(1),
      instalment(2, { amount: 150 }),
      instalment(3, { status: 'Removed' }),
    ])
    server.use(
      http.post('/api/obligations/1/schedule', () => {
        state.schedule = trimmed
        return HttpResponse.json(makeSchedule([instalment(1), instalment(2), instalment(3)]), {
          status: 201,
          headers: { 'Idempotent-Replayed': 'true' },
        })
      }),
    )
    const user = renderPage(null)
    const form = await fillCreateForm('3', '2027-01-15')
    await user.click(within(form).getByRole('button', { name: 'Create schedule' }))

    const table = await screen.findByRole('table', { name: 'Instalments' })
    await waitFor(() => expect(within(table).getByText('Removed')).toBeInTheDocument())
    expect(within(table).getByText('$150.00')).toBeInTheDocument()
  })

  it('an untouched field of the open edit dialog follows a refresh, a touched one stays', async () => {
    const bodies: unknown[] = []
    server.use(
      http.put('/api/obligations/1/schedule/instalments/inst-2', async ({ request }) => {
        bodies.push(await request.json())
        return answer(state.schedule!)
      }),
    )
    const user = renderPage(makeSchedule(fourOf250()))
    const table = await screen.findByRole('table', { name: 'Instalments' })
    await user.click(
      within(within(table).getAllByRole('row')[2]).getByRole('button', { name: 'Edit' }),
    )
    const dialog = await screen.findByRole('dialog', { name: 'Instalment 2' })
    fireEvent.change(within(dialog).getByLabelText('Due date'), { target: { value: '2027-02-19' } })

    // Another operator lowered the amount meanwhile; the page refetches.
    state.schedule = makeSchedule([
      instalment(1),
      instalment(2, { amount: 120 }),
      instalment(3),
      instalment(4),
    ])
    await lastQueryClient!.invalidateQueries()
    await waitFor(() => expect(within(dialog).getByLabelText('Amount (USD)')).toHaveValue('120.00'))
    await user.click(within(dialog).getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(bodies).toEqual([{ dueDate: '2027-02-19', amount: 120 }]))
  })

  it('a change based on an old version shows who changed it, and can be saved over it knowingly', async () => {
    const sent: (string | null)[] = []
    server.use(
      http.put('/api/obligations/1/schedule/instalments/inst-2', async ({ request }) => {
        const ifMatch = request.headers.get('If-Match')
        sent.push(ifMatch)
        if (ifMatch === '"v-2-1"') {
          // Bob saved first: the server holds his version now.
          state.schedule = makeSchedule([
            instalment(1),
            instalment(2, { amount: 120, updatedBy: 'bob', version: '"v-2-2"' }),
            instalment(3),
            instalment(4),
          ])
          return HttpResponse.json(
            {
              status: 412,
              code: 'version_mismatch',
              detail: 'Instalment 2 changed since you read it.',
            },
            { status: 412 },
          )
        }
        const body = (await request.json()) as { dueDate: string; amount: number }
        return answer(
          makeSchedule([
            instalment(1),
            instalment(2, { amount: body.amount, updatedBy: 'alice', version: '"v-2-3"' }),
            instalment(3),
            instalment(4),
          ]),
        )
      }),
    )
    const user = renderPage(makeSchedule(fourOf250()))
    const table = await screen.findByRole('table', { name: 'Instalments' })
    await user.click(
      within(within(table).getAllByRole('row')[2]).getByRole('button', { name: 'Edit' }),
    )
    const dialog = await screen.findByRole('dialog', { name: 'Instalment 2' })
    await user.clear(within(dialog).getByLabelText('Amount (USD)'))
    await user.type(within(dialog).getByLabelText('Amount (USD)'), '100')
    await user.click(within(dialog).getByRole('button', { name: 'Save' }))

    const conflict = await within(dialog).findByText(
      /bob changed this instalment while you were editing it/,
    )
    expect(conflict).toHaveTextContent('$120.00')
    expect(within(dialog).getByLabelText('Amount (USD)')).toHaveValue('100') // the operator's own value stays

    await user.click(within(dialog).getByRole('button', { name: 'Save mine anyway' }))

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(sent).toEqual(['"v-2-1"', '"v-2-2"'])
    expect(within(table).getAllByRole('row')[2]).toHaveTextContent('$100.00')
  })

  it('until the current version has loaded, the conflict panel shows nothing stale and cannot overwrite', async () => {
    const user = renderPage(makeSchedule(fourOf250()))
    // After renderPage: its own handlers are registered later and would otherwise take precedence.
    let conflicted = false
    server.use(
      http.get('/api/obligations/1/schedule', async () => {
        if (conflicted) await delay(300) // the refetch after the 412 is slow
        return HttpResponse.json(state.schedule)
      }),
      http.put('/api/obligations/1/schedule/instalments/inst-2', () => {
        conflicted = true
        state.schedule = makeSchedule([
          instalment(1),
          instalment(2, { amount: 120, updatedBy: 'bob', version: '"v-2-2"' }),
          instalment(3),
          instalment(4),
        ])
        return HttpResponse.json({ status: 412, code: 'version_mismatch' }, { status: 412 })
      }),
    )
    const table = await screen.findByRole('table', { name: 'Instalments' })
    await user.click(
      within(within(table).getAllByRole('row')[2]).getByRole('button', { name: 'Edit' }),
    )
    const dialog = await screen.findByRole('dialog', { name: 'Instalment 2' })
    await user.click(within(dialog).getByRole('button', { name: 'Save' }))

    expect(await within(dialog).findByText(/Loading the current version/)).toBeInTheDocument()
    expect(within(dialog).getByRole('button', { name: 'Save mine anyway' })).toBeDisabled()
    expect(await within(dialog).findByText(/bob changed this instalment/)).toBeInTheDocument()
    expect(within(dialog).getByRole('button', { name: 'Save mine anyway' })).toBeEnabled()
  })
})

describe('Obligation page: its payments', () => {
  it('links to the payments list searched by this obligation’s reference', async () => {
    renderPage(null)

    expect(await screen.findByRole('link', { name: 'This obligation’s payments' })).toHaveAttribute(
      'href',
      '/payments?q=LN-1001',
    )
  })
})

describe('Obligation page: new payment', () => {
  it('creates a payment for this obligation without asking which one', async () => {
    let body = ''
    server.use(
      http.post('/api/payments', async ({ request }) => {
        body = await request.text()
        return HttpResponse.json(makePayment({ amount: 120.5, status: 'Processing' }), {
          status: 201,
        })
      }),
    )
    const user = renderPage(null)
    await user.click(await screen.findByRole('button', { name: 'New payment' }))

    const dialog = await screen.findByRole('dialog', { name: 'New payment' })
    expect(within(dialog).queryByLabelText('Obligation')).not.toBeInTheDocument()
    expect(await within(dialog).findByText('LN-1001 · John Carter')).toBeInTheDocument()
    await user.type(within(dialog).getByLabelText('Amount (USD)'), '120.50')
    await user.click(within(dialog).getByRole('button', { name: 'Create payment' }))

    await waitFor(() => expect(dialog).not.toBeInTheDocument())
    expect(JSON.parse(body)).toEqual({ obligationId: 1, amount: 120.5, currency: 'USD' })
    expect(body).toContain('"amount":120.50')
  })

  it('a paid-off obligation offers no payment', async () => {
    server.use(
      http.get('/api/obligations/1', () =>
        HttpResponse.json({
          ...obligation,
          status: 'PaidOff',
          outstandingAmount: 0,
          availableAmount: 0,
        }),
      ),
    )
    renderInApp(
      <Routes>
        <Route path="/obligations/:id" element={<ObligationPage />} />
      </Routes>,
      { url: '/obligations/1' },
    )

    expect(await screen.findByText(/Paid off/)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'New payment' })).not.toBeInTheDocument()
  })

  it('after an unknown outcome, closing and reopening resumes the same request with the same key', async () => {
    const keys: (string | null)[] = []
    const bodies: string[] = []
    let fail = true
    server.use(
      http.post('/api/payments', async ({ request }) => {
        keys.push(request.headers.get('Idempotency-Key'))
        bodies.push(await request.text())
        if (fail) return HttpResponse.json({ status: 503 }, { status: 503 })
        return HttpResponse.json(makePayment({ amount: 40, status: 'Processing' }), { status: 201 })
      }),
    )
    const user = renderPage(null)
    await user.click(await screen.findByRole('button', { name: 'New payment' }))
    let dialog = await screen.findByRole('dialog', { name: 'New payment' })
    await within(dialog).findByText('LN-1001 · John Carter')
    await user.type(within(dialog).getByLabelText('Amount (USD)'), '40')
    await user.click(within(dialog).getByRole('button', { name: 'Create payment' }))
    expect(await within(dialog).findByRole('alert')).toHaveTextContent(/do not know yet/)

    await user.click(within(dialog).getByRole('button', { name: 'Close (keep for retry)' }))
    await user.click(await screen.findByRole('button', { name: 'Resume payment' }))
    dialog = await screen.findByRole('dialog', { name: 'New payment' })
    expect(within(dialog).getByLabelText('Amount (USD)')).toHaveValue('40')

    fail = false
    await user.click(within(dialog).getByRole('button', { name: 'Retry' }))

    await waitFor(() => expect(dialog).not.toBeInTheDocument())
    expect(await screen.findByRole('button', { name: 'New payment' })).toBeInTheDocument()
    expect(keys.length).toBeGreaterThanOrEqual(3) // two failed attempts (one automatic retry), then success
    expect(keys[0]).toMatch(/^[0-9a-f-]{36}$/)
    expect(new Set(keys).size).toBe(1)
    expect(new Set(bodies).size).toBe(1)
  })

  it('pays into the page’s obligation even when it is not among the dialog’s list of active ones', async () => {
    let body = ''
    server.use(
      // The active list (first 100) does not contain it: the dialog must not depend on that list.
      http.get('/api/obligations', () => HttpResponse.json(paged([]))),
      http.post('/api/payments', async ({ request }) => {
        body = await request.text()
        return HttpResponse.json(makePayment({ amount: 15, status: 'Processing' }), { status: 201 })
      }),
    )
    const user = renderPage(null)
    await user.click(await screen.findByRole('button', { name: 'New payment' }))
    const dialog = await screen.findByRole('dialog', { name: 'New payment' })

    expect(within(dialog).getByText('LN-1001 · John Carter')).toBeInTheDocument()
    expect(within(dialog).getByText(/available \$1,000\.00/)).toBeInTheDocument()
    await user.type(within(dialog).getByLabelText('Amount (USD)'), '1000.01')
    await user.click(within(dialog).getByRole('button', { name: 'Create payment' }))
    expect(await within(dialog).findByText(/At most \$1,000\.00 is available/)).toBeInTheDocument()
    expect(body).toBe('')

    await user.clear(within(dialog).getByLabelText('Amount (USD)'))
    await user.type(within(dialog).getByLabelText('Amount (USD)'), '15')
    await user.click(within(dialog).getByRole('button', { name: 'Create payment' }))
    await waitFor(() => expect(dialog).not.toBeInTheDocument())
    expect(JSON.parse(body)).toMatchObject({ obligationId: 1, amount: 15 })
  })

  it('an unresolved payment from this page turns "New payment" on the payments page into "Resume payment"', async () => {
    server.use(
      http.post('/api/payments', () => HttpResponse.json({ status: 503 }, { status: 503 })),
    )
    const user = renderPage(null)
    await user.click(await screen.findByRole('button', { name: 'New payment' }))
    const dialog = await screen.findByRole('dialog', { name: 'New payment' })
    await user.type(within(dialog).getByLabelText('Amount (USD)'), '40')
    await user.click(within(dialog).getByRole('button', { name: 'Create payment' }))
    expect(await within(dialog).findByRole('alert')).toHaveTextContent(/do not know yet/)
    await user.click(within(dialog).getByRole('button', { name: 'Close (keep for retry)' }))
    cleanup() // leave the page: its component state is gone

    renderInApp(<PaymentsPage />)

    expect(await screen.findByRole('button', { name: 'Resume payment' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'New payment' })).not.toBeInTheDocument()
  })

  it('keeps "Resume payment" after the obligation got paid off, and offers nothing new', async () => {
    let status: 'Active' | 'PaidOff' = 'Active'
    server.use(
      http.post('/api/payments', () => HttpResponse.json({ status: 503 }, { status: 503 })),
    )
    const user = renderPage(null)
    server.use(
      http.get('/api/obligations/1', () =>
        HttpResponse.json(
          status === 'Active'
            ? obligation
            : { ...obligation, status, outstandingAmount: 0, availableAmount: 0 },
        ),
      ),
    )
    await user.click(await screen.findByRole('button', { name: 'New payment' }))
    let dialog = await screen.findByRole('dialog', { name: 'New payment' })
    await user.type(within(dialog).getByLabelText('Amount (USD)'), '1000')
    await user.click(within(dialog).getByRole('button', { name: 'Create payment' }))
    expect(await within(dialog).findByRole('alert')).toHaveTextContent(/do not know yet/)
    await user.click(within(dialog).getByRole('button', { name: 'Close (keep for retry)' }))

    // The payment went through after all and paid the obligation off.
    status = 'PaidOff'
    await lastQueryClient!.invalidateQueries()
    expect(await screen.findByText(/Paid off/)).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Resume payment' }))
    dialog = await screen.findByRole('dialog', { name: 'New payment' })
    expect(within(dialog).getByRole('button', { name: 'Retry' })).toBeEnabled()
  })

  it('without live updates, polls the obligation while something is reserved', async () => {
    let reads = 0
    server.use(
      http.get('/api/obligations/1', () => {
        reads++
        return HttpResponse.json({ ...obligation, reservedAmount: 40, availableAmount: 960 })
      }),
    )
    renderInApp(
      <Routes>
        <Route path="/obligations/:id" element={<ObligationPage />} />
      </Routes>,
      { url: '/obligations/1' },
    )
    await screen.findByText(/reserved \$40\.00/)

    await waitFor(() => expect(reads).toBeGreaterThanOrEqual(2), { timeout: 4000 })
  })
})

function pendingFor(partner: string, input: CreatePaymentInput, savedAt = Date.now()) {
  usePendingPaymentStore.setState({ byPartner: { [partner]: { input, savedAt } } })
}

const pendingInput = (overrides: Partial<CreatePaymentInput> = {}): CreatePaymentInput => ({
  obligationId: 1,
  amount: '40',
  idempotencyKey: '7d6f3c1e-2b1a-4c5d-9e8f-0a1b2c3d4e5f',
  ...overrides,
})

function renderObligation() {
  server.use(
    http.get('/api/obligations/1', () => HttpResponse.json(obligation)),
    http.get('/api/obligations/1/schedule', () =>
      HttpResponse.json({ status: 404, code: 'not_found' }, { status: 404 }),
    ),
  )
  lastQueryClient = renderInApp(
    <Routes>
      <Route path="/obligations/:id" element={<ObligationPage />} />
    </Routes>,
    { url: '/obligations/1' },
  ).queryClient
}

describe('Obligation page: the pending payment request', () => {
  it('a request for another obligation is resumed on that obligation’s page, never in this page’s dialog', async () => {
    pendingFor('acme', pendingInput({ obligationId: 7 }))
    renderObligation()

    const notice = (await screen.findByText(/has no known outcome yet/)).closest('p')!
    expect(notice).toHaveTextContent(/for another obligation has no known outcome/)
    expect(within(notice).getByRole('link', { name: 'another obligation' })).toHaveAttribute(
      'href',
      '/obligations/7',
    )
    expect(screen.queryByRole('button', { name: 'New payment' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Resume payment' })).not.toBeInTheDocument()
  })

  it('belongs to its partner: another partner’s request neither shows nor is overwritten', async () => {
    pendingFor('globex', pendingInput())
    let body = ''
    server.use(
      http.post('/api/payments', async ({ request }) => {
        body = await request.text()
        return HttpResponse.json({ status: 503 }, { status: 503 })
      }),
    )
    const user = userEvent.setup()
    renderObligation()
    await user.click(await screen.findByRole('button', { name: 'New payment' }))
    const dialog = await screen.findByRole('dialog', { name: 'New payment' })
    await user.type(within(dialog).getByLabelText('Amount (USD)'), '25')
    await user.click(within(dialog).getByRole('button', { name: 'Create payment' }))
    expect(await within(dialog).findByRole('alert')).toHaveTextContent(/do not know yet/)

    expect(body).not.toBe('')
    const { byPartner } = usePendingPaymentStore.getState()
    expect(byPartner.globex?.input.idempotencyKey).toBe(pendingInput().idempotencyKey)
    expect(byPartner.acme?.input.amount).toBe('25')
  })

  it('is saved before the request is sent, so a reload while it is in flight keeps the key', async () => {
    let sent = false
    server.use(
      http.post('/api/payments', async () => {
        sent = true
        await delay('infinite')
        return HttpResponse.json({})
      }),
    )
    const user = userEvent.setup()
    renderObligation()
    await user.click(await screen.findByRole('button', { name: 'New payment' }))
    const dialog = await screen.findByRole('dialog', { name: 'New payment' })
    await user.type(within(dialog).getByLabelText('Amount (USD)'), '30')
    await user.click(within(dialog).getByRole('button', { name: 'Create payment' }))
    await waitFor(() => expect(sent).toBe(true))

    const stored = JSON.parse(sessionStorage.getItem('payment-platform.pending-payment') ?? '{}')
    expect(stored.state.byPartner.acme.input).toMatchObject({ obligationId: 1, amount: '30' })
  })

  it('comes back from sessionStorage after a reload', async () => {
    sessionStorage.setItem(
      'payment-platform.pending-payment',
      JSON.stringify({
        state: { byPartner: { acme: { input: pendingInput(), savedAt: Date.now() } } },
        version: 1,
      }),
    )
    await usePendingPaymentStore.persist.rehydrate()
    const sent: { key: string | null; body: string }[] = []
    server.use(
      http.post('/api/payments', async ({ request }) => {
        sent.push({ key: request.headers.get('Idempotency-Key'), body: await request.text() })
        return HttpResponse.json(makePayment({ amount: 40, status: 'Processing' }), { status: 201 })
      }),
    )
    const user = userEvent.setup()
    renderInApp(<PaymentsPage />)

    await user.click(await screen.findByRole('button', { name: 'Resume payment' }))
    const dialog = await screen.findByRole('dialog', { name: 'New payment' })
    expect(await within(dialog).findByText(/LN-1001 · John Carter/)).toBeInTheDocument()
    await user.click(within(dialog).getByRole('button', { name: 'Retry' }))

    await waitFor(() => expect(dialog).not.toBeInTheDocument())
    expect(sent).toEqual([
      {
        key: pendingInput().idempotencyKey,
        body: '{"obligationId":1,"amount":40,"currency":"USD"}',
      },
    ])
    expect(usePendingPaymentStore.getState().byPartner.acme).toBeUndefined()
  })

  it('a resumed request refused on retry still names its obligation (not an empty select)', async () => {
    pendingFor('acme', pendingInput({ obligationId: 99 }))
    server.use(
      http.post('/api/payments', () =>
        HttpResponse.json(
          {
            status: 409,
            code: 'insufficient_available_amount',
            detail: 'Only $10.00 is available',
          },
          { status: 409 },
        ),
      ),
    )
    const user = userEvent.setup()
    renderInApp(<PaymentsPage />)
    await user.click(await screen.findByRole('button', { name: 'Resume payment' }))
    const dialog = await screen.findByRole('dialog', { name: 'New payment' })
    expect(within(dialog).getByText('Obligation: #99')).toBeInTheDocument()

    await user.click(within(dialog).getByRole('button', { name: 'Retry' }))

    await waitFor(() =>
      expect(within(dialog).getByRole('button', { name: 'Create payment' })).toBeInTheDocument(),
    )
    expect(within(dialog).getByText('Obligation: #99')).toBeInTheDocument()
    expect(within(dialog).queryByRole('combobox')).not.toBeInTheDocument()
  })

  it('checks the age again when retrying, not only when the page opened', async () => {
    let posted = false
    server.use(http.post('/api/payments', () => ((posted = true), HttpResponse.json({}))))
    pendingFor('acme', pendingInput())
    const user = userEvent.setup()
    renderObligation()
    await user.click(await screen.findByRole('button', { name: 'Resume payment' }))
    const dialog = await screen.findByRole('dialog', { name: 'New payment' })

    // The page stayed open past the server's 24 hours.
    const later = Date.now() + 24 * 60 * 60 * 1000
    vi.spyOn(Date, 'now').mockReturnValue(later)
    try {
      await user.click(within(dialog).getByRole('button', { name: 'Retry' }))
      expect(await within(dialog).findByText(/too old to retry safely/)).toBeInTheDocument()
      expect(posted).toBe(false)

      // Closed: the page now offers only the check-and-dismiss way out, not the same refused Retry.
      await user.click(within(dialog).getByRole('button', { name: 'Close (keep for retry)' }))
      expect(
        await screen.findByRole('button', { name: 'I have checked: dismiss' }),
      ).toBeInTheDocument()
      expect(screen.queryByRole('button', { name: 'Resume payment' })).not.toBeInTheDocument()
    } finally {
      vi.restoreAllMocks()
    }
  })

  it('the automatic retry, held back while the tab was hidden past 24 hours, is not sent', async () => {
    let posts = 0
    const later = Date.now() + 24 * 60 * 60 * 1000
    server.use(
      http.post('/api/payments', () => {
        posts++
        // The answer is lost, and the operator leaves the tab hidden for more than a day.
        focusManager.setFocused(false)
        vi.spyOn(Date, 'now').mockReturnValue(later)
        return HttpResponse.json({ status: 503 }, { status: 503 })
      }),
    )
    const user = userEvent.setup()
    renderObligation()
    try {
      await user.click(await screen.findByRole('button', { name: 'New payment' }))
      const dialog = await screen.findByRole('dialog', { name: 'New payment' })
      await user.type(within(dialog).getByLabelText('Amount (USD)'), '40')
      await user.click(within(dialog).getByRole('button', { name: 'Create payment' }))

      // The automatic retry is really held back (waiting for focus), not merely not yet due.
      const mutation = () => lastQueryClient!.getMutationCache().getAll()[0]
      await waitFor(() => expect(mutation()?.state.isPaused).toBe(true))
      expect(posts).toBe(1)

      focusManager.setFocused(true) // back after more than 24 hours: the paused retry runs now

      expect(await within(dialog).findByText(/too old to retry safely/)).toBeInTheDocument()
      expect(posts).toBe(1)
      await user.click(within(dialog).getByRole('button', { name: 'Cancel' }))
      expect(
        await screen.findByRole('button', { name: 'I have checked: dismiss' }),
      ).toBeInTheDocument()
    } finally {
      focusManager.setFocused(undefined)
      vi.restoreAllMocks()
    }
  })

  it('an open dialog does not follow the browser to another obligation', async () => {
    server.use(
      http.get('/api/obligations/2', () =>
        HttpResponse.json({
          ...obligation,
          id: 2,
          reference: 'LN-1002',
          customerName: 'Maria Lopez',
        }),
      ),
      http.get('/api/obligations/2/schedule', () =>
        HttpResponse.json({ status: 404, code: 'not_found' }, { status: 404 }),
      ),
    )
    server.use(
      http.get('/api/obligations/1', () => HttpResponse.json(obligation)),
      http.get('/api/obligations/1/schedule', () =>
        HttpResponse.json({ status: 404, code: 'not_found' }, { status: 404 }),
      ),
    )
    const user = userEvent.setup()
    // The modal does not stop browser navigation; a link outside the page stands in for Back/Forward.
    renderInApp(
      <>
        <Link to="/obligations/2">to 2</Link>
        <Routes>
          <Route path="/obligations/:id" element={<ObligationPage />} />
        </Routes>
      </>,
      { url: '/obligations/1' },
    )
    await user.click(await screen.findByRole('button', { name: 'New payment' }))
    await screen.findByRole('dialog', { name: 'New payment' })

    fireEvent.click(screen.getByRole('link', { name: 'to 2' }))

    expect(await screen.findByRole('heading', { name: /LN-1002/ })).toBeInTheDocument()
    expect(screen.queryByRole('dialog', { name: 'New payment' })).not.toBeInTheDocument()
  })

  it('too old to retry safely: no retry is offered, only a check of the list and a dismissal', async () => {
    let posted = false
    server.use(http.post('/api/payments', () => ((posted = true), HttpResponse.json({}))))
    pendingFor('acme', pendingInput(), Date.now() - 24 * 60 * 60 * 1000)
    const user = userEvent.setup()
    renderObligation()

    expect(await screen.findByText(/too old to retry safely/)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Resume payment' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'New payment' })).not.toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'I have checked: dismiss' }))
    expect(await screen.findByRole('button', { name: 'New payment' })).toBeInTheDocument()
    expect(posted).toBe(false)
  })

  it('a dialog open while the obligation gets paid off refuses a new payment', async () => {
    let status: 'Active' | 'PaidOff' = 'Active'
    const user = renderPage(null)
    server.use(
      http.get('/api/obligations/1', () =>
        HttpResponse.json(
          status === 'Active'
            ? obligation
            : { ...obligation, status, outstandingAmount: 0, availableAmount: 0 },
        ),
      ),
    )
    await user.click(await screen.findByRole('button', { name: 'New payment' }))
    const dialog = await screen.findByRole('dialog', { name: 'New payment' })
    expect(within(dialog).getByRole('button', { name: 'Create payment' })).toBeEnabled()

    status = 'PaidOff'
    await lastQueryClient!.invalidateQueries()

    expect(
      await within(dialog).findByText(/paid off: it takes no new payments/),
    ).toBeInTheDocument()
    expect(within(dialog).getByRole('button', { name: 'Create payment' })).toBeDisabled()
  })
})
