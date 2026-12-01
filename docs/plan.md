# Payment Management System — план навчального проєкту

## 1. Мета

Створити наближену до production систему управління платежами та погашенням заборгованості з незалежним mock payment provider. Навмисно відтворювати проблемні сценарії, досліджувати їх, порівнювати рішення та захищати результат regression-тестами.

Критичні пріоритети за фідбеком співбесіди: frontend state management, постійні concurrency regression tests у CI та формальний idempotency contract.

**Обмеження:** проєкт працює лише локально, без деплою. GitHub використовується для коду, PR та CI (GitHub Actions — лише build і тести, без CD).

## 2. Технологічний стек

| Компонент | Технологія |
|---|---|
| Backend | ASP.NET Core, .NET 11 |
| Frontend | React, TypeScript, Vite |
| Server state | TanStack Query |
| Client state | React hooks, Zustand за потреби |
| Forms | React Hook Form |
| Database | Microsoft SQL Server |
| ORM | EF Core, SQL Server provider |
| Resilience | Polly (через `Microsoft.Extensions.Http.Resilience`) |
| Background jobs | Hangfire, SQL Server storage |
| Real-time updates | SignalR |
| Mock Payment Provider | Окремий ASP.NET Core Web API |
| Integration tests | xUnit, Testcontainers.MsSql |
| UI tests | Playwright |
| Load testing | k6 |
| Observability | OpenTelemetry (локально — Aspire Dashboard або Jaeger у Docker) |
| Local infrastructure | Docker Compose |
| CI | GitHub Actions |

## 3. Архітектура

Основний застосунок — Modular Monolith, mock provider — окремий сервіс із власною базою даних. Локально використовується один SQL Server container з окремими базами для застосунку, провайдера та Hangfire; сервіси не звертаються до чужих таблиць напряму.

```mermaid
flowchart TD
    UI[React Dashboard] -->|REST API| API[Payment Management API]
    API -->|SignalR| UI
    API --> DB[(SQL Server: Payments)]
    API --> JOB[Hangfire Worker]
    JOB --> HDB[(SQL Server: Hangfire)]
    JOB -->|HTTP| PROVIDER[Mock Payment Provider]
    PROVIDER -->|Webhook| API
    PROVIDER --> PDB[(SQL Server: Provider)]
```

Структура репозиторію:

```text
payment-platform/
├── src/
│   ├── Payment.Api/
│   ├── Payment.Application/
│   ├── Payment.Domain/
│   ├── Payment.ServiceDefaults/
│   ├── MockPaymentProvider/
│   └── Payment.Web/
├── tests/
│   ├── UnitTests/
│   ├── IntegrationTests/
│   ├── ConcurrencyTests/
│   ├── EndToEndTests/
│   └── LoadTests/
├── docs/
│   ├── plan.md
│   ├── spec.md
│   ├── adr/
│   ├── scenarios/
│   └── api-contracts/
├── .claude/
├── .github/workflows/
├── CLAUDE.md
├── AGENTS.md
└── docker-compose.yml
```

## 4. Бізнес-функціональність

| Entity | Призначення |
|---|---|
| Partner | Сторона, від імені якої надходять запити (scope для idempotency) |
| Operator | Користувач dashboard (симульована ідентифікація) |
| Customer | Клієнт |
| Obligation | Фінансове зобов'язання |
| Payment | Платіж |
| PaymentAttempt | Спроба проведення платежу |
| Mandate | Дозвіл на автоматичне списання |
| PaymentSchedule | Графік платежів |
| LedgerEntry | Незмінний запис фінансової операції |
| IdempotencyRecord | Реєстрація ідемпотентного запиту |
| OutboxMessage | Надійна доставка подій |
| InboxMessage / WebhookEvent | Отримана подія провайдера |
| BankHoliday | Неробочий день |

Користувач може створювати зобов'язання, здійснювати часткові та повні платежі, достроково погашати заборгованість, налаштовувати автоматичні списання та спостерігати за статусами в реальному часі.

Модель грошей, формули балансу `Obligation` та ідентифікацію Partner/Operator визначено в [spec.md](spec.md) і ADR [0002](adr/0002-balance-reservation-model.md), [0003](adr/0003-money-representation.md).

## 5. Принципи роботи

- **Вертикальні зрізи:** спочатку тонкий наскрізний сценарій, далі кожна фаза його поглиблює.
- **Frontend паралельно з backend** з першої фази, а не в кінці.
- **CI з першого дня.** Кожен виправлений bug одразу отримує regression test у PR pipeline.
- **Mock provider росте разом із потребами:** сценарій симуляції додається тоді, коли з'являється код, що його обробляє.
- **Кожна задача — через PR** (навіть соло): planning → реалізація → review іншою моделлю → merge.

Цикл для кожної технічної проблеми:

1. **Implement** — реалізувати найпростіше рішення.
2. **Reproduce** — відтворити проблему тестом.
3. **Investigate** — дослідити SQL, логи, потоки, HTTP-запити.
4. **Fix** — реалізувати альтернативні рішення.
5. **Verify** — порівняти коректність і продуктивність.
6. **Protect** — додати regression test у CI.
7. **Explain** — самостійно пояснити рішення англійською, як на співбесіді (нотатка в `docs/scenarios/`).

## 6. Фази

### Фаза 0. Специфікація та скелет

- [x] GitHub repository, `.gitignore`, `README.md`, `CLAUDE.md`, `AGENTS.md`.
- [x] `docs/spec.md`: бізнес-правила, модель грошей, формули балансу, Partner/Operator, критерії приймання.
- [x] Перші ADR: modular monolith, модель резервування, формат грошей.
- [x] .NET solution зі структурою проєктів, `Directory.Build.props`, central package management.
- [x] `docker-compose.yml`: SQL Server (3 бази), OpenTelemetry dashboard.
- [x] Vite + React + TypeScript застосунок у `src/Payment.Web`.
- [x] GitHub Actions: build backend і frontend, unit tests, один integration test на Testcontainers.MsSql.
- [x] Claude Code hooks: format / build / тести після змін.

### Фаза 1. Тонкий вертикальний зріз

- [x] Backend: Customer, Obligation, Payment; `POST /api/payments` — навмисно наївно (Read → Modify → SaveChanges).
- [x] Mock provider: `POST /payments`, `GET /payments/{id}`, success / decline, webhook до API.
- [x] React: список платежів (TanStack Query), діалог створення (React Hook Form), фільтри та пагінація в URL search params.
- [x] Перший E2E: створити платіж в UI → провайдер → webhook → статус в UI.
- [x] Playwright smoke test у CI.

### Фаза 2. Concurrency та цілісність даних

Аналог задачі з доступними місцями: доступний для погашення залишок не може бути від'ємним. При залишку $1000 та п'яти одночасних запитах по $300 мають бути прийняті лише три, залишок — $100.

Відтворити lost update тестом із контрольованим одночасним стартом (`Barrier` / `TaskCompletionSource`, окремі DbContext та HTTP requests), потім послідовно порівняти:

| Підхід | Що досліджуємо |
|---|---|
| Read → Modify → SaveChanges | Lost update, race condition |
| CHECK constraint | Інваріанти на рівні БД |
| Optimistic concurrency | SQL Server `rowversion`, конфлікти |
| Atomic SQL UPDATE | Умовна атомарна зміна залишку |
| Pessimistic locking | `UPDLOCK`, за потреби `HOLDLOCK` |
| Serializable transaction | Ізоляція, блокування, deadlocks та повтор транзакцій |
| SemaphoreSlim | Обмеження process-local синхронізації при кількох інстансах |

```sql
UPDATE dbo.Obligations
SET AvailableAmount = AvailableAmount - @Amount
WHERE Id = @Id AND AvailableAmount >= @Amount;
```

- [x] Перевіряти кількість змінених рядків; `CHECK (AvailableAmount >= 0)`; валідація позитивної суми.
- [x] Резервування і створення платежу — в одній локальній транзакції до виклику провайдера; не тримати транзакцію під час HTTP-виклику.
- [x] Звільняти резерв лише після підтвердженої невдачі; успішний платіж фіналізує резерв.
- [x] Дослідити, чому CHECK constraint не усуває lost update та подвійне списання.
- [x] Гонка webhook ↔ POST на одне зобов'язання: обидва роблять read → modify → SaveChanges, тож один затирає зміну іншого; наступний webhook отримує 409 `reservation_mismatch`, і платіж назавжди лишається `Processing`. Відтворити тестом.
- [x] Порівняти READ COMMITTED, READ COMMITTED SNAPSHOT, SNAPSHOT, SERIALIZABLE; поведінка при deadlock (error 1205).
- [x] Порівняльна таблиця підходів (коректність, latency, deadlocks) у `docs/scenarios/`.
- [x] Regression test (10 конкурентних запитів) — у PR pipeline в тому ж PR, що виправляє bug.

Результат: [docs/scenarios/lost-update.md](scenarios/lost-update.md), [ADR 0004](adr/0004-obligation-balance-concurrency.md).

Паралельно frontend:

- [x] Query keys, stale data, invalidation після mutation, обробка помилок.
- [x] Таблиця ownership для кожного state (див. фазу 5): [docs/frontend-state.md](frontend-state.md).

### Фаза 3. Idempotency contract

Спочатку документ `docs/api-contracts/idempotency.md`, потім код.

```http
POST /api/payments
Idempotency-Key: 52c7c813-72ae-4f8a-a0ee-51ce33099821
Content-Type: application/json

{
  "obligationId": 123,
  "amount": 300,
  "currency": "USD"
}
```

| Сценарій | Очікувана поведінка |
|---|---|
| Новий ключ | Створення одного платежу |
| Повторний ключ, той самий payload, операція завершена | Повернення збереженого результату |
| Повторний ключ, інший payload | 409 Conflict |
| Два одночасні однакові запити | Лише один платіж |
| Повтор під час обробки | 202 Accepted із посиланням на статус |
| Timeout після списання | Перевірка статусу або безпечний повтор із тим самим ключем |
| Падіння після відповіді провайдера | Відновлення стану платежу |

- [x] Unique composite index: `PartnerId + Operation + IdempotencyKey`.
- [x] Request hash для перевірки семантично однакового payload.
- [x] Формат, максимальна довжина, case sensitivity, scope та строк зберігання ключа.
- [x] HTTP status, body та headers для replay.
- [x] Атомарна реєстрація ключа, платежу, резерву та outbox-повідомлення (outbox додається в ту саму транзакцію у фазі 4).
- [x] Обробка duplicate-key errors 2601/2627, після rollback — читання існуючого запису.
- [x] Відновлення незавершених операцій, стабільний ключ для провайдера. Стабільний `merchantReference = payment.id`; незавершені платежі доводить до кінця outbox (4b) і reconciliation (4c).
- [x] Поведінка при відсутньому ключі та після закінчення строку зберігання.
- [x] Дослідити, чому `AnyAsync()` перед `Insert` недостатньо.
- [x] Тести: паралельні однакові запити, інший payload → 409, replay — у PR pipeline.

Результат: [docs/scenarios/idempotency.md](scenarios/idempotency.md).

Паралельно frontend:

- [x] Ключ генерується один раз на відкриття форми, а не на кожну mutation.
- [x] Повторне надсилання після мережевої помилки з тим самим ключем.

### Фаза 4. Payment processing та distributed systems

```mermaid
stateDiagram-v2
    [*] --> Reserved
    Reserved --> Processing
    Reserved --> Unknown
    Reserved --> Failed
    Processing --> Succeeded
    Processing --> Failed
    Unknown --> Processing
    Unknown --> Succeeded
    Unknown --> Failed
```

Timeout не означає Failed: провайдер міг провести платіж, але відповідь втрачена.

Розширення mock provider:

- [x] Затримка відповіді, HTTP 429, 500, 502, 503.
- [x] Timeout до проведення платежу та після успішного списання.
- [x] Повторні та out-of-order webhooks.
- [x] Асинхронне підтвердження платежу.
- [x] Idempotency key та пошук платежу за стабільним ідентифікатором.
- [x] `POST /payments/{id}/refund` (4e): лише повний refund успішного платежу, один на платіж, ідемпотентний за ключем, webhook `refund.succeeded`.
- [x] `PUT /simulation/settings` + UI для керування симуляціями.

Застосунок:

- [x] HttpClientFactory.
- [x] Retry з exponential backoff, jitter, Retry-After та стабільним ключем; бізнес-відмови не повторювати.
- [x] Circuit breaker.
- [x] Transactional Outbox та Inbox для webhooks.
- [x] Reconciliation job (Hangfire).
- [x] Duplicate та out-of-order events; допустимі переходи статусів.
- [x] Correlation ID між API, Hangfire та provider (OpenTelemetry): W3C trace id, збережений з outbox-повідомленням і в провайдері ([ADR 0010](adr/0010-trace-correlation.md)).
- [x] Immutable ledger ([ADR 0008](adr/0008-immutable-ledger.md)) і компенсаційні записи refund-а ([ADR 0009](adr/0009-refunds.md)).
- [x] Ідемпотентна фіналізація платежу і ledger entries: inbox, машина станів, унікальний індекс `(PaymentId, Type)`.
- [x] Тести duplicate webhook та provider timeout — у PR pipeline. (Provider timeout — `tests/ProviderTests`, 4a; duplicate / out-of-order — `ProviderEventTests`, `ConcurrentPaymentTests`, Playwright, 4b.)

Фаза 4 розбита на PR: **4a** — симуляції збоїв, idempotency провайдера, retry / circuit breaker ([ADR 0005](adr/0005-provider-resilience.md), [scenarios/provider-failures.md](scenarios/provider-failures.md)); **4b** — Outbox / Inbox, duplicate та out-of-order webhooks ([ADR 0006](adr/0006-outbox-inbox.md), [scenarios/outbox-inbox.md](scenarios/outbox-inbox.md)); **4c** — reconciliation і чистка (Hangfire; [ADR 0007](adr/0007-reconciliation.md), [scenarios/reconciliation.md](scenarios/reconciliation.md)); **4d** — immutable ledger, ідемпотентна фіналізація, crash-сценарій ([ADR 0008](adr/0008-immutable-ledger.md), [scenarios/ledger.md](scenarios/ledger.md)); **4e** — refund (провайдер, API, outbox / inbox / reconciliation, компенсаційний запис, UI) і correlation ID наскрізь ([ADR 0009](adr/0009-refunds.md), [ADR 0010](adr/0010-trace-correlation.md), [scenarios/refunds.md](scenarios/refunds.md)). Частковий refund — поза фазою 4.

Ключовий сценарій: провайдер списав гроші, але сервіс упав до збереження результату. Після відновлення — одне фактичне списання і один фінансовий запис. Закріплено тестом у 4d (`CrashRecoveryTests`).

### Фаза 5. React Dashboard: state, cancellation, великі списки

Основний екран: статистика Collected / Pending / Failed, пошук, фільтр статусів, таблиця платежів, пагінація, діалог створення платежу, live updates. Додаткові екрани: деталі платежу, графік, mandates, налаштування симуляції.

#### 5.1 State management

| State | Де зберігати |
|---|---|
| Payments list / details | TanStack Query cache |
| Search input | Local component state |
| Applied filters / pagination | URL search params |
| Dialog open/close | Local component state |
| Payment form | React Hook Form |
| Global UI preferences | Zustand за потреби |
| Payment mutation status | TanStack Query |

Не дублювати server state у глобальному client store. Вміти пояснити query keys, stale data, invalidation, mutation та ownership кожного state.

#### 5.2 Debounce та cancellation

- [x] Пошук за клієнтом або номером транзакції з debounce 300 ms.
- [x] `AbortController`, `AbortSignal`, TanStack Query cancellation.
- [x] `CancellationToken` від ASP.NET Core до EF Core.
- [x] Race condition між HTTP-відповідями та unmount компонента.
- [x] Показати, що скасування HTTP-запиту на створення платежу не скасовує сам платіж.

Фаза 5 розбита на PR: **5a** — пошук, скасування наскрізь і рядок статистики Collected / Pending / Failed ([ADR 0011](adr/0011-cancellation.md), [scenarios/cancellation.md](scenarios/cancellation.md)); **5b** — великі списки на окремій базі (`PaymentDbLarge`), щоб dev-база й тести лишалися малими.

#### 5.3 Великі списки

Згенерувати 100 000–1 000 000 записів.

| Підхід | Що досліджуємо | Результат (5b, [scenarios/large-lists.md](scenarios/large-lists.md)) |
|---|---|---|
| Звичайний render | Кількість DOM elements | Не будували: 10 000 завантажених рядків = 60 000 елементів у DOM |
| Server-side pagination | Обсяг даних; OFFSET/FETCH | Сторінка 25 000: 1,6 млн logical reads, 1,2 с; `COUNT` — основна ціна першої сторінки |
| Cursor-based pagination | Keyset pagination та індекси | ~240 reads на будь-якій глибині; tie-breaker `Id` перевірено тестом |
| Infinite scrolling | UX та завантаження | `useInfiniteQuery`, зрізи по 100, режим «Scroll» (`?view=scroll`) |
| TanStack Virtual | Віртуалізація DOM | ≤ 26 рядків у DOM за будь-якої кількості завантажених |
| React.memo | Зайві повторні рендери | Доданий зріз не перемальовує видимі рядки (тест падає без `memo`) |

Вимірювати час SQL-запитів, execution plans, обсяг відповідей, DOM elements, рендери та responsiveness (React DevTools Profiler, Chrome Performance). Keyset pagination — зі стабільним сортуванням і унікальним tie-breaker. Результати «до / після» — у `docs/scenarios/`.

### Фаза 6. Mandates та Scheduled Payments

Йде перед optimistic concurrency, бо дає ресурси, які оператори справді редагують: графік платежів і заплановані списання. Редагування у фазі 6 навмисно наївне (останній запис перемагає); втрачене редагування відтворює й виправляє фаза 7.

- [x] Mock provider: `POST /mandates`, `POST /mandates/{id}/revoke` (6b).
- [x] Створення та відкликання mandate у застосунку: outbox, ідемпотентність, один живий mandate на зобов'язання (6b).
- [x] Графік платежів (`PaymentSchedule`): розподіл суми за spec §2, редагування дат і сум, скасування запланованого списання — наївно, без `rowversion` (6a).
- [x] Планування платежів з урахуванням вихідних та свят: наступний робочий день, свята ФРС у `BankHolidays` (6a).
- [x] Partial payments, early repayment, faster payments (окремий маршрут у симуляції) (6c: ручний платіж покриває частини зі строком, решта обрізає з кінця; `faster`).
- [x] Перерахунок графіка після дострокового платежу: обрізання з кінця в `PaymentCompletion` (6a).
- [x] Конкуренція ручного й автоматичного платежу (перевикористати механізми фаз 2–3) (6c, `ConcurrentDebitTests`).
- [x] Повторний запуск Hangfire job після падіння сервісу (6c: стан частини під lock + унікальний індекс).
- [x] Стабільний ключ для кожного запланованого списання (6c: частина графіка — `UX_Payments_Instalment_Live`).

Використовувати `TimeProvider` і контрольований календар для тестування. Timezone — America/New_York, календар — свята Federal Reserve (spec §6), перенесення — на наступний робочий день.

Фаза 6 розбита на PR: **6a** — графік платежів, календар робочих днів, обрізання графіка після дострокового погашення, сторінка зобов'язання в UI ([ADR 0014](adr/0014-payment-schedule.md), [scenarios/payment-schedule.md](scenarios/payment-schedule.md)); **6b** — mandates: провайдер, реєстрація й відкликання через outbox, UI ([ADR 0015](adr/0015-mandates.md), [scenarios/mandates.md](scenarios/mandates.md)); **6c** — автоматичні списання за графіком ([ADR 0016](adr/0016-scheduled-debits.md), [scenarios/scheduled-debits.md](scenarios/scheduled-debits.md)).

### Фаза 7. Optimistic concurrency та SignalR

Відкрити застосунок у двох браузерах під різними операторами.

- [x] Два оператори одночасно редагують графік (7a: rowversion, If-Match → 412, UI конфлікту).
- [x] Один скасовує заплановане списання, інший підтверджує його (або його запускає Hangfire job): скасування з версією, змінена списанням частина → 412 (7a).
- [x] Webhook змінює статус під час редагування: обрізання графіка платежем змінює rowversion → застаріле редагування 412 (7a).
- [x] SignalR від'єднується під час обробки: підказки за час відключення втрачені свідомо, опитування — запасний шлях (7b).
- [x] Після reconnect клієнт отримує актуальний стан через refetch (7b, Playwright `live-updates.spec.ts`).

Фаза 7 розбита на PR: **7a** — optimistic concurrency ([ADR 0017](adr/0017-optimistic-concurrency.md), [scenarios/lost-edit.md](scenarios/lost-edit.md)); **7b** — SignalR ([ADR 0018](adr/0018-live-updates.md), [scenarios/live-updates.md](scenarios/live-updates.md)).

Реалізувати `rowversion` через EF Core (`IsRowVersion()`), `DbUpdateConcurrencyException`, ETag / If-Match, HTTP 412 для невідповідності If-Match і 409 для бізнес-конфліктів, SignalR events (публікація після commit через outbox), TanStack Query invalidation, UI для вирішення конфліктів. Розрізняти optimistic concurrency на backend та optimistic UI updates на frontend.

- [x] Playwright-тест із двома browser contexts (`schedule-conflict.spec.ts`, 7a).

### Фаза 8. Extended pipeline та завершення

| Тест | PR pipeline | Extended pipeline (nightly / manual) |
|---|---|---|
| Unit tests | Так | Так |
| Integration tests | Так | Так |
| Concurrency — 10 запитів | Так | Так |
| Concurrency — 1000 запитів | — | Так |
| Parallel idempotency | Так | Так |
| Duplicate webhook | Так | Так |
| Provider timeout | Так | Так |
| Crash recovery | — | Так |
| Playwright E2E | Так | Так |
| k6 load testing | — | Так |

- [x] Extended workflow (`schedule` + `workflow_dispatch`): `.github/workflows/extended.yml` ([ADR 0019](adr/0019-test-pipelines.md)).
- [x] Crash recovery тест (зупинка процесу / контейнера посеред обробки): `ProcessCrashTests` — kill -9 Payment API після списання.
- [x] k6 сценарії: `tests/LoadTests/payments.js` (створення, повтори з ключем, читання; пороги latency й коректності).
- [x] Підсумкові ADR, README з «історіями для співбесіди»: проблема → як відтворив → варіанти → вибір → тест.

Критичні інтеграційні тести — зі справжнім SQL Server через Testcontainers.MsSql, а не EF InMemory. Перевіряти HTTP responses, кінцевий стан БД, ledger entries та фактичні списання у provider. Не покладатися на випадкові затримки для відтворення race condition.

## 7. AI development workflow

Наскрізний спосіб роботи, а не окрема фаза.

- [ ] Planning перед реалізацією, невеликі кроки, одна задача — один PR.
- [ ] Незалежний review двома провайдерами: субагент `code-reviewer` робить власний review (Claude) і запускає `codex exec` (OpenAI Codex), після чого зводить і перевіряє знахідки обох.
- [ ] Дешевші sub-agents для обмежених завдань.
- [ ] Hooks для автоматичних перевірок (налаштувати у фазі 0).
- [ ] ADR для архітектурних рішень.
- [ ] Самостійна перевірка результатів AI та пояснення коду.

## 8. Відповідність фідбеку інтерв'юера

| Feedback | Фаза | Пріоритет |
|---|---|---|
| Front-end state | 1–5 (паралельно з backend) | Критичний |
| Keeping regression test | 0 (CI) і далі в кожній фазі | Критичний |
| Idempotency contract | 3 | Критичний |
| Concurrency fix | 2 | Високий |
| Idempotency | 3 | Високий |
| Payment flow | 4, 6 | Середній |
| Conflict and live updates | 7 | Середній |
| AI workflow | Наскрізно | Середній |

Розподіл навчального часу: React та frontend architecture — 40%; concurrency та idempotency — 25%; testing та CI — 20%; payment flows та інфраструктура — 15%.

## 9. Поза scope

Деплой і хмарні середовища (Azure, Kubernetes), Kafka, повноцінна авторизація, складна мікросервісна архітектура. Ідентифікація партнерів і операторів симулюється через headers і не вважається production security.

## 10. Наступний крок

Усі фази плану завершено (0–8). Можливі продовження поза планом: часткові refund-и, перестворення графіка після refund-у, reconciliation для mandate-ів, backplane для SignalR при кількох екземплярах API.
