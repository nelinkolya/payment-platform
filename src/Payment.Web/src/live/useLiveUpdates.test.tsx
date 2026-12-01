import type { HubConnection } from '@microsoft/signalr'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { act, render } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { useIdentityStore } from '../identity/identityStore'
import { useLiveStore } from './liveStore'
import { useLiveUpdates } from './useLiveUpdates'

/** A stand-in for the SignalR connection that lets the test fire its events. */
function fakeConnection() {
  const handlers: Record<string, (arg?: unknown) => void> = {}
  const connection = {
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
    start: vi.fn(() => Promise.resolve()),
    stop: vi.fn(() => Promise.resolve()),
  }
  return { connection: connection as unknown as HubConnection, handlers, raw: connection }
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
      const matched = queryClient
        .getQueryCache()
        .findAll(filters)
        .map((q) => q.queryKey as unknown[])
      invalidated.push(...matched)
    })
  })

  afterEach(() => useLiveStore.setState({ connected: false }))

  it('connects for the partner, is live, and a hint refetches what changed except the scroll list', async () => {
    const fake = fakeConnection()
    const create = vi.fn(() => fake.connection)
    render(
      <QueryClientProvider client={queryClient}>
        <Live create={create} />
      </QueryClientProvider>,
    )
    await act(async () => {})

    expect(create).toHaveBeenCalledWith('/hubs/notifications?partner=acme')
    expect(useLiveStore.getState().connected).toBe(true)

    invalidated = []
    act(() => fake.handlers.changed?.({ kinds: ['payments'] }))

    expect(invalidated).toEqual([['payments', 'acme', 'list', {}]])
  })

  it('stops being live while reconnecting and refetches everything once back', async () => {
    const fake = fakeConnection()
    render(
      <QueryClientProvider client={queryClient}>
        <Live create={() => fake.connection} />
      </QueryClientProvider>,
    )
    await act(async () => {})

    act(() => fake.handlers.reconnecting?.())
    expect(useLiveStore.getState().connected).toBe(false)

    invalidated = []
    act(() => fake.handlers.reconnected?.())
    expect(useLiveStore.getState().connected).toBe(true)
    // Hints sent while disconnected are lost: refetch both kinds.
    expect(invalidated).toContainEqual(['payments', 'acme', 'list', {}])
    expect(invalidated).toContainEqual(['obligations', 'acme', 'detail', 1])
  })

  it('closes the connection when unmounted and is no longer live', async () => {
    const fake = fakeConnection()
    const { unmount } = render(
      <QueryClientProvider client={queryClient}>
        <Live create={() => fake.connection} />
      </QueryClientProvider>,
    )
    await act(async () => {})

    unmount()

    expect(fake.raw.stop).toHaveBeenCalled()
    expect(useLiveStore.getState().connected).toBe(false)
  })
})
