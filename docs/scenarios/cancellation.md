# Cancellation: from the keystroke to the SQL query

Phase 5a. Decision: [ADR 0011](../adr/0011-cancellation.md).

## The problem

The payments page gets a search box: a customer name fragment or a transaction number. Typing "lopez" naively sends five requests, and two things go wrong:

1. **Wasted work.** Four of the five requests are no longer wanted, yet each runs its SQL query to the end. On a table of a million payments (phase 5b) that is real load for results nobody reads.
2. **A race between responses.** The response for "lop" can arrive *after* the one for "lopez" and overwrite it. The screen then shows results for a search the user no longer has.

And one thing must *not* happen: a user who closes the tab while a payment is being created must not "cancel" a payment the provider is already charging.

## What we do

| Layer | Mechanism |
|---|---|
| Input | Local state; applied to the URL (`?q=`) only after a 300 ms pause, and the history entry is replaced, not added |
| TanStack Query | The search is part of the query key. A key that loses its observer (a newer search, unmount) has its request aborted through the `AbortSignal` passed to `fetch` |
| Race | Each key has its own cache entry, so an old response can only ever fill the old key's entry. The race is impossible by construction; no "ignore stale response" code is needed |
| ASP.NET Core | A client abort fires `HttpContext.RequestAborted`, which is the endpoint's `CancellationToken`. `ApplicationExceptionHandler` answers aborted requests with 499 and logs them at Debug, whatever the exception |
| EF Core → SqlClient | `ToListAsync(ct)`: SqlClient sends an attention signal, and SQL Server stops the query |
| Money | The request token counts only until commit. The commit, the provider call and storing the idempotent response use `CancellationToken.None` |

## Evidence

**API** (`tests/IntegrationTests/Payments/CancellationTests.cs`):

- **The token reaches EF.** A test interceptor (`CommandGate.HoldBefore`) stops the list's SQL command right before it runs and keeps it there until the command's own `CancellationToken` fires. The test aborts the HTTP request, and EF Core reports the command as cancelled. If the endpoint passes `CancellationToken.None`, the test fails instead of hanging: the test's `finally` releases the command.
- **A query running in SQL Server is stopped there.** Another session holds a schema lock on `Payments`, so the list query really starts and waits inside SQL Server. A row lock would not do: with `READ_COMMITTED_SNAPSHOT` readers don't wait for writers. When the client aborts, the request disappears from `sys.dm_exec_requests`.
- **What the review found.** SqlClient reports a query stopped mid-flight as a `SqlException` ("Operation cancelled by user"), not an `OperationCanceledException`. The framework's own aborted-request handling missed it, and it was logged as an unhandled error with a 500. The test failed on exactly that until `ApplicationExceptionHandler` learned to check `RequestAborted`.
- **After the commit, nothing is cancelled.** A payment creation is aborted exactly after its commit, at the dispatcher's claim of the outbox message. The server still submits it (`Processing`) and stores the idempotent response, and the retry gets exactly the stored 201 for the same payment. If the inline dispatch is given the request's token, the test fails. The same holds for a refund.
- **Before the commit, everything rolls back.** If the client aborts at the reservation, there is no payment, no key, no reservation and nothing at the provider, and a retry with the same key creates the payment.

**Web** (`PaymentSearch.test.tsx`, MSW records every request and whether it was aborted):

| Test | Shows |
|---|---|
| Typing "lopez" without a pause | Requests: initial + one for "lopez"; `?q=lopez` in the URL. With the debounce set to 0 the test fails |
| "car", pause, then "carter"; the server answers "car" only after "carter" is on screen | The "car" request is **aborted**, its late answer never appears, "carter" stays |
| Unmount while the list loads | The request is aborted |
| `/payments?q=maria&status=Succeeded` | The box shows "maria", and one request is sent with that search |
| Clearing the box | Back to all payments, from page 1 |

**Search** (`PaymentSearchTests`):
- the name fragment is case-insensitive;
- our payment id and the provider's id match exactly;
- `%`, `_` and `[` are taken literally (escaped for `LIKE`);
- search combines with the status filter;
- another partner sees nothing;
- more than 100 characters is a 400.

**Stats** (`PaymentStatsTests`): Collected is net of succeeded refunds, Pending counts what is in flight, Failed counts declined payments. The totals are computed by `GROUP BY` in SQL, not by loading rows.

## Interview version

> Search-as-you-type has two classic bugs: wasted queries and out-of-order responses overwriting newer ones. I debounce in the input, keep the applied search in the URL, and make it part of the TanStack Query key. That solves the race by construction, because an old response can only land in the old key's cache entry. And because the query function passes the AbortSignal to fetch, a request whose key is no longer observed is aborted.
>
> Then I follow the cancellation down. In ASP.NET Core the endpoint's CancellationToken is RequestAborted, I pass it into EF Core, and SqlClient cancels the query on SQL Server. I prove that with an interceptor that holds the SQL command until its token fires, and EF reports the command as cancelled.
>
> The important nuance is where *not* to cancel. Creating a payment honours the token only up to the commit. After that, the commit itself, the provider call and storing the idempotent response ignore it. A dropped connection doesn't mean the customer changed their mind, and the client's retry with the same key gets the payment that already exists.
