# The lost edit: two operators, one instalment

Phase 7a. Decision: [ADR 0017](../adr/0017-optimistic-concurrency.md).

## The problem

Alice and Bob open instalment 2 (250.00) at the same time. Alice saves 200, Bob saves 150 a second later. In phase 6 Bob's save succeeded and Alice's change was gone. Nobody was told.

Locking doesn't help. Each save runs in its own transaction, which takes the obligation's `UPDLOCK`, so the two saves never interleave. But the race isn't inside a transaction. It runs from the moment Bob *read* the form to the moment he *saved* it, across two HTTP requests. The same happens without a second operator: a webhook trims the instalment, or the scheduled debit starts collecting it, while the dialog is open.

## Reproduced

`ConcurrentEditTests` starts both saves together from the same version. With the version check removed, both get 200 (`Expected: 1, Actual: 2`). The row holds whichever write came last.

## The fix

- `rowversion` on the instalment. SQL Server bumps it on every write, from an operator, the debit job or a payment completion.
- Clients send it back as `If-Match`.
- Under the obligation lock the server compares it with the current version: a mismatch is **412** `version_mismatch`, a missing header is **428**.
- EF also uses it as a concurrency token in the `UPDATE`.

412 and 409 mean different things: "you are looking at an old version" versus "this is not allowed on the current one".

## The UI

The dialog keeps the version it was opened with. On 412 it shows who changed the instalment and what it is now, and offers "Discard my changes" or "Save mine anyway". The second sends the version the operator has now seen, so the overwrite is a decision, not an accident. Playwright `schedule-conflict.spec.ts` plays it with two browser contexts (alice and bob).

## Interview answer (short)

> "A database lock protects a transaction, but a lost edit happens between two requests: read the form, save the form. So the client has to say which version its change is based on. I use SQL Server's rowversion as the ETag. Updates require If-Match, and the server compares it under the row's lock. A stale version is a 412, not an overwrite. The UI then shows who changed it and lets the user discard or overwrite knowingly. A 412 means 'you're stale'; a 409 means 'the business rule says no'. And this is optimistic concurrency on the server, not optimistic UI. We never show a result before the server confirms it."
