# Provider failures: retry without paying twice

Phase 4a. Decision: [ADR 0005](../adr/0005-provider-resilience.md). Provider contract: [mock-provider.md](../api-contracts/mock-provider.md).

## The problem

Our API calls the payment provider over HTTP. That call can fail in ways that mean very different things:

| What happened | What the money did | What the API sees |
|---|---|---|
| Provider overloaded (429) or briefly down (502/503) | Nothing moved | An error status, sometimes with `Retry-After` |
| Request hung before the provider did anything | Nothing moved | A timeout |
| Provider charged the customer, then the response was lost | **Moved** | The same timeout |
| Provider rejected the request (400) | Nothing moved | A definite answer |

The second and third rows look identical to the caller. Before this phase every failure made the payment `Unknown`: safe, but every short blip needed later cleanup. A naive "just retry" fixes the blips but turns row three into a double charge.

## Reproducing it

The mock provider now has runtime chaos controls (`PUT /simulation/settings`, also as a page in the dashboard):

- fail the next N requests with 400/429/500/502/503, optionally with `Retry-After`, or fail randomly at a rate;
- time out the next N requests, either **before processing** (nothing stored) or **after the charge** (payment stored, then the request hangs);
- add latency, and change the processing delay and the decline rule.

Deterministic counters ("the next N requests") come before the random rate, so tests can script exact scenarios.

## The fix

**1. Idempotency on the provider side.** Every attempt to submit one payment carries `Idempotency-Key: <our payment id>`. The provider stores the key with a unique index and answers a repeat with the payment it already has: `202 Accepted`, `Idempotent-Replayed: true`. Concurrent repeats are resolved by the index (2601 → read the winner), the same pattern as our own API in [phase 3](idempotency.md).

**2. A resilience pipeline on the API's provider client.** From the outside in:

```
total timeout (20 s)
  └ retry: 3×, exponential from 200 ms + jitter, honours Retry-After; network errors, timeouts, 408, 429, 5xx
      └ circuit breaker: opens at ≥50% failures over ≥10 attempts in 30 s, for 15 s
          └ attempt timeout (3 s)
```

A definite refusal (other 4xx) is returned at once and never retried. But a refusal is only definite if it is the whole story of the call:

- a 409 means the key is already in use, so a payment exists;
- a 4xx that follows an ambiguous attempt (timeout, 5xx, network error) does not undo what that attempt may have charged.

Both are treated as unknown, and so are exhausted retries, an open circuit and a hit total timeout: the payment becomes `Unknown`, never `Failed`.

`Retry-After` is honoured but capped at the maximum backoff delay (5 s). Polly's `MaxDelay` does not apply to it, so the header is read by our own delay generator.

## Evidence

`tests/ProviderTests` run the API's real provider client (the same `AddInfrastructure` registration, pipeline included) against the real mock provider, in-process on Kestrel, with its own SQL Server database.

| Scenario | Provider requests | Charges | API outcome |
|---|---|---|---|
| Two 503s, then OK | 3 | 1 | Accepted |
| 429 with `Retry-After: 1` | 2 | 1 | Accepted, after ≥ 1 s |
| **Timeout after the charge** | 2 (the second is a replay) | **1** | Accepted, same provider id |
| Timeout before processing | 2 | 1 | Accepted |
| 400 | **1** (not retried) | 0 | Rejected |
| 502 forever | 4 (1 + 3 retries) | 0 | Unknown |
| 503 forever, breaker with 4 attempts minimum | 4 across two calls, **0** for the third | 0 | Unknown; the third fails fast without calling |
| `Retry-After: 3600` | 2 | 1 | Accepted, after the capped delay (seconds, not an hour) |
| Charge, hang, then 400 on the retry | 2 | **1** | **Unknown**, not Rejected: the charge from the first attempt exists |

The bold row is the point of the phase. The first attempt charged the customer and timed out. The retry sent the same key, the provider replayed the existing payment, and the customer paid once. The same retry without the key would have created a second charge.

The E2E test `provider-failures.spec.ts` drives the same thing through the dashboard. It sets "fail next 2 requests with 503" on the simulation page, creates a payment, and checks the payment ends up `Succeeded` and the provider counters show `failed 2`.

## Lessons from building it

- **Test timeouts on real sockets.** The first version of the timeout tests used the in-memory `TestServer`, and both failed. TestServer reports a request cancelled by the attempt timeout as an `HttpRequestException` ("client aborted") *after* the token is cancelled, and the standard retry predicate deliberately does not retry that. Over real sockets the same timeout becomes a `TimeoutRejectedException` and is retried. A test that passed on TestServer would have checked behaviour that does not exist in production, so `ProviderHost` runs the provider on Kestrel on a loopback port.
- **A retried request needs a body that can be sent twice.** The request content is buffered (`StringContent`), not a streaming `JsonContent`.
- **Mocks share your assumptions.** The provider serializes enums in camelCase (`afterCharge`). The simulation page and its Vitest mock both assumed `AfterCharge`, so the unit test passed while the real page could not save. The Playwright test against the real provider caught it.

## Interview version

> A timeout from a payment provider is ambiguous: maybe nothing happened, maybe the customer was charged and only the response was lost. Retrying blindly risks a double charge; never retrying turns every network blip into manual work.
>
> I made retries safe first: every attempt for one payment carries the same idempotency key, and the provider returns the existing payment for a repeated key. Only then did I add a Polly pipeline: an attempt timeout, retry with exponential backoff and jitter that honours Retry-After, a circuit breaker, and an overall timeout. Business refusals like 400 aren't retried. When everything fails the payment goes to Unknown, not Failed, because we genuinely don't know.
>
> I tested it against the real mock provider with scripted failures. The key test makes the provider charge and then hang: the client times out, retries, gets the same payment back, and the provider shows exactly one charge. One trap along the way: in-memory TestServer reports timeouts differently from real sockets, so those tests run on Kestrel.
