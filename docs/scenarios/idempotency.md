# Idempotent payment creation

Phase 3. Contract: [docs/api-contracts/idempotency.md](../api-contracts/idempotency.md).

## The problem

A client sends `POST /api/payments` and the connection drops before the answer arrives. The payment may or may not exist. The client has two bad options:

- give up, and the customer's payment may be silently lost;
- retry, and the customer may pay twice.

The same thing happens when a load balancer retries a slow request, a user double-clicks, or a mobile app resends after waking up. Before this phase, every retry created another payment and reserved the amount again.

## The idea

The client generates a key once per intent ("pay $300 on LN-1001 from this form") and sends it with every attempt. The server remembers the key with the request's fingerprint and its outcome:

- first attempt: create the payment, store the response;
- repeat with the same content: answer with the stored response, create nothing;
- repeat with different content: 409, because that is a client bug, not a retry;
- repeat while the first attempt is still running: 202 with a link to the payment.

The key is scoped to `(partner, operation)`, case-sensitive, and kept for 24 hours. Validation errors and business refusals don't consume the key, so a later retry is judged fresh.

## Why "check, then insert" is not enough

The intuitive implementation:

```csharp
if (!await db.IdempotencyRecords.AnyAsync(r => r.Key == key))   // nobody has it…
{
    db.IdempotencyRecords.Add(new IdempotencyRecord(key, …));    // …so I take it
    await db.SaveChangesAsync();
}
```

Two requests with the same key run this at the same moment. Both ask "does it exist?", both hear "no", and both insert. `tests/ConcurrencyTests/Investigation/CheckThenInsertInvestigation.cs` measures it: 20 rounds of ten identical requests released together, against SQL Server 2022 running under emulation on a LAN host. Compare the rows with each other, not the absolute times.

| Strategy | Rounds with duplicate rows | Rows per round (avg / max) | Inserted / saw existing / lost and replayed | Unhandled duplicate-key errors | Deadlocks | p50 / p95 ms |
|---|---|---|---|---|---|---|
| `AnyAsync`, then `Insert` · no unique index | **20/20** | **10.0 / 10** | 200 / 0 / 0 | 0 | 0 | 20 / 50 |
| `AnyAsync`, then `Insert` · unique index | 0/20 | 1.0 / 1 | 20 / 4 / 0 | **176** | 0 | 24 / 28 |
| `AnyAsync`, then `Insert` · SERIALIZABLE, no index | 0/20 | 1.0 / 1 | 20 / 25 / 0 | 0 | **155** | 115 / **3760** |
| **Insert first · unique index · on 2601 read the winner** | 0/20 | 1.0 / 1 | 20 / 0 / **180** | 0 | 0 | 23 / 29 |

Every variant runs in a transaction and keeps it open 10 ms after registering the key, standing in for the rest of the production transaction (reserve the amount, insert the payment). Without that, the variants would differ by transaction shape rather than by strategy; an earlier, uneven run made "insert first" look faster than it is.

### What each row says

**No index: the check is decoration.** All 10 requests inserted the "unique" key, in every round. The existence check only helps a request that arrives *after* another one has committed. Under READ COMMITTED SNAPSHOT the check doesn't even see an uncommitted insert. Under locking READ COMMITTED there is no row yet to lock. Nothing makes the second request wait.

**With a unique index the data is safe, but the code still behaves as if the check worked.** The database rejects the second insert with error 2601. The code never expected it, so 176 of 200 requests would have answered the client with a 500. That turns "same request, same answer" into "same request, random server error".

**SERIALIZABLE makes the check hold, at a high price.** The `AnyAsync` takes shared range locks over what it scanned. Without an index on the key that is the whole table, with one it would be the key's range. Those locks block the other inserts. But every transaction holds its shared range lock and then wants to insert into the same range, so they deadlock: 155 deadlock victims out of 200 requests, and a p95 of 3.8 s.

**Insert first and let the unique index decide.** The insert *is* the check, and it is atomic. Exactly one request inserts. The others block on the key until the winner's transaction ends, then get 2601 and treat it as "someone else owns this key": they read the winner's record and replay it. Nobody failed and nobody deadlocked, at the same latency as the broken variants. The waiting is inherent: a duplicate cannot be answered before the first request's outcome is known.

## The production flow

`src/Payment.Application/Payments/CreatePayment.cs`:

1. Validate the key and the request. Invalid requests never touch the key.
2. **Fast path.** If a live record for `(partner, operation, key)` exists, replay it: 409 on a fingerprint mismatch, the stored response if completed, 202 if still in progress. This only saves work; correctness does not depend on it.
3. **One transaction:**
   1. insert the key record (`InProgress`, pointing at the new payment id);
   2. reserve the amount with the atomic conditional `UPDATE` (ADR 0004);
   3. insert the payment.

   If the reservation is refused, the whole transaction rolls back, key included: a refusal does not consume the key. If the key insert hits 2601/2627, roll back and go to step 2: the winner's record is now committed.
4. Call the provider, outside any transaction. The provider gets `merchantReference = payment.id`, the same for every retry.
5. Store the response (status 201, the exact JSON body, `Location`) on the key record and mark it `Completed`.

**Order matters inside the transaction: the key comes first.** If the reservation came first, the loser of a race would wait on the obligation row, not on the key. After the winner committed, it would see the winner's reservation, find no available amount, and answer 409 "insufficient amount" to what is really a retry of a successful request.

`Identical_requests_for_the_whole_available_amount_replay_instead_of_refusing` covers exactly this. It was checked against a deliberately reordered implementation, and it fails there.

The stored body is the response as it was first sent, a snapshot, not the payment's current state. A replay after the webhook still says `Processing`, and `GET /api/payments/{id}` gives the current state. This keeps "same request, same response" literally true. Both the API and the stored responses serialize with the same `JsonDefaults`, so a replay is byte-for-byte identical.

### Details that matter

- **Case sensitivity.** SQL Server's default collation is case-insensitive, so `abc` and `ABC` would collide on the unique index. The key column uses `Latin1_General_100_BIN2`. A test sends both and expects two payments.
- **Fingerprint.** SHA-256 of `obligationId|amount|currency`, with the amount normalized to two decimals, so `300` and `300.00` are the same request.
- **Expiry.** A completed record expires 24 hours after completion; it is deleted on the next use and the key starts over. A cleanup job for keys that are never reused comes with Hangfire in phase 4.
- **Crash between commit and response.** The record stays `InProgress` and **never expires**: repeats get 202 with the payment's current state, however late they come. If it expired, a retry the next day would create a second payment. Driving a stuck `Reserved` payment to completion is reconciliation, phase 4.
- **The commit is not cancellable by the client.** A commit cancelled mid-way can still succeed on the server; the provider would then never be called while the key keeps answering 202.
- **A repeat with different content gets 409 even if that content is invalid.** The key is already taken; the validation error would hide the real client bug.

## The client side

`src/Payment.Web/src/features/payments/CreatePaymentDialog.tsx`:

- **The key is created once per opening of the form**, as lazy `useState(() => crypto.randomUUID())`, and not per submit: a retry must carry the same key.
- **Unknown is not the same as failed.** A network failure, a 5xx (the server may have committed before failing, and a gateway may answer 502/504 for a request that went through), 408 and 429 all leave the outcome unknown. TanStack Query retries them once automatically, with the same key. That retry is safe only because the request is idempotent. Other 4xx answers are definite refusals and are not retried.
- **After an unknown outcome the form is frozen** and offers only "Retry". Changing the amount and resubmitting under the same key would be a different request (409). Under a new key it might create a second payment.
- **Closing the dialog does not lose the key.** The unresolved request, key included, is lifted to the page. The page shows a warning, and "Resume payment" reopens the frozen form with the same key. While a request is in flight the dialog cannot be closed at all. (Reloading the page still loses it; the list then shows whether the payment exists.)

## Protection

- `tests/IntegrationTests/Payments/IdempotencyTests.cs` checks each contract rule: missing or malformed key, replay, snapshot body, 409 on a different payload, equal amounts, partner scope, case sensitivity, 202 while in progress, refusals not consuming the key, expiry.
- `tests/ConcurrencyTests/ConcurrentIdempotencyTests.cs` (PR pipeline), each test in five rounds:
  - ten identical concurrent requests → one payment and exactly one non-replayed response;
  - identical requests for the whole available amount → no 409;
  - different payloads under one key → one payment and nine 409s.
- Vitest:
  - the same key across automatic and manual retries;
  - a 5xx treated as unknown, a 409 not retried;
  - closing and reopening keeps the unresolved request and its key;
  - a new key per opening.
- After review, two more integration tests: an `InProgress` record past its retention still answers 202, and invalid content under a used key gets 409.

## Interview version

> Payments must be safe to retry, because a timeout doesn't tell the client whether the payment happened. I made POST /payments idempotent with a client-generated key, scoped to the partner and fingerprinted by the request content: the same key and content replay the stored response, different content gets 409, and an in-flight duplicate gets 202 with the payment's location.
>
> The interesting part is uniqueness. "Check if the key exists, then insert" looks right and fails under concurrency. I measured it: without a unique index, ten simultaneous requests inserted the key ten times. With the index but the same code, the duplicates became 500 errors. Under SERIALIZABLE they became deadlocks. What works is inserting first and letting the unique index decide, treating the duplicate-key error as "someone else won, read their record". It costs no more latency than the broken versions.
>
> The key record, the reservation and the payment are one transaction, with the key inserted first, so a duplicate waits on the key rather than on the balance and replays instead of seeing "insufficient funds". On the frontend the key lives for one opening of the form, network failures are retried with the same key, and after an unknown outcome the form only allows an identical retry.
