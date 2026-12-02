# Scheduled debits: a job that must never take money twice or after "no"

Phase 6c. Decision: [ADR 0016](../adr/0016-scheduled-debits.md).

## The problem

A daily job debits every instalment that is due, under the customer's mandate. Four things race with it:

- **The customer revokes the mandate** at the moment the job runs.
- **The job runs twice**: a restart after a crash, or two instances.
- **The customer pays by hand** on the due date.
- **The debit is declined.**

And one design bug from phase 6a has to go first. A payment wasn't linked to an instalment, so a manual payment on the due date trimmed the *end* of the schedule. January stayed Planned, and the job would have debited January again.

## The design

| Race | Answer |
|---|---|
| Revocation vs debit | Both lock the obligation row (`UPDLOCK`) first. The debit re-reads the mandate under the lock, so the revocation either committed before (no debit) or waits for the debit's commit. The provider also refuses a debit under a revoked mandate (`mandate_revoked`) as a second line. |
| Job twice | The instalment is the debit's stable key: a filtered unique index allows one non-failed payment per instalment. The second run finds the instalment `Charging`, or loses on the index. |
| Manual payment on the due date | The payment's success covers due instalments first (earliest → `Paid`), and only the rest trims from the end. The job then finds nothing due. If both happen at the same moment, both may go through, but the reservations never exceed what is owed. |
| Declined debit | The instalment becomes `Missed` (still owed) and is not retried by the job. An operator reschedules it; the failed payment no longer counts in the index, so the next debit is allowed. |

## The test that pins the revocation race

`ConcurrentDebitTests.A_debit_waits_for_a_revocation_in_progress_and_then_takes_nothing`:

1. The revocation request is held by `CommandGate` right before `UPDATE [Mandates]`. It has already read the mandate under the obligation lock.
2. The debit starts. The test waits until the debit is blocked (`sys.dm_exec_requests`) or has finished.
3. The revocation is released.

With the lock the debit answers `NoActiveMandate` and nothing is reserved. If the debit reads the obligation without `UPDLOCK`, the test fails with `Expected: NoActiveMandate, Actual: Charged`: the customer was debited after withdrawing permission.

## Interview answer (short)

> "The debit job uses the same machinery as any payment. That means the reservation, the outbox, and an idempotency key at the provider. Two things are specific to it. First, it takes the obligation lock that mandate revocation takes, and re-checks the mandate under that lock, so a revocation can't interleave. The provider refuses debits on revoked mandates too. Second, the instalment is the stable key: a filtered unique index allows one live payment per instalment, so rerunning the job after a crash is safe. Payments are applied to the schedule when they settle. A debit pays its instalment. A manual payment covers what is due before trimming from the end, so we never charge a month the customer already paid."
