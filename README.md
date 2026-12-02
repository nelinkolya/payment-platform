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

Трейси, метрики й логи всіх сервісів — в Aspire Dashboard: `http://<docker-host>:18888`. Фонові задачі (reconciliation, чистка) — Hangfire Dashboard: `http://localhost:5080/hangfire` (лише Development). В dev-збірці вебу обидва відкриваються з меню («Aspire ↗», «Hangfire ↗»); адресу Aspire задає `ASPIRE_DASHBOARD_URL` (типово `http://localhost:18888`). Рядок підключення `ConnectionStrings:Hangfire` (база `HangfireDb`) перевизначається так само, як `Payments`.

## Тести

```bash
dotnet test                                     # усі .NET тести (integration піднімають SQL Server у Testcontainers)
dotnet test --project tests/UnitTests           # лише unit
cd src/Payment.Web && npm run test:run          # frontend
cd tests/EndToEndTests && npm ci && npx playwright install chromium && npx playwright test   # E2E
```

CI (`.github/workflows/ci.yml`) на кожен PR: перевірка форматування, build, unit, integration і concurrency тести, provider-тести, typecheck, lint, тести й build фронтенду, Playwright E2E зі справжнім SQL Server.

Розширений pipeline (`.github/workflows/extended.yml`, щоночі й вручну, [ADR 0019](docs/adr/0019-test-pipelines.md)): concurrency на 1000 запитів, crash recovery зі справжнім процесом, дослідження фази 2 і k6:

```bash
dotnet test --project tests/ConcurrencyTests -- --explicit only --filter-trait "Category=Extended"   # 1000 запитів
dotnet test --project tests/ProviderTests -- --explicit only --filter-trait "Category=Extended"      # kill -9 посеред платежу
k6 run -e DURATION=1m tests/LoadTests/payments.js       # проти API в Development на :5080 (і провайдера на :5090)
```

## Історії для співбесіди

Кожна історія — проблема → як відтворив → варіанти → вибір → тест. Повні нотатки англійською — у [docs/scenarios](docs/scenarios).

| Проблема | Як відтворено | Рішення | Що захищає |
|---|---|---|---|
| Lost update балансу: п'ять одночасних платежів по $300 проти $1000 | Одночасний старт (`Concurrently.RunAsync`), окремі HTTP-запити; наївне read → modify → save приймає більше, ніж є | Атомарний умовний `UPDATE` для резерву, `UPDLOCK` для завершення; порівняно 12 підходів ([lost-update](docs/scenarios/lost-update.md), ADR 0004) | `ConcurrentPaymentTests`, ×1000 у nightly |
| Дублікат запиту (подвійний клік, повтор після таймауту) | Паралельні однакові запити; `AnyAsync()` перед `Insert` пропускає дублі | Унікальний індекс на ключ, ключ — перший запис у транзакції, 2601/2627 → replay ([idempotency](docs/scenarios/idempotency.md)) | `ConcurrentIdempotencyTests` |
| Відповідь провайдера загубилась | Симуляції 5xx / timeout після списання | `Unknown`, а не `Failed`; повтор із тим самим ключем; reconciliation ([provider-failures](docs/scenarios/provider-failures.md), [reconciliation](docs/scenarios/reconciliation.md)) | Provider-тести, `ReconciliationTests` |
| Процес упав після списання | `CommandGate`, а з фази 8 — kill -9 справжнього процесу | Outbox + inbox, ідемпотентна фіналізація, ledger з унікальним `(PaymentId, Type)` ([ledger](docs/scenarios/ledger.md)) | `CrashRecoveryTests`, `ProcessCrashTests` |
| Повторні й переплутані webhooks | Дублі та out-of-order у симуляції | Inbox за event id, машина станів ([outbox-inbox](docs/scenarios/outbox-inbox.md)) | `ProviderEventTests` |
| Скасований HTTP-запит ≠ скасований платіж | Abort посеред створення | Токен шанується до коміту, далі — `None` ([cancellation](docs/scenarios/cancellation.md)) | `CancellationTests` |
| Мільйон рядків у списку | `PaymentDbLarge`, logical reads | Keyset-пагінація, віртуалізація, `React.memo` ([large-lists](docs/scenarios/large-lists.md)) | `PaymentScrollTests`, web-тести |
| Графік і дострокове погашення | Редагування паралельно з webhook-ом | UPDLOCK на всіх записах графіка; обрізання з кінця ([payment-schedule](docs/scenarios/payment-schedule.md)) | `ConcurrentScheduleTests` (падає без lock) |
| Mandate: загублена відповідь і відкликання | Запізнілий диспетчер після відкликання | Умовні `UPDATE` на `Pending`, outbox для реєстрації й відкликання ([mandates](docs/scenarios/mandates.md)) | `MandateTests`, `ConcurrentMandateTests` |
| Автосписання після «ні» клієнта, подвійне списання job-ом | Відкликання, зупинене перед записом, поки працює job | Той самий lock, повторна перевірка під ним, унікальний індекс на частину ([scheduled-debits](docs/scenarios/scheduled-debits.md)) | `ConcurrentDebitTests` (падає без lock) |
| Втрачене редагування двох операторів | Два збереження з однієї версії | `rowversion`, `If-Match` → 412, UI конфлікту ([lost-edit](docs/scenarios/lost-edit.md)) | `ConcurrentEditTests`, Playwright із двома браузерами |
| Живі оновлення без розбіжностей | Обрив з'єднання посеред змін | Підказки через outbox після коміту, refetch після reconnect ([live-updates](docs/scenarios/live-updates.md)) | `LiveUpdateTests`, Playwright `live-updates.spec.ts` |

