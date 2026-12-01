# Payment schedule: splitting money, moving dates, early repayment

Phase 6a. Decision: [ADR 0014](../adr/0014-payment-schedule.md).

## The problem

An obligation is repaid in monthly instalments, and that sounds like a loop over months. It hides four small traps:

- **Cents.** $1000 / 3 is not representable. Round each part and the parts no longer add up to the debt.
- **Month ends.** Add one month to 31 January and you get 28 February. Add one month to *that* and you get 28 March, not 31 March: the schedule drifts.
- **Banks are closed.** A due date on a Saturday or on Juneteenth can't be charged. Move it earlier or later?
- **Early repayment.** The customer pays $600 today. The schedule still says 4 × $250 and would collect $1000 for a $400 debt.

And there is a concurrency trap: the schedule is changed by two different actors, an operator editing it and a payment webhook trimming it.

## The design

| Piece | What it does |
|---|---|
| Split | Each part is rounded **down** to the cent, the last part takes the remainder: 333.33 + 333.33 + 333.34. The sum is always exact (spec §2). |
| Nominal dates | `first.AddMonths(n)`, always counted from the first date, so 31 Jan → 28 Feb → 31 Mar. |
| Due dates | "Following" rule: the nominal date, or the next working day. A charge is never taken before the agreed date. |
| `BankHolidays` | Federal Reserve holidays as data (a table seeded by a migration), not a formula. Sunday holidays are observed on Monday; Saturday holidays stay on Saturday (the Fed is open on the Friday). A year with no rows is refused, not guessed. |
| Invariant | Planned instalments ≤ outstanding. Less is allowed: a cancelled instalment stays owed, shown as `unscheduledAmount`. |
| Early repayment | When a payment **succeeds**, `PaymentCompletion` trims the schedule from the latest instalment backwards: 4 × 250 after a 600 payment becomes 250, 150, removed, removed. The term gets shorter; the near amounts stay as agreed. |
| One per obligation | A unique index on `ObligationId`, plus the usual idempotency contract on the POST. |

## The race, and how the test pins it down

Planned 750 of 1000 (instalment 4 cancelled). A 300 payment is in flight. An operator raises instalment 3 from 250 to 500. That makes 1000 planned, which is fine while 1000 is owed. At the same moment the payment's webhook says "succeeded".

Without a lock, each side works on what it read:

1. The edit reads: outstanding 1000, planned 750. The check passes.
2. The webhook reads planned 750 and outstanding 700, trims instalment 3 to 200, and commits.
3. The edit writes instalment 3 = 500 and commits.

Result: 1000 planned against 700 owed. The schedule would collect $300 that isn't owed.

The fix is the same as for balances (ADR 0004): every schedule write takes `UPDLOCK` on the obligation row **before** reading the schedule, in the same order as payment completion. Now the webhook waits for the edit and then trims the *edited* schedule, 1000 → 700. Or the edit comes second and is refused with 409 `schedule_exceeds_outstanding`.

`ConcurrentScheduleTests` makes this deterministic, with no sleeps:

- `CommandGate` holds the edit's request right before its `UPDATE [ScheduledInstalments]`, after it has read everything.
- The webhook is sent and the test waits until it either finishes (the bug) or shows up in `sys.dm_exec_requests` as blocked (the fix). Then the edit is released.
- With the lock removed the test fails with `Expected: 700, Actual: 1000`. A version that only started both requests together passed even without the lock: the race window was too small to hit.

## What is deliberately left naive

Two operators open the same instalment. Alice saves 300, then Bob saves 200 from a form that still shows 250. Bob wins and Alice's change is gone silently. The lock doesn't help here: the overwrite happens between *reading the form* and *sending it*, across two HTTP requests, not inside one transaction.

That is phase 7: `rowversion` on the instalment, `ETag` / `If-Match`, 412 on a stale version, and a conflict UI.

## Interview answer (short)

> "The schedule splits the outstanding amount, rounding each part down to the cent and giving the remainder to the last one, so the sum is exact. Dates are counted from the first date to avoid month-end drift, then moved to the next Fed working day, from a holiday table. I never guess an unknown year. The invariant is 'planned ≤ owed'. An early repayment trims from the end inside the same transaction that settles the payment. Both the operator's edit and the settlement lock the obligation row first, so they serialize. I proved that with a test that stops the edit mid-flight and fails when the lock is removed. Lost edits between two operators are a separate problem, a stale form rather than a race inside a transaction. That needs optimistic concurrency with If-Match, which is the next phase."
