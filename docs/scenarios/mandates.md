# Mandates: a registration whose answer may be lost, a revocation that must win

Phase 6b. Decision: [ADR 0015](../adr/0015-mandates.md).

## The problem

A mandate is the customer's permission for automatic debits. Registering one is a call to the provider, so it has every problem a payment submission has:

- the answer can be lost;
- the operator can double-click;
- the provider can be down.

Revoking has the opposite requirement. It must take effect **now**, even while the provider is unreachable.

## The design

| Piece | Why |
|---|---|
| `register-mandate` outbox message, written with the mandate | The provider is called after the commit, never inside the transaction. A crash after the commit still registers it. |
| `Idempotency-Key = mandate.id` on every attempt | A retry after a lost answer gets the same provider mandate back (`ProviderMandateTests`). |
| Filtered unique index on live mandates | Ten concurrent POSTs under different keys create exactly one (`ConcurrentMandateTests`). |
| Conditional `UPDATE … WHERE Status = 'Pending'` | See below. |
| Revoke under the obligation's `UPDLOCK`, `revoke-mandate` message in the same transaction | Effective immediately; the provider is told reliably; phase 6c's debits take the same lock. |

## The stale dispatcher

1. Dispatcher A claims `register-mandate`. The provider is slow, and A's lease expires.
2. Dispatcher B takes the message over, the provider answers, and the mandate becomes Active.
3. An operator revokes it: Revoked.
4. A's call finally returns "accepted".

If A loaded the mandate as an entity, set `Status = Active` and saved, EF would write `Active` over `Revoked`. That is a lost update, and the customer's revocation is silently undone.

Instead, the answer is applied as `UPDATE Mandates SET Status = 'Active' … WHERE Id = @id AND Status = 'Pending'`. A's update matches no row. The test `A_late_answer_never_reactivates_a_mandate_that_was_revoked_meanwhile` applies a late "accepted" after a revocation and checks that nothing changes.

## Interview answer (short)

> "Registering a mandate is a provider call, so it goes through the same outbox as payments: the mandate and the message commit together, and every attempt carries the mandate id as the idempotency key. The provider's answer is applied with a conditional update that only touches a pending mandate. A dispatcher that lost its lease can't resurrect a revoked mandate. Revocation is local and immediate under the obligation lock, which is the lock automatic debits will use. The provider is told through the outbox, and the UI shows whether it has confirmed."
