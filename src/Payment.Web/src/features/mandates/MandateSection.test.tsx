import { fireEvent, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { describe, expect, it } from 'vitest'
import { renderInApp } from '../../test/render'
import { server } from '../../test/server'
import { pendingPollInterval, type Mandate } from './api'
import { MandateSection } from './MandateSection'

function makeMandate(overrides: Partial<Mandate> = {}): Mandate {
  return {
    id: 'm-1',
    obligationId: 1,
    status: 'Active',
    accountLast4: '6789',
    providerMandateId: 'prov-m-1',
    failureReason: null,
    createdBy: 'alice',
    createdAt: '2026-12-01T15:00:00Z',
    revokedBy: null,
    revokedAt: null,
    providerRevokedAt: null,
    updatedAt: '2026-12-01T15:00:00Z',
    ...overrides,
  }
}

describe('Mandate section', () => {
  it('creates a mandate with an idempotency key and follows it while pending', async () => {
    // The server's state: none, then Pending (registration queued), then Active after two more reads.
    let created = false
    let readsSinceCreate = 0
    const keys: (string | null)[] = []
    server.use(
      http.get('/api/obligations/1/mandate', () => {
        if (!created) return HttpResponse.json({ status: 404 }, { status: 404 })
        readsSinceCreate++
        return HttpResponse.json(
          makeMandate(
            readsSinceCreate <= 1
              ? { status: 'Pending', providerMandateId: null }
              : { status: 'Active' },
          ),
        )
      }),
      http.post('/api/obligations/1/mandate', ({ request }) => {
        keys.push(request.headers.get('Idempotency-Key'))
        created = true
        return HttpResponse.json(makeMandate({ status: 'Pending', providerMandateId: null }), {
          status: 201,
        })
      }),
    )
    const user = userEvent.setup()
    renderInApp(<MandateSection obligationId={1} obligationActive />)

    const form = await screen.findByRole('form', { name: 'Create mandate' })
    fireEvent.change(within(form).getByLabelText('Account (last 4 digits)'), {
      target: { value: '6789' },
    })
    await user.click(within(form).getByRole('button', { name: 'Create mandate' }))

    expect(await screen.findByText(/registering with the provider/)).toBeInTheDocument()
    expect(keys).toEqual([expect.any(String)])
    // Polled until the provider answered.
    expect(
      await screen.findByRole('button', { name: 'Revoke mandate' }, { timeout: 4000 }),
    ).toBeInTheDocument()
  })

  it('rejects anything but four digits before calling the API', async () => {
    let posted = false
    server.use(
      http.post('/api/obligations/1/mandate', () => {
        posted = true
        return HttpResponse.json({}, { status: 201 })
      }),
    )
    const user = userEvent.setup()
    renderInApp(<MandateSection obligationId={1} obligationActive />)
    const form = await screen.findByRole('form', { name: 'Create mandate' })
    fireEvent.change(within(form).getByLabelText('Account (last 4 digits)'), {
      target: { value: '12a' },
    })
    await user.click(within(form).getByRole('button', { name: 'Create mandate' }))

    expect(
      await within(form).findByText('Enter the last 4 digits of the bank account'),
    ).toBeInTheDocument()
    expect(posted).toBe(false)
  })

  it('revokes the mandate on screen, by its id, and then offers a new one', async () => {
    let revoked = false
    const revokedMandate = () =>
      makeMandate({ status: 'Revoked', revokedBy: 'alice', revokedAt: '2026-12-01T16:00:00Z' })
    server.use(
      http.get('/api/obligations/1/mandate', () =>
        HttpResponse.json(revoked ? revokedMandate() : makeMandate()),
      ),
      http.post('/api/obligations/1/mandates/m-1/revoke', () => {
        revoked = true
        return HttpResponse.json(revokedMandate())
      }),
    )
    const user = userEvent.setup()
    renderInApp(<MandateSection obligationId={1} obligationActive />)

    await user.click(await screen.findByRole('button', { name: 'Revoke mandate' }))

    expect(
      await screen.findByText(/revoked by alice \(provider not yet confirmed\)/),
    ).toBeInTheDocument()
    expect(screen.getByRole('form', { name: 'Create mandate' })).toBeInTheDocument()
    await waitFor(() =>
      expect(screen.queryByRole('button', { name: 'Revoke mandate' })).not.toBeInTheDocument(),
    )
  })

  it('offers no new mandate for a paid-off obligation', async () => {
    renderInApp(<MandateSection obligationId={1} obligationActive={false} />)

    expect(await screen.findByText('The obligation is paid off.')).toBeInTheDocument()
    expect(screen.queryByRole('form', { name: 'Create mandate' })).not.toBeInTheDocument()
  })

  it('polls each pending mandate for its own first fetches, not the query’s lifetime', () => {
    const first = makeMandate({ id: 'm-1', status: 'Pending' })
    const second = makeMandate({ id: 'm-2', status: 'Pending' })

    expect(pendingPollInterval(first, 5, { id: 'm-1', count: 5 })).toBe(2000)
    expect(pendingPollInterval(first, 35, { id: 'm-1', count: 5 })).toBe(false) // gave up on m-1
    // A new pending mandate later in the same query: counted from when it was first seen.
    expect(pendingPollInterval(second, 40, { id: 'm-2', count: 40 })).toBe(2000)
    expect(pendingPollInterval(second, 40, { id: 'm-1', count: 5 })).toBe(2000)
    expect(pendingPollInterval(makeMandate({ status: 'Active' }), 1, null)).toBe(false)
  })
})
