# Outbox and inbox: nothing lost, nothing applied twice

Phase 4b. Decision: [ADR 0006](../adr/0006-outbox-inbox.md).

## Two gaps left after phase 4a

**Outgoing: the crash after the commit.** Creating a payment is one transaction (idempotency key, reservation, payment). The provider was called right after the commit, inside the request. If the process died between the commit and the call, the payment stayed `Reserved` forever. Nothing would ever submit it, and nothing even knew it needed submitting. The client's idempotent retry only got `202 in progress`.

**Incoming: at-least-once events.** Providers deliver webhooks at least once. The same event can arrive several times, and events can arrive out of order. Our handler had no record of which events it had already consumed, and no explicit rule for a stale event such as `processing` arriving after `succeeded`.

## Outbox

The submission becomes data. A `submit-payment` row is written to `OutboxMessages` **in the same transaction** as the payment. If the payment exists, the instruction to submit it exists too.

```
POST /api/payments
  BEGIN
    insert idempotency key → reserve amount → insert payment → insert outbox message
  COMMIT                          ← from here the submission is guaranteed
  claim own message, submit       ← inline: the usual path, the client sees Processing at once
  (crash here?)                   → the OutboxWorker picks it up within a second or two
```

- **Claiming.** One message at a time, oldest first: `UPDATE … SET LockedUntil = now + lease, ClaimToken = @new` with `UPDLOCK, READPAST`. A row someone else is claiming is skipped, not waited for, so several workers or several API instances split the work. A dispatcher that dies mid-work leaves a lease that expires, and the message is taken over. Every later update of the message requires the claim token, so a dispatcher that was too slow and lost its lease cannot clear the new owner's lease or overwrite its attempt count.
- **Inline goes first.** With inline dispatch on, a new message becomes due for the worker only after a 10 s grace period, so the worker does not race the request that is about to submit it.
- **Retries.** If the provider gives no definite answer, the payment becomes `Unknown` at once (honest: it may have been charged). The message is retried with exponential backoff and the same `Idempotency-Key`. A later success moves the payment `Unknown → Processing`. After 10 attempts the message is closed as "gave up" and the payment stays `Unknown` for reconciliation (phase 4c). Any unexpected processing error also counts as an attempt, so a poison message cannot spin forever.
- **A refusal after an ambiguous attempt is not a refusal.** If an earlier outbox attempt left the payment `Unknown`, a later 400 does not make it `Failed`: the earlier attempt may have charged, and failing the payment would release a reservation the provider is holding money for. It stays `Unknown` and the attempts continue until reconciliation. This is the same rule as inside one call (phase 4a), applied across outbox attempts.
- **Why redelivering to the provider is safe.** The provider is idempotent by key (phase 4a). Inline dispatch plus a takeover after an expired lease can submit the same payment twice; it is still charged once.

## Inbox and the state machine

Every provider event carries a stable `eventId`: a redelivery has the same id. The webhook handler does three things in one transaction:

1. insert `InboxMessage(eventId)`, where the event id is the primary key;
2. apply the event, if the state machine allows it;
3. record the outcome (`applied`, `ignored: Succeeded → Processing`, …).

A duplicate delivery hits the primary key (2601/2627) and changes nothing. Concurrent duplicates wait on the key until the first transaction ends, then do the same.

Allowed transitions (`PaymentStatusExtensions.CanMoveTo`):

```
Reserved ─┬─► Processing ─┬─► Succeeded
          │       ▲       └─► Failed
          └─► Unknown ─┘ ──► Succeeded / Failed
                (and Reserved ─► Succeeded / Failed)
```

Every status change is a conditional update "only from an allowed status". So:

- a late `processing` after the outcome is refused;
- a second, contradicting outcome is refused;
- a move from `Processing` back to `Unknown` is refused.

The event is still consumed, and the inbox records why it was ignored, which is useful when investigating.

Every consumed event gets 204, whether it was applied, a duplicate, or ignored: the provider must stop redelivering it. Only "payment not found" (404) and a malformed event (400) are not recorded, so a retry can still succeed later.

## Evidence

| Scenario | Test | Result |
|---|---|---|
| Crash after commit: the request never calls the provider | `OutboxTests` (inline dispatch off) | Worker submits it; one provider submission; `Processing` |
| Provider down, then back | `OutboxTests` | `Unknown` at once, resubmitted with the same key, `Processing` |
| Provider down for good | `OutboxTests` (3 attempts) | Message closed "gave up" after 3 attempts; payment stays `Unknown` |
| Dispatcher died holding the message | `OutboxTests` (lease set from the app clock) | Not claimable while leased, claimable after expiry; the old owner's updates match nothing |
| Ambiguous attempt, then the provider refuses (400) | `OutboxTests` | Stays `Unknown` (not `Failed`), reservation kept |
| 5 dispatchers, 20 due messages | `ConcurrentOutboxTests` | 20 claimed, none twice |
| Same event delivered twice | `ProviderEventTests` | Applied once; one inbox row |
| `processing` after `succeeded` | `ProviderEventTests` | Stays `Succeeded`; inbox: `ignored: Succeeded → Processing` |
| `declined` after `succeeded` | `ProviderEventTests` | Stays `Succeeded`, balance unchanged |
| 10 identical events at once | `ConcurrentPaymentTests` | Settled once |
| Real provider sends every event 3× and the outcome first | Playwright `webhook-chaos.spec.ts` | `Succeeded`, and still `Succeeded` after the late events |

## Interview version

> Two classic gaps in a payment flow are the dual write and at-least-once delivery.
>
> For the outgoing side I used a transactional outbox: the instruction "submit this payment" is a row written in the same transaction as the payment itself, so if the payment exists, the submission is guaranteed. The request still dispatches its own message right after the commit, so the client usually sees Processing at once. A background worker sweeps whatever was missed: a crash after the commit, a provider outage (retried with backoff and the same idempotency key, so no double charge), or a dispatcher that died holding a lease. Claiming uses UPDLOCK with READPAST, so several workers never take the same message.
>
> For the incoming side, every provider event has a stable id that goes into an inbox table as a primary key in the same transaction that applies it, so a duplicate does nothing. On top of that, an explicit state machine makes every status change conditional, so a late "processing" after "succeeded" is refused. I tested both with integration tests and with a Playwright run where the real mock provider sends every event three times and in the wrong order.

## Resolved: the "rare" NullReferenceException when a test host stopped

Under a full parallel test run, stopping a test host sometimes threw a `NullReferenceException` from `WebApplicationFactory.DisposeAsync`. It happened about 2 times in 10 runs, and never when a class ran alone. The suspect was `OutboxWorker`, the first background service, but it was innocent.

The cause was in the test harness:

- `WebApplicationFactory` records every client it creates in a plain `List<HttpClient>` and disposes them when the host stops.
- Concurrency tests create a client per request from many threads at once, through `ClientFor` inside `Concurrently.RunAsync`.
- Racing `Add`s lose entries and leave `null` holes in that list. Stopping the host then dereferences a hole.

It got more frequent in phase 6, as more helpers created clients inside concurrent lambdas.

`TestHostTests` is a stress regression for it: 50 rounds of 64 clients created at once. Without the fix the factory records about 2,750 of 3,200 clients in every run, and stopping it throws the NRE. The fix is in the factories themselves: `PaymentApiFactory` and `ProviderHost` hide `CreateClient` behind a lock, so no caller can bypass it.
