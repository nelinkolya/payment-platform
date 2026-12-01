# Live updates: push hints after the commit, refetch after a reconnect

Phase 7b. Decision: [ADR 0018](../adr/0018-live-updates.md).

## The problem

Polling only refreshed what the page *knew* was in flight. A payment Bob had never seen, created by Alice or by the debit job, didn't appear until Bob reloaded. Pushing changes raises its own questions:

- **When to send?** Sending before the commit can announce something that then rolls back. Sending after the commit, as a plain call, can be lost if the process dies right after.
- **What to send?** Sending data invites the client cache to drift from the server: out-of-order events, a missed event.
- **What about a dropped connection?** Every event sent meanwhile is gone.

## The design

- **A hint, written with the change.** Every state change inserts a `Notifications` row, "partner 1: payments, obligations", in its own transaction. It's the transactional outbox from phase 4, carrying a hint instead of a provider call. A rolled-back change leaves no row.
- **A relay.** A hosted publisher reads unpublished rows every 250 ms (`UPDLOCK, READPAST`), sends `changed { kinds }` to the partner's SignalR group, and marks them.
- **The client refetches.** On a hint it invalidates the matching TanStack Query keys; active queries refetch from the server. Duplicates and order don't matter, and there is nothing to reconcile.
- **Reconnect = refetch everything.** Hints sent while disconnected are lost by design, so after `onreconnected` the client invalidates everything for the partner. While disconnected, the old polling comes back as a fallback (`pollUnlessLive`).
- **Not the long scroll list.** Refetching an infinite query replays every loaded slice and moves the reader. It refreshes when reopened.

## Proved by

- Integration tests with a real SignalR client over the TestServer cover four things: a hint after a payment, a hint after the provider's webhook, nothing for the other partner, and nothing after a refused (rolled-back) change.
- Playwright `live-updates.spec.ts` uses two browsers. Bob's filtered list has nothing in flight, so it doesn't poll, yet Alice's new payment appears. Then Bob goes offline, Alice pays, Bob comes back, and the payment appears after the reconnect.

## Interview answer (short)

> "I treat SignalR messages as hints, not data: 'partner 1's payments changed'. The client invalidates its TanStack Query keys and refetches, so the server stays the only source of truth, and duplicates or reordering are harmless. The hint is written in the same transaction as the change, which is the transactional outbox again. A relay publishes it after the commit, so nothing is announced that rolled back and nothing is lost if the process dies. On reconnect the client refetches everything, because hints sent while it was gone are lost by design. While disconnected, it falls back to polling."
