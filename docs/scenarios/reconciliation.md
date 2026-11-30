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
| No answer | Left alone; next run tries again |

### One path for state changes

The provider's answer is not applied by new code. It becomes the provider event it corresponds to, **with the provider's own event id**, and goes through the same inbox handler as a webhook. Three consequences:

- **the state machine still decides**: a reconciled `processing` cannot move a finished payment back;
- **the webhook that arrives later is a duplicate**: same event id, already in the inbox, nothing applied twice;
- **one code path for money**: inbox, obligation lock, transitions.

### Why "not found" is not simply "failed"

If the provider has no record, it is tempting to fail the payment and release the reservation. But a submission may still be pending in the outbox, or a slow request may still be on its way. Releasing the reservation then would leave money charged against nothing. So "not found" counts only when:

- no outbox message for the payment is still open;
- the payment is `Unknown` or `Reserved`. A `Processing` payment was accepted once, so "not found" there is an anomaly to look at, not a failure;
- the last submission attempt ended at least 10 minutes ago. This is measured from the outbox's last attempt, not only from the payment: retries don't change the payment's `UpdatedAt`.

The decision is taken in one transaction under the obligation's lock, and the outbox is read **before** the payment. A submission the provider is accepting at that very moment is therefore seen either as still open or as already `Processing`, never as "closed, still Unknown". The first version read the payment first, and the review caught the race.

If the provider reports **several charges** for one payment, nothing is changed (`NeedsAttention`, logged as critical). Any automatic choice could release a reservation the provider holds money for.

**No starvation.** Every check is recorded with a backoff for the next one (1 min, doubling up to 1 h). Candidates are taken never-checked first, then longest-waiting. A run stops starting checks after 40 s, so it never overlaps the next one.

## Cleanup

A daily job:

- deletes **completed** idempotency keys past their 24 h. In-progress keys never expire, see [phase 3](idempotency.md);
- deletes outbox messages processed more than 7 days ago;
- deletes inbox rows older than 30 days. The inbox is the duplicate filter, so it must outlive any plausible redelivery.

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
| Provider cannot be asked | Unchanged |
| Cleanup | Expired completed key and old processed message deleted; in-progress key and recent message kept |

`tests/ProviderTests` checks the lookup against the real provider, and a manual run against the dev stack showed both recurring jobs registered in `HangfireDb` and `reconcile-payments` succeeding.

## Interview version

> A careful payment system ends up with payments it deliberately doesn't decide on: provider timeouts, lost webhooks, submissions that never went out. They hold the customer's money in reservation, and only the provider knows the truth, so a reconciliation job asks it.
>
> I run it every minute with Hangfire, in its own database. The one design choice I'd defend in an interview: the provider's answer isn't applied by new code. I turn it into the provider event it corresponds to, with the provider's own event id, and push it through the same inbox handler as a webhook. So the state machine still guards every transition, and when the real webhook finally shows up it's recognised as a duplicate.
>
> And I don't treat "the provider has never heard of it" as "failed" straight away: only when nothing is still trying to submit it and it has been quiet for a while. Otherwise you can release a reservation just before the charge lands.
