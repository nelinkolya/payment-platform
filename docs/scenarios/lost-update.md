# Lost update on the obligation balance

Phase 2. Decision: [ADR 0004](../adr/0004-obligation-balance-concurrency.md). Rules: [spec §3](../spec.md#3-баланс-obligation-adr-0002).

## The problem

An obligation has `Outstanding` and `Reserved`; a new payment may only reserve up to `Available = Outstanding − Reserved`. With $1000 outstanding and any number of simultaneous $300 payments, exactly three must be accepted.

Phase 1 implemented this the obvious way:

```csharp
var obligation = await db.Obligations.SingleAsync(o => o.Id == id);   // read
obligation.Reserve(amount);                                             // check + modify in memory
db.Payments.Add(payment);
await db.SaveChangesAsync();                                            // UPDATE ... SET ReservedAmount = @new
```

Every request reads `Reserved = 0`, decides it fits, and writes `Reserved = 300`. The writes overwrite each other: the database ends with `Reserved = 300` and ten payments.

## Reproduction

`tests/ConcurrencyTests/ConcurrentPaymentTests.cs` sends ten `POST /api/payments` of $300 against a fresh $1000 obligation. All requests are parked on one gate and released together (`Concurrently.RunAsync`), with no `Task.Delay`. The gate guarantees they start together, not exactly where they interleave, so each test runs five rounds: the broken code fails in practice on the first one, the fixed code must pass all of them. After each round the test compares the balance with the payment rows (`BalanceSnapshot`).

On the phase 1 code, the first round already failed:

```
Round 0: 201×10; Outstanding = 1000.00, Reserved = 300.00, PaymentCount = 10, InFlightSum = 3000.00
```

$3000 of payments were accepted against a $1000 debt, and the balance only "remembers" $300 of them. The same class of bug showed up in four more scenarios:

| Scenario | Phase 1 result |
|---|---|
| 10 × $300 against $1000 | 10 accepted, `Reserved` = 300 |
| 5 webhooks for different payments of one obligation | `Outstanding` = 900 instead of 500: four settlements lost |
| 10 duplicate webhooks for one payment | some answered 409 `reservation_mismatch` |
| Webhook for payment A + new payment B at the same time | `Reserved` = 500 instead of 200 |
| Two payments of the full amount | both accepted |

## Investigation

`tests/ConcurrencyTests/Investigation` runs the same race against twelve approaches. Each approach gets its own database (production schema, adjusted settings) and does exactly what one API request does: reserve and insert the payment row, in its own connection. Ten concurrent reservations of $300 against $1000, 20 rounds, after a warm-up round.

```
dotnet test --project tests/ConcurrencyTests -- --explicit only
```

Results. SQL Server 2022 running under x86 emulation on an Apple Silicon Mac, reached over the LAN, so absolute times are inflated. Compare the rows with each other, not with production numbers.

| Approach | Lost update rounds | Wrong accept count rounds | Rounds with failed requests | Accepted / round (avg / max) | Gave up (conflict / deadlock / 3960 / CHECK) | Retries | p50 / p95 ms |
|---|---|---|---|---|---|---|---|
| Naive · READ COMMITTED (locking) | 20/20 | 20/20 | 0/20 | 10.0 / 10 | 0 / 0 / 0 / 0 | 0 | 13 / 21 |
| Naive · READ COMMITTED SNAPSHOT | 20/20 | 20/20 | 0/20 | 10.0 / 10 | 0 / 0 / 0 / 0 | 0 | 12 / 19 |
| Naive · RCSI + CHECK constraint | 20/20 | 20/20 | 0/20 | 10.0 / 10 | 0 / 0 / 0 / **0** | 0 | 13 / 18 |
| Naive · SNAPSHOT isolation | 0/20 | 20/20 | 20/20 | 1.3 / 2 | 0 / 0 / 175 / 0 | 0 | 9 / 17 |
| Naive · SERIALIZABLE | 0/20 | 20/20 | 20/20 | 1.2 / 2 | 0 / 176 / 0 / 0 | 0 | 716 / 1146 |
| Naive · SERIALIZABLE + retry on 1205 (up to 10) | 0/20 | 0/20 | 2/20 | 3.0 / 3 | 0 / 2 / 0 / 0 | 1043 | **5806 / 9305** |
| Optimistic `rowversion` | 0/20 | 20/20 | 20/20 | 1.2 / 2 | 177 / 0 / 0 / 0 | 0 | 6 / 8 |
| Optimistic `rowversion` + re-read and retry | 0/20 | 0/20 | 0/20 | 3.0 / 3 | 0 / 0 / 0 / 0 | 453 | 18 / 21 |
| **Atomic conditional `UPDATE`** | 0/20 | 0/20 | 0/20 | 3.0 / 3 | 0 / 0 / 0 / 0 | 0 | **8 / 11** |
| Pessimistic `SELECT … WITH (UPDLOCK)` | 0/20 | 0/20 | 0/20 | 3.0 / 3 | 0 / 0 / 0 / 0 | 0 | 10 / 14 |
| `SemaphoreSlim`, one API instance | 0/20 | 0/20 | 0/20 | 3.0 / 3 | 0 / 0 / 0 / 0 | 0 | 14 / 22 |
| `SemaphoreSlim`, two API instances | 20/20 | 20/20 | 0/20 | 6.0 / 6 | 0 / 0 / 0 / 0 | 0 | 11 / 17 |

The investigation was run three times; the correctness columns were identical every time and latencies moved by a few milliseconds.

There are three different ways to be wrong, and they need separate columns:

- **Lost update.** The stored balance no longer matches the payments. Money is accepted that the balance does not account for. This is a data-integrity failure.
- **Wrong accept count.** The data is consistent, but legitimate payments were refused: fewer than three were accepted although $1000 was available. This is an availability failure: the customer gets an error for nothing.
- **Failed requests.** A request ended neither accepted nor correctly refused (a conflict, deadlock or update-conflict error that was not resolved). To a client this is a 409 or 500 it did not deserve.

### What each row teaches

**Isolation level alone does not fix read → modify → write.**
- Under locking READ COMMITTED, the shared lock taken by the `SELECT` is released as soon as the row is read, long before the `UPDATE`.
- Under RCSI the read takes no lock at all.
- Either way, all ten requests read the same `Reserved = 0`.

**A CHECK constraint cannot see a lost update.** `0 ≤ Reserved ≤ Outstanding` is satisfied by every individual write (`Reserved = 300`). The constraint validates the row's final value, not whether that value accounts for the other transactions. Zero CHECK violations, ten payments accepted. It stays in the schema as a last line of defence against bugs that produce impossible values, not as concurrency control.

**SNAPSHOT and SERIALIZABLE detect the conflict but do not resolve it.**
- SNAPSHOT fails the second writer with error 3960 (update conflict).
- SERIALIZABLE keeps the shared lock taken by the read until the end of the transaction (a key lock here, since the row exists). Two transactions that both read and then try to convert it to an exclusive lock deadlock (1205), and one is killed.

Both are safe: no lost update. Both are unusable without a retry loop, because the losers are refused although money is available. With up to ten retries, SERIALIZABLE keeps the data consistent but is very slow, and still not fully reliable: over a thousand retries in 200 requests, a p50 of almost 6 s, and in 2 of 20 rounds a request exhausted its retries and would have failed. The latency comes from the retries piling up and from deadlock detection: the lock monitor checks every 5 s, more often when it keeps finding deadlocks, so a blocked transaction can wait seconds before it is chosen as a victim.

**Optimistic concurrency (`rowversion`) is the same story, but cheap.**
- EF adds `WHERE RowVersion = @original` to the `UPDATE` and throws `DbUpdateConcurrencyException` when no row matches.
- Without a retry, 9 of 10 requests fail on every contended round.
- With "re-read and try again", it is correct, at the cost of about 450 retries in 200 requests. This is the right tool when conflicts are rare, for example two operators editing the same schedule (phase 6). It is the wrong tool for a hot counter that many requests change at once.

**Atomic conditional `UPDATE` and `UPDLOCK` are both correct with no retries.**

```sql
UPDATE dbo.Obligations
SET ReservedAmount = ReservedAmount + @amount
WHERE Id = @id AND PartnerId = @partner AND Status = 'Active'
  AND OutstandingAmount - ReservedAmount >= @amount;   -- 1 row = reserved, 0 rows = refused
```

- **Atomic `UPDATE`.** The check and the write are one statement, so there is no window between them. The statement takes the row's update lock, re-evaluates the predicate on the latest committed row, and the next request waits for the lock and then sees the new `Reserved`. That is why it stays correct under RCSI: an `UPDATE` never works on a snapshot.
- **`UPDLOCK`.** It turns the read into a locking read. Concurrent requests queue on the row, and each one reads the value committed by the previous one, even under RCSI.

In this setup both hold the row lock for three round trips (lock-taking statement, insert, commit), so their timings are close. The atomic `UPDATE` also needs no read of the obligation at all, and it cannot be broken by someone forgetting the lock hint.

**`SemaphoreSlim` is correct only inside one process.** With two API instances, each instance's semaphore admits its own three payments, and the database ends up with six. A process-local lock cannot protect state shared by processes. Moving the critical section into the database makes the solution independent of how many API instances run.

## Decision

[ADR 0004](../adr/0004-obligation-balance-concurrency.md):

- **Reservation** (`POST /api/payments`, the contended path): the atomic conditional `UPDATE` above, plus the payment `INSERT`, in one transaction. When it matches no row, the domain method `Obligation.Reserve` is run on a fresh read to produce the precise error: 404, `obligation_not_active` or `insufficient_available_amount`.
- **Completion** (webhook, provider rejection): lock the obligation with `UPDLOCK`, read the payment after the lock is held, let `CustomerPayment.Complete` apply the result, save. This path has more state (payment status, `PaidOff`, ignoring duplicates), so it keeps the domain logic, and contention per obligation is low.
- **Both paths lock the obligation row first**, so they cannot deadlock each other.
- **RCSI stays on.** Readers (lists, dashboards) never block writers, and the two write paths above never rely on a snapshot read.
- **CHECK constraints stay** as a safety net.

## Protection

`tests/ConcurrencyTests/ConcurrentPaymentTests.cs` runs in the PR pipeline. Each test runs five rounds on fresh obligations and asserts the balance against the payment rows:

- 10 × $300 against $1000 → exactly 3 × 201, 7 × 409, `Reserved = 900`.
- 5 concurrent webhooks for different payments → `Outstanding = 500`, `Reserved = 0`.
- 10 concurrent duplicate webhooks → settled once, all 204.
- Webhook and new payment on the same obligation → neither overwrites the other.
- Two concurrent full-amount payments → one accepted, obligation paid off.

All five failed on the phase 1 code and pass now. Three more were added after review:

- 10 concurrent `PaymentCompletion` calls for one payment → exactly one reports that it applied the result. Identical balances alone could hide a double application.
- A provider rejection racing a webhook for another payment of the same obligation → both applied.
- A caller that already tracked the payment and obligation (stale) → completion still acts on the locked, fresh rows. Without `ChangeTracker.Clear()` in `PaymentCompletion` this applied a payment twice.

An integration test also checks that an amount above `decimal(18,2)` is reserved: the SQL parameter is typed as `decimal(19,2)`; untyped, it failed with 500.

## Interview version

> We had a classic lost update: the balance was read, checked in memory and written back, so ten concurrent $300 payments against a $1000 debt were all accepted. I reproduced it with an integration test that releases ten real HTTP requests at once against a real SQL Server, and asserted the balance against the payment rows rather than just counting responses.
>
> Then I measured twelve fixes on the same race. Isolation levels and a CHECK constraint alone don't help: READ COMMITTED releases the read lock immediately, and CHECK validates each write, not the sum. SNAPSHOT, SERIALIZABLE and rowversion detect the conflict but turn it into errors, so they need retries. SERIALIZABLE with retries took seconds per request and still let some requests fail. A SemaphoreSlim works in one process and fails as soon as there are two.
>
> I chose a conditional atomic UPDATE for the reservation: check and write in one statement, no retries, the fastest correct option. For webhook completion I lock the row with UPDLOCK so the domain logic stays in one place. Both paths take the obligation lock first, so they can't deadlock each other. The race is now a regression test in CI.
