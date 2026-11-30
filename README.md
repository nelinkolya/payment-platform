# Payment Platform

Навчальний проєкт: система управління платежами та погашенням заборгованості з mock payment provider. Фокус на concurrency, idempotency, відмовостійкості, frontend state management та regression-тестах у CI.

Проєкт працює лише локально (Docker Compose), без деплою.

- План: [docs/plan.md](docs/plan.md)
- Специфікація: `docs/spec.md` (у роботі)
- Архітектурні рішення: [docs/adr](docs/adr)

## Стек

ASP.NET Core (.NET 10), EF Core, SQL Server, Hangfire, SignalR · React, TypeScript, TanStack Query · xUnit, Testcontainers, Playwright, k6 · GitHub Actions.
