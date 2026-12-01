# Payment Platform

Навчальний проєкт: система управління платежами та погашенням заборгованості з mock payment provider. Фокус на concurrency, idempotency, відмовостійкості, frontend state management та regression-тестах у CI.

Проєкт працює лише локально (Docker Compose), без деплою.

- План: [docs/plan.md](docs/plan.md)
- Специфікація: [docs/spec.md](docs/spec.md)
- Архітектурні рішення: [docs/adr](docs/adr)
- Інструкції для AI-агентів: [AGENTS.md](AGENTS.md), [CLAUDE.md](CLAUDE.md)

## Стек

ASP.NET Core (.NET 11), EF Core, SQL Server, Hangfire, SignalR · React, TypeScript, TanStack Query · xUnit v3, Testcontainers, Playwright, k6 · GitHub Actions.

## Локальний запуск

Потрібні: .NET SDK 11, Node.js 22+, Docker (локальний або віддалений через `DOCKER_HOST`).

```bash
docker compose up -d                       # SQL Server на :14330 (3 бази) + Aspire Dashboard на :18888
dotnet run --project src/Payment.Api       # http://localhost:5080  (міграції застосовуються при старті)
dotnet run --project src/MockPaymentProvider  # http://localhost:5090
cd src/Payment.Web && npm ci && npm run dev  # http://localhost:5180
```

Якщо Docker працює на іншій машині, перевизначте адреси через user secrets (вони спільні для API і провайдера):

```bash
dotnet user-secrets set --project src/Payment.Api "ConnectionStrings:Payments" "Server=<docker-host>,14330;Database=PaymentDb;User Id=sa;Password=Payment_Dev_Passw0rd;TrustServerCertificate=True"
dotnet user-secrets set --project src/Payment.Api "ConnectionStrings:Provider" "Server=<docker-host>,14330;Database=ProviderDb;User Id=sa;Password=Payment_Dev_Passw0rd;TrustServerCertificate=True"
dotnet user-secrets set --project src/Payment.Api "OTEL_EXPORTER_OTLP_ENDPOINT" "http://<docker-host>:4317"
```

Трейси, метрики й логи всіх сервісів — в Aspire Dashboard: `http://<docker-host>:18888`. Фонові задачі (reconciliation, чистка) — Hangfire Dashboard: `http://localhost:5080/hangfire` (лише Development). Рядок підключення `ConnectionStrings:Hangfire` (база `HangfireDb`) перевизначається так само, як `Payments`.

## Тести

```bash
dotnet test                                     # усі .NET тести (integration піднімають SQL Server у Testcontainers)
dotnet test --project tests/UnitTests           # лише unit
cd src/Payment.Web && npm run test:run          # frontend
cd tests/EndToEndTests && npm ci && npx playwright install chromium && npx playwright test   # E2E
```

CI (`.github/workflows/ci.yml`) на кожен PR: перевірка форматування, build, unit і integration тести, typecheck, lint, тести й build фронтенду, Playwright E2E зі справжнім SQL Server.
