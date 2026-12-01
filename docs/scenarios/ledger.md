# Ledger: one money movement, one immutable record

Phase 4d. Decision: [ADR 0008](../adr/0008-immutable-ledger.md).

## The problem

Until now the debt was a single number, `Obligation.OutstandingAmount`, overwritten on every successful payment. It says *what* the debt is, never *why*. If a bug ever writes a wrong value, nothing is left to reconstruct the truth from.

Phase 4 also gave a payment several ways to become final: the webhook, its redeliveries, reconciliation through the inbox, reconciliation's "the provider has no record", and an outright provider rejection. They can run at the same time, and the service can die halfway through any of them. Every completion must still be recorded exactly once.

The scenario the plan asks for: **the provider charged the customer, and the service crashed before saving the result.** After recovery there must be one charge and one financial record.

## The design

- **`LedgerEntry`** is an append-only row: obligation, payment, type, a positive amount, currency, time. Today there is one type, `PaymentSettled`; refunds add a compensating type in phase 4e.
- **The domain creates it together with the balance change.** `CustomerPayment.Complete` settles the obligation and returns the ledger entry for it in the same result. The obligation's balance methods are `internal` to the domain, so application code cannot move the debt any other way.
- **One place finalises payments: `PaymentCompletion`.** It takes the obligation lock, re-reads the payment under it, applies the domain and saves the status, balance and ledger entry in **one `SaveChanges`, one transaction**. When the caller already has a transaction (the inbox handler), the entry joins it together with the inbox row. This is why phase 4c put the "not found" path through `PaymentCompletion` too: every path gets the ledger for free.

### Exactly once, in three layers

| Layer | Stops |
|---|---|
| Inbox (event id is the key) | the same provider event applied twice |
| State machine (`CanMoveTo`) | a final payment completed again by a different event or path |
| Unique index `(PaymentId, Type)` | a second entry even if both layers above failed (e.g. a raw `INSERT`) |

### Immutable in the database, not only in code

An `INSTEAD OF UPDATE, DELETE` trigger throws error 51000 for any `UPDATE` or `DELETE`, from the code or typed by hand. A mistake is corrected with a new, compensating entry, never an edit. A `CHECK` keeps amounts positive.

A trigger has limits worth knowing. `TRUNCATE`, `DISABLE TRIGGER` and DDL bypass it, and those are stopped by permissions: the application's login should not have `ALTER` on the table. This learning project runs as `sa`, so that part is documented, not enforced.

One EF Core detail: SQL Server refuses a bare `INSERT … OUTPUT` on a table that has triggers. Declaring the trigger in the model (`HasTrigger`) makes EF read the new id with `scope_identity()` (or `OUTPUT INTO` for batches) instead. And every foreign key from the ledger must stay non-cascading: SQL Server refuses `INSTEAD OF` triggers on a table with cascading keys.

### Existing data

The migration that creates the table first backfills one `PaymentSettled` per payment that had already succeeded, then creates the trigger. Without that, a database that went through phases 1–4c would break the invariant on day one, and nothing would ever repair it: those payments are final. `LedgerMigrationTests` migrates to phase 4c, settles payments, migrates to the end and checks the invariant.

### The invariant

`Outstanding = Principal − Σ PaymentSettled`, and there is one `PaymentSettled` per `Succeeded` payment. `BalanceSnapshot.IsConsistent` in the test infrastructure now checks it, so **every existing concurrency test** asserts the ledger as well: ten concurrent completions of one payment, concurrent webhooks for one obligation, and so on.

## The crash scenario

How do you test "the service died before saving the result" without killing a process? A test interceptor, `CommandGate`, does it:
- `CrashBefore` makes the chosen SQL command throw instead of running;
- `CrashAtCommit` makes the commit itself throw, after every write of the transaction has run.

The open transaction rolls back, which is exactly what SQL Server does when the connection of a killed process drops. When a crash is tied to one `DbContext`, that context stays dead: every later command on it throws too. So the "dead process" cannot run its error handler's writes, such as scheduling a retry or releasing its claim. Killing the real process is phase 8.

`tests/IntegrationTests/Payments/CrashRecoveryTests.cs`:

| Scenario | After the crash | After recovery |
|---|---|---|
| Payment charged by the provider; the success webhook crashes on the ledger insert, or at the commit. Recovery: the provider redelivers the webhook | 500 to the provider. Still `Processing`; outstanding 1000, reserved 300; no ledger entry; **no inbox row** (it rolled back too, so the redelivery is not mistaken for a duplicate) | `Succeeded`; outstanding 700; one ledger entry; one inbox row; one submission at the provider |
| Same crashes. Recovery: reconciliation asks the provider | same | same, and the provider's own late webhook is a duplicate |
| An outbox retry is accepted by the provider, and the process dies before saving `Processing`. The success webhook arrives; the dead process's lease runs out; another dispatcher takes the message | `Unknown`; message **still claimed** under the dead lease, attempt not counted | `Succeeded`, one ledger entry; the message closes **without a second submission** (the dispatcher sees a final payment) |

The commit crash also guards the design itself: if the ledger entry were ever saved in a transaction of its own, before or after the balance, it would survive the crash and the test would fail.

`tests/IntegrationTests/Payments/LedgerTests.cs`:

| Scenario | Result |
|---|---|
| A succeeded and a declined payment | One `PaymentSettled` for the succeeded one; nothing for the declined one |
| The same success reported again: duplicate webhook, a new event id, reconciliation | Still one entry, outstanding reduced once |
| `UPDATE` / `DELETE` on an entry | SQL error 51000 from the trigger; the entry is unchanged |
| A raw second `INSERT` for the same payment | Unique violation (2601/2627) |

## Interview version

> Our balance was one number that got overwritten, so if it was ever wrong we had nothing to rebuild it from. I added an append-only ledger: every time the debt moves, one immutable row records it.
>
> Two design choices matter. First, the row is created by the domain in the same call that changes the balance, and saved in the same transaction. There's no window where the balance moved and the record didn't. Second, there's exactly one place that finalises a payment, and webhooks, reconciliation and provider rejections all go through it. So "exactly once" isn't something each path has to remember.
>
> Exactly once is layered: the inbox deduplicates events, the state machine refuses to finish a final payment, and a unique index on payment plus entry type is the backstop. Immutability is enforced by the database with a trigger, not just by the absence of an update method. Corrections are compensating entries.
>
> Then the scenario everyone asks about: the provider charged the card and we crashed before saving. I simulate the crash by failing the SQL command that would have saved the result, so the transaction rolls back like it would on a dead connection. Because the inbox row rolls back too, the provider's redelivery isn't treated as a duplicate, or reconciliation picks it up. Either way you end up with one charge and one ledger row.
