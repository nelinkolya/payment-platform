# Refunds and one trace per payment

Phase 4e. Decisions: [ADR 0009](../adr/0009-refunds.md) (refunds), [ADR 0010](../adr/0010-trace-correlation.md) (correlation).

## The problem

A refund is the mirror image of a payment: a POST to the provider that moves money, this time back to the customer. Everything phases 2–4 found for payments applies again:

- an operator double-clicks;
- the response is lost after the provider accepted;
- the webhook comes twice, or never;
- the refund lands while another payment on the same obligation settles.

And the ledger must explain it: the debt goes back up, but the original settlement must stay untouched.

Scope, agreed with the maintainer: **full refunds only, at most one live refund per payment**.

## The design

| Piece | What it does |
|---|---|
| `Refund` entity | `Requested → Processing \| Unknown → Succeeded \| Failed`, the payment's state machine shape. The payment stays `Succeeded`. |
| `POST /api/payments/{id}/refund` | Same idempotency contract as creating a payment: key first, then the refund and its outbox message, one transaction. |
| Unique index `UX_Refunds_Payment_Active` | `(PaymentId) WHERE Status <> 'Failed'`: two refunds under different keys at the same moment, so one 201 and one 409 `refund_already_requested`. A failed refund doesn't block a new one. |
| Outbox `submit-refund` | The same dispatcher, lease, retries and give-up as payments; `Idempotency-Key = refund.id` at the provider. |
| Inbox `refund.succeeded` | The same handler as payment events; the event id is the key, so duplicates do nothing. |
| `RefundCompletion` | Obligation `UPDLOCK`, re-read the refund, domain `Complete`: `Outstanding += a`, `PaidOff → Active`, a `RefundCompensation` ledger entry. All in one transaction. |
| Refund reconciliation | Same Hangfire job, same rules as payments (ADR 0007), own backoff table. |

The ledger invariant becomes `Outstanding = Principal − Σ PaymentSettled + Σ RefundCompensation`, and `BalanceSnapshot` checks it in every concurrency test.

### The provider side

- **Endpoint.** `POST /payments/{id}/refund` takes an `Idempotency-Key`. It only refunds a `succeeded` payment, only for the full amount, and only once per payment (a unique index).
- **Processing.** It is asynchronous, and the webhook has a stable id: `{providerRefundId:N}:refund.succeeded`.
- **Answers.** The API's client reads them by the ADR 0005 rules:
  - **400** (wrong state, partial amount) is a definite refusal, so the refund becomes `Failed`;
  - **409** (already refunded under another key) is *no* definite answer: the refund becomes `Unknown`, and reconciliation looks it up by our refund id.

### A bug the tests found in the mock provider

Ten concurrent refund requests with **the same key** sometimes got a 409 "already refunded". The cause was the order of checks:
1. A late request looks up its key and finds nothing, because the winner hasn't committed yet.
2. It then checks "does this payment already have a refund?"
3. By then the winner has committed, so the answer is yes, and the late request returns 409 instead of replaying.

The fix: when the existing refund carries the same key, replay it. `ProviderRefundTests.Concurrent_refunds_with_one_key_create_one_refund` keeps it fixed. It's the phase 3 lesson again: every path that can see the winner's row must recognise it as "mine".

## Evidence

`tests/IntegrationTests/Payments/RefundTests.cs`:

| Scenario | Result |
|---|---|
| Refund of a payment that paid off the obligation; the provider's webhook | `Succeeded`; outstanding back to 1000; `PaidOff → Active`; ledger `PaymentSettled` + `RefundCompensation` (with the refund id); the payment shows its refund |
| The same refund event twice, and a different event id | One compensation |
| Refund of a payment still `Processing` | 409 `payment_not_refundable`; the same key works once the payment has succeeded (the refusal didn't consume it) |
| Same key again; another key while active | Replay of the same refund; 409 `refund_already_requested`; one submission at the provider |
| No key / no operator / another partner's payment | 400 / 401 / 404 |
| Provider refuses outright (400) | `Failed`, no money moved; a new refund may follow |
| Provider refuses a **retry** after an attempt with no answer | Still `Unknown`: the first attempt may have moved the money |
| Not found while a retry is still due | Unchanged |
| `Processing`, then the provider "loses" it | `NeedsAttention`, nothing changed |
| Provider gives no answer | `Unknown`, debt unchanged; reconciliation finds it succeeded and applies the provider's event; the late webhook is a duplicate |
| Provider never received it, nothing pending | Reconciliation: `Failed` (`not_found_at_provider`) |
| The scheduled job | Reconciles refunds after payments |

`tests/ConcurrencyTests/ConcurrentRefundTests.cs`, five rounds each:

| Race | Result |
|---|---|
| Ten refund requests, ten different keys | Exactly one 201, nine 409 `refund_already_requested`, one submission |
| Ten identical requests (one key) | One refund; every response carries its id |
| Refund webhook and refund reconciliation at once | One compensation, outstanding back to 1000 |
| Refund of one payment and settlement of another on the same obligation | Both apply: 1000 − 300 − 200 + 300 = 800 |

`tests/ConcurrencyTests/ConcurrentRefundReconciliationTests.cs` covers the "not found → Failed" path, which is the dangerous one. A refund failed while the provider is in fact returning the money would never reinstate the debt, because its late webhook is ignored as "already final". So, as for payments (`CommandGate`, no delays):

| Interleaving | Result |
|---|---|
| A retry is accepted between reconciliation's outbox read and refund read | `Processing`, debt unchanged |
| Reconciliation runs between the dispatcher's status update and its closing of the message | `NeedsAttention`, never `Failed` |
| Two `refund.succeeded` events with **different** ids at once (the inbox lets both through) | One compensation: the obligation lock and the re-read under it decide, five rounds |

Removing the "quiet" guard or the "first attempt only" refusal guard fails a test (checked by hand).

`tests/ProviderTests/ProviderRefundTests.cs` runs against the real mock provider through the API's real client: replay by key, 409 for a second key, ten concurrent identical refunds, and 400 for a pending payment or a partial amount.

UI: `RefundDialog.test.tsx` covers:
- which rows offer a refund;
- the key sent with the request;
- the same key on an automatic retry, on a manual Retry, and after closing and reopening;
- a new key for a new intent after a definite refusal;
- a kept key is dropped once the row shows a refund, so a later refund is a new intent and not a replay of the resolved one;
- the obligations are refreshed when a refund on the page turns `Succeeded`: the balance changes only then, not when the refund is requested.

Playwright (`refunds.spec.ts`) goes end to end: create a payment, refund it, and the provider's webhook shows `Refund Succeeded`.

## Correlation: one trace for one payment

A payment's story is spread over time and processes: the request, an outbox dispatch (maybe minutes later from a worker), the provider's background processing, its webhook, and maybe a reconciliation check an hour later in Hangfire.

The correlation id is the **W3C trace id**:
- the request's `traceparent` is stored with the outbox message;
- the dispatcher continues that trace, so the provider call carries it;
- the provider stores the trace and continues it when it sends the webhook, which arrives back in the same trace;
- each reconciliation check joins the payment's trace and links to its Hangfire run.

| Test | Shows |
|---|---|
| `TraceCorrelationTests` (in-process) | A client's `traceparent` → the dispatcher (run later, outside any request) calls the provider in that trace; the same for a refund; reconciliation's lookup runs in the payment's trace, with a link to the job run's trace |
| `ProviderTraceTests` (real provider, Kestrel) | Our client's call in a trace → the provider's webhook, sent later from its background worker, carries the same trace id |

Each test fails if the continuation is removed (checked by hand).

## Interview version

> Refunds looked like a small feature, but they're a second money-moving POST, so every failure mode we'd already solved for payments came back. I deliberately made them use the same machinery: the same idempotency contract on our API, the same outbox dispatcher, the same inbox for the webhook, the same reconciliation rules. "At most one live refund per payment" is a filtered unique index, not a check, so two operators clicking at once get one 201 and one 409. In the ledger, a refund is a compensating entry. The settlement row is never edited.
>
> The concurrency test against the mock provider found a real bug: a late duplicate request saw the winner's refund through a different check and answered "already refunded" instead of replaying. That's the same lesson as idempotency keys: any path that can see the winner's row has to recognise it as yours.
>
> For correlation I didn't invent a header. The trace id is the correlation id. The trick is that work outside the request has to continue the trace on purpose: I store the traceparent with the outbox message and with the provider's payment, and start child activities from it later. So one trace shows the request, the worker's provider call, the provider's processing, its webhook and our inbox. Reconciliation checks join that trace and link to the Hangfire run that did them.
