import type { HubConnection } from '@microsoft/signalr'
import { QueryClient, QueryClientProvider, useQuery } from '@tanstack/react-query'
import { act, render, waitFor } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { useIdentityStore } from '../identity/identityStore'
import { pollUnless, useLive, useLiveStore } from './liveStore'
import { retryDelayMs, useLiveUpdates } from './useLiveUpdates'

/** A stand-in for the SignalR connection that lets the test fire its events. */
function fakeConnection(startResults: ('ok' | 'fail')[] = ['ok']) {
  const handlers: Record<string, (arg?: unknown) => void> = {}
  let starts = 0
  const raw = {
    on: (name: string, handler: (arg?: unknown) => void) => {
      handlers[name] = handler
    },
    onreconnecting: (handler: () => void) => {
      handlers.reconnecting = handler
    },
    onreconnected: (handler: () => void) => {
      handlers.reconnected = handler
    },
    onclose: (handler: () => void) => {
      handlers.close = handler
    },
    start: vi.fn(() => {
      const result = startResults[Math.min(starts++, startResults.length - 1)]
      return result === 'ok' ? Promise.resolve() : Promise.reject(new Error('API down'))
    }),
    stop: vi.fn(() => Promise.resolve()),
  }
  return { connection: raw as unknown as HubConnection, handlers, raw }
}

function Live({ create }: { create: (url: string) => HubConnection }) {
  useLiveUpdates(create)
  return null
}

describe('live updates', () => {
  let queryClient: QueryClient
  let invalidated: unknown[][]

  beforeEach(() => {
    useIdentityStore.setState({ identity: { partner: 'acme', operator: 'alice' } })
    queryClient = new QueryClient()
    queryClient.setQueryData(['payments', 'acme', 'list', {}], { items: [] })
    queryClient.setQueryData(['payments', 'acme', 'scroll', {}], { pages: [] })
    queryClient.setQueryData(['obligations', 'acme', 'detail', 1], {})
    invalidated = []
    vi.spyOn(queryClient, 'invalidateQueries').mockImplementation(async (filters) => {
      invalidated.push(
        ...queryClient
          .getQueryCache()
          .findAll(filters)
          .map((q) => q.queryKey as unknown[]),
      )
    })
  })

  afterEach(() => {
    useLiveStore.setState({ connected: false })
    vi.useRealTimers()
  })

  function mount(create: (url: string) => HubConnection) {
    return render(
      <QueryClientProvider client={queryClient}>
        <Live create={create} />
      </QueryClientProvider>,
    )
  }

  it('is live only once the server says ready, and a hint then refetches all but the scroll list', async () => {
    const fake = fakeConnection()
    const create = vi.fn(() => fake.connection)
    mount(create)
    await act(async () => {})

    expect(create).toHaveBeenCalledWith('/hubs/notifications?partner=acme')
    expect(useLiveStore.getState().connected).toBe(false) // started, but not in its group yet

    act(() => fake.handlers.ready?.())
    expect(useLiveStore.getState().connected).toBe(true)
    await waitFor(() => expect(invalidated).toHaveLength(2)) // the catch-up after ready (all but scroll)

    invalidated = []
    act(() => fake.handlers.changed?.({ kinds: ['payments'] }))
    await waitFor(() => expect(invalidated).toEqual([['payments', 'acme', 'list', {}]]))
  })

  it('stops being live while reconnecting and catches up on the next ready', async () => {
    const fake = fakeConnection()
    mount(() => fake.connection)
    await act(async () => {})
    act(() => fake.handlers.ready?.())

    act(() => fake.handlers.reconnecting?.())
    expect(useLiveStore.getState().connected).toBe(false)

    invalidated = []
    act(() => fake.handlers.ready?.())
    expect(useLiveStore.getState().connected).toBe(true)
    await waitFor(() => {
      expect(invalidated).toContainEqual(['payments', 'acme', 'list', {}])
      expect(invalidated).toContainEqual(['obligations', 'acme', 'detail', 1])
    })
  })

  it('retries a failed first start with backoff until the API is up', async () => {
    vi.useFakeTimers()
    const fake = fakeConnection(['fail', 'fail', 'ok'])
    mount(() => fake.connection)
    await act(async () => {})
    expect(fake.raw.start).toHaveBeenCalledTimes(1)

    await act(async () => vi.advanceTimersByTime(retryDelayMs(0)))
    expect(fake.raw.start).toHaveBeenCalledTimes(2)
    await act(async () => vi.advanceTimersByTime(retryDelayMs(1)))
    expect(fake.raw.start).toHaveBeenCalledTimes(3)
  })

  it('a disposed connection no longer touches the shared state', async () => {
    const old = fakeConnection()
    const { unmount } = mount(() => old.connection)
    await act(async () => {})
    unmount()
    expect(old.raw.stop).toHaveBeenCalled()

    useLiveStore.setState({ connected: true }) // a newer connection is live
    act(() => old.handlers.close?.())
    act(() => old.handlers.reconnecting?.())

    expect(useLiveStore.getState().connected).toBe(true)
  })

  it('the backoff grows and is capped at 30 s', () => {
    expect([0, 1, 2, 3, 4, 5, 9].map(retryDelayMs)).toEqual([
      1000, 2000, 4000, 8000, 16000, 30000, 30000,
    ])
  })
})

/** A query that polls like the payments list does: only while not live. */
function Polling({ onFetch }: { onFetch: () => void }) {
  const live = useLive()
  useQuery({
    queryKey: ['polling-test'],
    queryFn: () => {
      onFetch()
      return Promise.resolve(1)
    },
    refetchInterval: () => pollUnless(live, 50),
  })
  return null
}

describe('polling while not live', () => {
  afterEach(() => useLiveStore.setState({ connected: false }))

  it('stops while live and comes back when the connection drops', async () => {
    let fetches = 0
    useLiveStore.setState({ connected: true })
    render(
      <QueryClientProvider client={new QueryClient()}>
        <Polling onFetch={() => fetches++} />
      </QueryClientProvider>,
    )
    await waitFor(() => expect(fetches).toBe(1))
    await new Promise((r) => setTimeout(r, 200))
    expect(fetches).toBe(1) // live: no polling

    act(() => useLiveStore.setState({ connected: false }))

    await waitFor(() => expect(fetches).toBeGreaterThan(2)) // polling again
  })
})
