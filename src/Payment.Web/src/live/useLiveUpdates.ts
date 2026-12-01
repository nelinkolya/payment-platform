import { HubConnectionBuilder, LogLevel, type HubConnection } from '@microsoft/signalr'
import { useQueryClient, type QueryClient, type QueryFilters } from '@tanstack/react-query'
import { useEffect } from 'react'
import { useIdentityStore } from '../identity/identityStore'
import { obligationKeys } from '../features/obligations/api'
import { paymentKeys } from '../features/payments/api'
import { useLiveStore } from './liveStore'

export const HUB_PATH = '/hubs/notifications'

interface ChangedHint {
  kinds: string[]
}

/** Backoff for reconnecting and for retrying the first start: 1 s, 2 s, 4 s … capped at 30 s, never giving up. */
export function retryDelayMs(attempt: number): number {
  return Math.min(30_000, 1_000 * 2 ** Math.min(attempt, 5))
}

/**
 * Refetches what a hint says changed. Hints, not data (ADR 0018). A query whose first fetch is still in flight
 * is cancelled first: invalidating it would otherwise reuse that fetch, which may have read before the change,
 * and mark the old answer fresh. The long "Scroll" list is left alone: refetching it would replay every loaded
 * slice and move the reader (ADR 0012); it refreshes when reopened.
 */
export function applyHint(queryClient: QueryClient, partner: string, kinds: string[]) {
  const targets: QueryFilters[] = []
  if (kinds.includes('payments')) {
    targets.push({
      queryKey: paymentKeys.all(partner),
      predicate: (query) => query.queryKey[2] !== 'scroll',
    })
  }
  if (kinds.includes('obligations')) {
    targets.push({ queryKey: obligationKeys.all(partner) })
  }
  for (const filters of targets) {
    void queryClient.cancelQueries(filters).then(() => queryClient.invalidateQueries(filters))
  }
}

/** The real connection; a module-level function, so the effect below does not restart on every render. */
export function connectToHub(url: string): HubConnection {
  return new HubConnectionBuilder()
    .withUrl(url)
    .withAutomaticReconnect({
      nextRetryDelayInMilliseconds: (c) => retryDelayMs(c.previousRetryCount),
    })
    .configureLogging(LogLevel.Warning)
    .build()
}

/**
 * One SignalR connection per selected partner. It counts as live only once the server says `ready`, i.e. after
 * it joined the partner's group: a hint sent before that would never reach it. Live means no polling; on every
 * `ready` (first connect and each reconnect) everything is refetched, because hints sent meanwhile are lost.
 * Reconnecting never gives up, and a failed first start is retried with the same backoff, so a dashboard opened
 * while the API is down goes live once it is up.
 */
export function useLiveUpdates(createConnection: (url: string) => HubConnection = connectToHub) {
  const queryClient = useQueryClient()
  const partner = useIdentityStore((s) => s.identity?.partner)
  const setConnected = useLiveStore((s) => s.setConnected)

  useEffect(() => {
    if (!partner) return
    const connection = createConnection(`${HUB_PATH}?partner=${encodeURIComponent(partner)}`)
    // Every callback checks this: a disposed connection (partner switch, StrictMode's double mount) must not
    // touch the shared state of the one that replaced it.
    let stopped = false
    let retry: ReturnType<typeof setTimeout> | undefined

    connection.on('changed', (hint: ChangedHint) => {
      if (!stopped) applyHint(queryClient, partner, hint.kinds ?? [])
    })
    connection.on('ready', () => {
      if (stopped) return
      setConnected(true)
      applyHint(queryClient, partner, ['payments', 'obligations']) // whatever changed meanwhile
    })
    connection.onreconnecting(() => {
      if (!stopped) setConnected(false)
    })
    connection.onclose(() => {
      if (stopped) return
      setConnected(false)
      start(0) // the reconnect policy never gives up, but a close can still come (e.g. the server ended it)
    })

    function start(attempt: number) {
      if (stopped) return
      connection.start().catch(() => {
        if (stopped) return
        setConnected(false) // polling carries on meanwhile
        retry = setTimeout(() => start(attempt + 1), retryDelayMs(attempt))
      })
    }

    start(0)
    return () => {
      stopped = true
      clearTimeout(retry)
      setConnected(false)
      void connection.stop()
    }
  }, [partner, queryClient, setConnected, createConnection])
}
