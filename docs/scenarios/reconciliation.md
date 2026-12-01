# Reconciliation: turning "Unknown" into the truth

Phase 4c. Decision: [ADR 0007](../adr/0007-reconciliation.md).

## The problem

Phases 4a and 4b deliberately refuse to guess. When the provider gives no definite answer, a payment becomes `Unknown` and keeps its reservation, because the customer may have been charged. Two other cases are uncertain in the same way:

- a payment can sit in `Processing` because its webhook was lost;
- a payment can sit in `Reserved` because its submission never happened.

Each of these holds part of the customer's balance hostage, and only the provider knows the truth. Something has to ask it.

## The job

A Hangfire recurring job runs every minute. Hangfire was chosen for cron scheduling, storage in its own `HangfireDb`, no concurrent runs across instances, and a dashboard with history. The job picks:

- `Unknown` payments older than 30 s (the outbox retries first);
- `Processing` payments older than 5 min;
- `Reserved` payments older than 5 min.

For each one it asks the provider `GET /payments?merchantReference={payment id}`.

| The provider says | What happens |
|---|---|
| Succeeded / Declined | Applied as `payment.succeeded` / `payment.declined` |
| Pending | Applied as `payment.processing` (an `Unknown` payment becomes `Processing`) |
| Nothing, and no submission pending, and quiet for 10 min | `Failed` with `not_found_at_provider`; reservation released |
| Nothing, but a submission is still pending (or it is too recent) | Left alone |
| Nothing, but the payment became `Processing` before we asked | Left alone; `NeedsAttention`, logged as critical |
| No answer | Left alone; asked again in a minute |

### One path for state changes

When the provider has an answer, it is not applied by new code. It becomes the provider event it corresponds to, **with the provider's own event id**, and goes through the same inbox handler as a webhook. Three consequences:

- **the state machine still decides**: a reconciled `processing` cannot move a finished payment back;
- **the webhook that arrives later is a duplicate**: same event id, already in the inbox, nothing applied twice;
- **one code path for money**: inbox, obligation lock, transitions.

### Why "not found" is not simply "failed"

If the provider has no record, it is tempting to fail the payment and release the reservation. But a submission may still be pending in the outbox, or a slow request may still be on its way. Releasing the reservation then would leave money charged against nothing. So "not found" counts only when:

- no outbox message for the payment is still open;
- the payment is `Unknown` or `Reserved`. If a `Processing` payment was accepted before we asked, "not found" is an anomaly for a human, not a failure. If it became `Processing` after we asked, the lookup simply came too early;
- the last submission attempt ended at least 10 minutes ago. This is measured from the outbox's last attempt, not only from the payment: retries don't change the payment's `UpdatedAt`.

The decision is taken in one transaction under the obligation's lock, and the outbox is read **before** the payment. The dispatcher does the mirror image: it moves the payment **before** it closes the message. A submission the provider is accepting at that very moment is therefore seen either as still open or as already `Processing`, never as "closed, still Unknown". The first version read the payment first, and the review caught the race.

This is the one exception to "one path": there is no provider event to replay, so `Failed` is set directly through `PaymentCompletion` (obligation lock, state machine). Anything that must happen when a payment completes (the ledger in phase 4d) therefore belongs in `PaymentCompletion`, which both paths share.

If the provider reports **several charges** for one payment, nothing is changed (`NeedsAttention`, logged as critical). Any automatic choice could release a reservation the provider holds money for.

**No starvation.** Every check is recorded with the time of the next one. The same inconclusive outcome repeated backs off (1 min, doubling up to 1 h), and a different outcome starts over. An unreachable provider is asked again every minute, so payments converge as soon as it is back. Candidates are taken never-checked first, then longest-waiting. A run stops starting checks after 35 s; one already started can take up to the provider's 20 s timeout, so a run fits its minute. If one overruns anyway, the lock skips the next run, which is harmless.

## Cleanup

A daily job:

- deletes **completed** idempotency keys past their 24 h. In-progress keys never expire, see [phase 3](idempotency.md);
- deletes outbox messages processed more than 7 days ago;
- deletes inbox rows older than 30 days. The inbox is the duplicate filter, so it must outlive any plausible redelivery;
- deletes reconciliation check rows of final payments.

## Evidence

`tests/IntegrationTests/Payments/ReconciliationTests.cs`. Thresholds are zero and the job is run explicitly, not by Hangfire:

| Scenario | Result |
|---|---|
| `Unknown`, provider says succeeded | `Succeeded`, balance settled. The later real webhook is a duplicate: one inbox row, no second settlement |
| `Unknown`, provider says declined | `Failed`, reservation released |
| `Unknown`, provider says pending | `Processing` |
| `Unknown`, provider never heard of it, nothing pending | `Failed` (`not_found_at_provider`), reservation released |
| Same, but an outbox submission is still open | Unchanged |
| `Processing`, webhook lost, provider says succeeded | `Succeeded` |
| `Processing`, provider "lost" it after accepting | Unchanged, `NeedsAttention` |
| Provider cannot be asked | Unchanged |
| Cleanup | Deleted: expired completed key, old processed message, old inbox row, check of a final payment. Kept: unexpired and in-progress keys, recent messages, recent inbox rows (still filtering duplicates), check of an open payment |

`tests/ConcurrencyTests/ConcurrentReconciliationTests.cs` pins the ordering. A test interceptor (`CommandGate`) stops one side right before a chosen SQL command, with no delays:

| Interleaving | Result |
|---|---|
| A retry is accepted between reconciliation's outbox read and payment read | `Processing`, reservation kept |
| Reconciliation runs between the dispatcher's status update and its closing of the message | `Processing`, reservation kept |
| Reconciliation and the real webhook (succeeded / declined) at the same moment, 5 rounds each | Outcome applied once: one inbox row, one settlement or release |

Swapping either pair of steps makes these tests fail a payment the provider accepted.

`tests/ProviderTests` checks the lookup against the real provider, and a manual run against the dev stack showed both recurring jobs registered in `HangfireDb` and `reconcile-payments` succeeding.

## Interview version

> A careful payment system ends up with payments it deliberately doesn't decide on: provider timeouts, lost webhooks, submissions that never went out. They hold the customer's money in reservation, and only the provider knows the truth, so a reconciliation job asks it.
>
> I run it every minute with Hangfire, in its own database. The one design choice I'd defend in an interview: the provider's answer isn't applied by new code. I turn it into the provider event it corresponds to, with the provider's own event id, and push it through the same inbox handler as a webhook. So the state machine still guards every transition, and when the real webhook finally shows up it's recognised as a duplicate.
>
> And I don't treat "the provider has never heard of it" as "failed" straight away: only when nothing is still trying to submit it and it has been quiet for a while. Otherwise you can release a reservation just before the charge lands.
