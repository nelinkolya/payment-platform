# AGENTS.md

Instructions for AI coding agents (Claude Code, OpenAI Codex) working in this repository.

## What this is

A learning project: payment and debt-repayment management with a mock payment provider. The goal is to reproduce real failure modes (races, lost updates, duplicate requests, lost provider responses), compare fixes, and protect each fix with a regression test. Runs locally only; no deployment.

- Plan and phases: `docs/plan.md` — check which phase is current before adding scope.
- Business rules: `docs/spec.md` — the source of truth. If code and spec disagree, raise it; do not silently pick one.
- Decisions: `docs/adr/`. Scenario write-ups: `docs/scenarios/`. API contracts: `docs/api-contracts/`.

## Layout

```text
src/Payment.Domain          entities, value objects (Money), invariants — no dependencies
src/Payment.Application     use cases + Persistence/ (EF Core, PaymentsDbContext, migrations) + Provider/ (typed client); ADR 0013
src/Payment.Api             ASP.NET Core host, composition root (port 5080)
src/Payment.ServiceDefaults OpenTelemetry, health checks, ProblemDetails shared by all services
src/MockPaymentProvider     separate service with its own database (port 5090)
src/Payment.Web             React + TypeScript + Vite + TanStack Query (port 5180, proxies /api and /health)
tests/UnitTests             xUnit v3, no I/O
tests/IntegrationTests      xUnit v3 + Testcontainers.MsSql (real SQL Server, never EF InMemory)
tests/ConcurrencyTests      concurrent HTTP races on real SQL Server (PR pipeline) + Investigation/ (explicit, slow)
tests/TestInfrastructure    shared fixtures: SQL Server container, API host, fake provider, Concurrently.RunAsync
tests/ProviderTests         the API's real provider client vs the real mock provider on Kestrel (separate: both apps define Program)
tests/EndToEndTests         Playwright; starts Api, MockPaymentProvider and the web app itself
tools/Payment.LargeDataset  seeds/measures a separate …Large database (1M payments) for list performance (phase 5b)
```

## Commands

```bash
docker compose up -d                                  # SQL Server :14330 (PaymentDb, ProviderDb, HangfireDb) + Aspire Dashboard :18888
dotnet build                                          # warnings are errors
dotnet test --project tests/UnitTests
dotnet test --project tests/IntegrationTests          # needs Docker (DOCKER_HOST is honoured)
dotnet test --project tests/ConcurrencyTests          # regression races; add `-- --explicit only` for the 12-approach investigation
dotnet run --project src/Payment.Api                  # applies migrations on start (Development)
dotnet run --project src/MockPaymentProvider          # port 5090; amounts ending in .13 are declined
dotnet ef migrations add <Name> --project src/Payment.Application --startup-project src/Payment.Api --output-dir Persistence/Migrations
cd tests/EndToEndTests && npx playwright test       # needs the database (docker compose) running
dotnet csharpier format .                             # C# formatting; CI runs `csharpier check`
cd src/Payment.Web && npm run dev | npm run test:run | npm run lint | npm run typecheck | npm run format
```

Tests use Microsoft.Testing.Platform (set in `global.json`): pass the project with `--project`, filters as `-- --filter-method "*Name*"`.

## Rules

- **.NET:** `net11.0`, nullable enabled, warnings are errors, central package management (`Directory.Packages.props` — add versions there, never in a `.csproj`). Only nuget.org (`nuget.config`).
- **Structure (ADR 0013):** no interface with a single implementation; interfaces only at real boundaries (`IPaymentProviderClient`, `ICurrentIdentity`). Use cases use `PaymentsDbContext` directly. Idempotent POSTs go through `IdempotencyStore`; reconciling a new kind of provider record derives from `ProviderReconciliation<TCheck>`; outbox message types are handled in `OutboxDispatcher`.
- **Money:** always `Payment.Domain.Money` / `decimal(19,2)`. Never round an incoming amount; reject more than two decimal places (ADR 0003).
- **Balance:** `Outstanding`, `Reserved`, `Available = Outstanding − Reserved` with the transitions in spec §3. A timeout is `Unknown`, never `Failed`.
- **Balance concurrency (ADR 0004):** never load an obligation and save a changed balance without a lock. Reserve through `ObligationBalances.TryReserveAsync` (atomic conditional UPDATE); complete payments through `PaymentCompletion` (UPDLOCK on the obligation, then the domain). Any new balance-changing path gets a test in `tests/ConcurrencyTests`.
- **Transactions:** reserve + create payment (+ outbox) in one local transaction; never hold a transaction open across an HTTP call to the provider.
- **No hidden retries:** no `EnableRetryOnFailure`. Retries are explicit and visible.
- **Idempotency (docs/api-contracts/idempotency.md):** state-creating POSTs take an `Idempotency-Key`. Uniqueness comes from the unique index `(PartnerId, Operation, Key)`, never from a check-then-insert; a 2601/2627 means "another request won" — read its record and replay. Insert the key first in the transaction. Clients create one key per intent and reuse it for retries.
- **Provider calls (ADR 0005):** through the typed client and its resilience pipeline only; every attempt carries `Idempotency-Key = payment.id`. Never retry a non-idempotent request. Exhausted retries / open circuit / timeout mean `Unknown`, never `Failed`.
- **Outbox / inbox (ADR 0006):** work that must follow a commit (calling the provider) is an `OutboxMessage` written in the same transaction, never a call made only after the commit. Provider events go through the inbox (event id = key) in one transaction with their effect. Status changes use `PaymentStatusChanges.MoveAsync` / the domain, which respect `CanMoveTo`.
- **Ledger (ADR 0008):** every debt movement is a `LedgerEntry` created by the domain (`CustomerPayment.Complete`) and saved in the same transaction as the balance change, through `PaymentCompletion` only. Entries are never updated or deleted (a DB trigger refuses it); corrections are compensating entries. One entry per `(PaymentId, Type)`.
- **Refunds (ADR 0009):** full refunds of succeeded payments only, one live refund per payment (filtered unique index, never a check). They use the payment machinery: idempotency contract, `submit-refund` outbox, inbox (`refund.succeeded`), reconciliation; money moves only in `RefundCompletion` (obligation lock, `RefundCompensation` ledger entry).
- **Tracing (ADR 0010):** the correlation id is the W3C trace id. Work that outlives a request stores `traceparent` (outbox message, provider payment) and continues it with `PaymentTelemetry.StartContinuation`; no custom correlation header.
- **Payment schedules (ADR 0014):** every schedule write (create, edit, cancel, trim) takes the obligation's UPDLOCK first, then reads the schedule; planned instalments never add up to more than `Outstanding`. Early repayment trims the schedule inside `PaymentCompletion`. Dates move to the next working day (`BusinessCalendar` over `BankHolidays`); "today" is `BusinessTime.DateAt(TimeProvider)`. Edits are deliberately last-write-wins until phase 7 (`If-Match`).
- **Mandates (ADR 0015):** registration and revocation reach the provider only through outbox messages (`register-mandate`, `revoke-mandate`, `Idempotency-Key = mandate.id`). The provider's answer is applied as a conditional UPDATE on `Pending` (`MandateStatusChanges`), never via a tracked entity. Revoking is local and immediate under the obligation's UPDLOCK. One live mandate per obligation by filtered unique index.
- **Scheduled debits (ADR 0016):** the `collect-due-instalments` job debits each due instalment in its own transaction under the obligation's UPDLOCK (re-check instalment, due date and mandate under the lock), reserves via `ObligationBalances`, marks the instalment `Charging` and writes the outbox message. One live payment per instalment by filtered unique index. Payments are applied to the schedule only in `PaymentCompletion` (`PaymentSchedule.ApplyPayment`).
- **Optimistic concurrency (ADR 0017):** instalment changes require `If-Match` with the instalment's rowversion (428 without, 412 when stale, 409 stays for business rules); check it under the obligation lock and set it as EF's original value. The UI sends the version the edit started from, never a refreshed one.
- **Live updates (ADR 0018):** every state change writes a `Notification` (partner, kinds) in the same transaction (`Notifications.Add`, or `WithNotificationAsync` for ExecuteUpdate paths); `NotificationPublisher` sends hints over SignalR after commit. Hints never carry data; clients invalidate and refetch. Polling only via `pollUnlessLive`.
- **Background jobs (ADR 0007):** Hangfire in the API process, storage in `HangfireDb`; recurring `reconcile-payments` and `cleanup`. Reconciliation applies the provider's answer as the provider event (same event id) through the inbox handler — never a second path that changes payment state. The one exception is "the provider has no record" → `Failed` through `PaymentCompletion` (ADR 0007 §4), so completion side effects belong in `PaymentCompletion`. Tests set `Hangfire:Enabled=false` and run jobs explicitly.
- **Cancellation (ADR 0011):** reads pass the request's `CancellationToken` down to EF Core (and the web passes TanStack Query's `signal` to `fetch`). Money-moving operations honour it only until commit; the commit, provider calls and storing the idempotent response use `CancellationToken.None`.
- **Large lists (ADR 0012):** long lists use keyset pagination (`/api/payments/scroll`, cursor = (CreatedAt, Id), no total); OFFSET only for short numbered pages. Measure list/search query changes with `tools/Payment.LargeDataset` (logical reads), never against the dev or test database.
- **Indexes (ADR 0020):** EF's index-per-foreign-key convention is off: declare each index where a query reads by it. A foreign key left without one is listed in `ForeignKeyIndexTests`. Measure write-path changes with `measure-writes` and the publisher's poll with `measure-notifications` (`tools/Payment.LargeDataset`).
- **Time:** `TimeProvider`, never `DateTime.Now`/`UtcNow` directly. Timestamps UTC `datetimeoffset`; business dates `DateOnly` in America/New_York (Jacksonville, FL); working days follow the US Federal Reserve holiday calendar.
- **Errors:** RFC 9457 ProblemDetails with a stable `code`.
- **Tests:** every fixed bug gets a regression test in the same PR. Concurrency tests start requests together deterministically (`Barrier` / `TaskCompletionSource`, separate DbContexts or HTTP clients) — never rely on `Task.Delay` to provoke a race. Assert HTTP responses and the final database state.
- **Frontend:** server state lives in TanStack Query only (never copied into a client store); applied filters and pagination in URL search params; forms with React Hook Form. Query keys come from per-feature key factories (see `features/system/useApiHealth.ts`).
- **Scope:** one task, one branch, one PR. Do not implement later phases early; a deliberately naive implementation in an early phase is intentional (it is what we reproduce and fix later).
- **Git:** never push or publish; the maintainer pushes by hand.
