import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { describe, expect, it } from 'vitest'
import { renderInApp } from '../../test/render'
import { server } from '../../test/server'
import type { SimulationView } from './api'
import { SimulationPage } from './SimulationPage'

const view: SimulationView = {
  settings: {
    latencyMs: 0,
    failNextRequests: 0,
    failureRate: 0,
    failureStatusCode: 503,
    retryAfterSeconds: null,
    timeoutNextRequests: 0,
    timeoutMode: 'afterCharge', // the provider's wire format (camelCase enums)
    hangMs: 10000,
    processingDelayMs: 1000,
    declineCents: 13,
    duplicateWebhooks: 0,
    outOfOrderWebhooks: false,
  },
  stats: { paymentRequests: 7, failed: 2, timedOut: 1, replayed: 1 },
}

describe('SimulationPage', () => {
  it('shows the provider counters and current settings', async () => {
    server.use(http.get('/provider/simulation/settings', () => HttpResponse.json(view)))

    renderInApp(<SimulationPage />, { url: '/simulation' })

    expect(await screen.findByLabelText('Provider counters')).toHaveTextContent(
      'Requests 7 · failed 2 · timed out 1 · replayed 1',
    )
    expect(screen.getByLabelText('Fail next requests')).toHaveValue(0)
    expect(screen.getByLabelText('Timeout mode')).toHaveValue('afterCharge')
  })

  it('applies edited settings as numbers', async () => {
    let sent: unknown
    server.use(
      http.get('/provider/simulation/settings', () => HttpResponse.json(view)),
      http.put('/provider/simulation/settings', async ({ request }) => {
        sent = await request.json()
        return HttpResponse.json({ ...view, settings: sent })
      }),
    )
    const user = userEvent.setup()
    renderInApp(<SimulationPage />, { url: '/simulation' })
    const failNext = await screen.findByLabelText('Fail next requests')

    await user.clear(failNext)
    await user.type(failNext, '2')
    await user.selectOptions(screen.getByLabelText('Failure status'), '429')
    await user.type(screen.getByLabelText('Retry-After (s, for 429/503)'), '1')
    await user.click(screen.getByRole('button', { name: 'Apply' }))

    await waitFor(() => expect(sent).toBeDefined())
    expect(sent).toMatchObject({
      failNextRequests: 2,
      failureStatusCode: 429,
      retryAfterSeconds: 1,
    })
  })

  it('does not turn a cleared field into 0', async () => {
    let calls = 0
    server.use(
      http.get('/provider/simulation/settings', () => HttpResponse.json(view)),
      http.put('/provider/simulation/settings', () => {
        calls++
        return HttpResponse.json(view)
      }),
    )
    const user = userEvent.setup()
    renderInApp(<SimulationPage />, { url: '/simulation' })
    const cents = await screen.findByLabelText('Decline amounts ending in cents')

    await user.clear(cents)
    await user.click(screen.getByRole('button', { name: 'Apply' }))

    expect(await screen.findByRole('alert')).toHaveTextContent('declineCents')
    expect(calls).toBe(0)
  })

  it('sends only the changed fields on top of the server state', async () => {
    let sent: Record<string, unknown> | undefined
    // The server has counted the pending failures down to 1 since the form was loaded.
    const counted = { ...view, settings: { ...view.settings, failNextRequests: 1 } }
    let current = { ...view, settings: { ...view.settings, failNextRequests: 3 } }
    server.use(
      http.get('/provider/simulation/settings', () => HttpResponse.json(current)),
      http.put('/provider/simulation/settings', async ({ request }) => {
        sent = (await request.json()) as Record<string, unknown>
        return HttpResponse.json({ ...current, settings: sent })
      }),
    )
    const user = userEvent.setup()
    renderInApp(<SimulationPage />, { url: '/simulation' })
    const latency = await screen.findByLabelText('Latency (ms)')
    await user.clear(latency)
    await user.type(latency, '250')
    current = counted
    await waitFor(() => expect(screen.getByLabelText('Provider counters')).toBeInTheDocument())
    // Let the 2 s poll pick up the counted-down value before applying.
    await new Promise((r) => setTimeout(r, 2200))

    await user.click(screen.getByRole('button', { name: 'Apply' }))

    await waitFor(() => expect(sent).toBeDefined())
    expect(sent).toMatchObject({ latencyMs: 250, failNextRequests: 1 })
  })

  it('reports an unreachable provider', async () => {
    server.use(http.get('/provider/simulation/settings', () => HttpResponse.error()))

    renderInApp(<SimulationPage />, { url: '/simulation' })

    expect(await screen.findByRole('alert')).toHaveTextContent('Provider unavailable')
  })
})
