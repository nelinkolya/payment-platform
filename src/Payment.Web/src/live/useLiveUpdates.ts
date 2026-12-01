import { HubConnectionBuilder, LogLevel, type HubConnection } from '@microsoft/signalr'
import { useQueryClient, type QueryClient } from '@tanstack/react-query'
import { useEffect } from 'react'
import { useIdentityStore } from '../identity/identityStore'
import { obligationKeys } from '../features/obligations/api'
import { paymentKeys } from '../features/payments/api'
import { useLiveStore } from './liveStore'

export const HUB_PATH = '/hubs/notifications'

interface ChangedHint {
  kinds: string[]
}

/**
 * Invalidates what a hint says changed. Hints, not data (ADR 0018): the active queries refetch. The long
 * "Scroll" list is left alone: refetching it would replay every loaded slice and move the reader (ADR 0012);
 * it refreshes when the operator reopens it.
 */
export function applyHint(queryClient: QueryClient, partner: string, kinds: string[]) {
  if (kinds.includes('payments')) {
    void queryClient.invalidateQueries({
      queryKey: paymentKeys.all(partner),
      predicate: (query) => query.queryKey[2] !== 'scroll',
    })
  }
  if (kinds.includes('obligations')) {
    void queryClient.invalidateQueries({ queryKey: obligationKeys.all(partner) })
  }
}

/**
 * One SignalR connection per selected partner, with automatic reconnect. While connected, change hints replace
 * polling; after a reconnect everything is refetched, because hints sent while disconnected are lost.
 */
/** The real connection; a module-level function, so the effect below does not restart on every render. */
export function connectToHub(url: string): HubConnection {
  return new HubConnectionBuilder()
    .withUrl(url)
    .withAutomaticReconnect()
    .configureLogging(LogLevel.Warning)
    .build()
}

export function useLiveUpdates(createConnection: (url: string) => HubConnection = connectToHub) {
  const queryClient = useQueryClient()
  const partner = useIdentityStore((s) => s.identity?.partner)
  const setConnected = useLiveStore((s) => s.setConnected)

  useEffect(() => {
    if (!partner) return
    const connection = createConnection(`${HUB_PATH}?partner=${encodeURIComponent(partner)}`)
    let stopped = false
    connection.on('changed', (hint: ChangedHint) =>
      applyHint(queryClient, partner, hint.kinds ?? []),
    )
    connection.onreconnecting(() => setConnected(false))
    connection.onreconnected(() => {
      setConnected(true)
      applyHint(queryClient, partner, ['payments', 'obligations']) // whatever changed meanwhile
    })
    connection.onclose(() => setConnected(false))
    connection
      .start()
      .then(() => {
        if (stopped) return
        setConnected(true)
        // Anything that changed between the first fetch and the connection.
        applyHint(queryClient, partner, ['payments', 'obligations'])
      })
      .catch(() => setConnected(false)) // polling carries on; a later mount tries again

    return () => {
      stopped = true
      setConnected(false)
      void connection.stop()
    }
  }, [partner, queryClient, setConnected, createConnection])
}
