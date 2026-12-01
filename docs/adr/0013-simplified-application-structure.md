# ADR 0013: Спрощена структура застосунку — без окремого Infrastructure і без інтерфейсів з однією реалізацією

- **Статус:** прийнято
- **Дата:** 2026-12-01
- **Змінює:** [ADR 0001](0001-modular-monolith.md), лише шари всередині Payment Management

## Контекст

ADR 0001 розділив Payment Management на шари `Domain → Application → Infrastructure → Api`. Після фаз 1–5 стало видно, що межа між Application та Infrastructure формальна:

- `IApplicationDbContext` віддавав `DbSet<>`, `DatabaseFacade` і `ChangeTracker`. Тобто use cases і так залежали від EF Core, а SQL у `ObligationBalances` / `OutboxStore` — від SQL Server.
- `IObligationBalances`, `IOutboxStore`, `IPaymentStatistics`, `IDatabaseErrors` мали по одній реалізації. Тести їх ніколи не підмінювали: усі тести з базою працюють на справжньому SQL Server, ніколи не на EF InMemory.
- Код payments і refunds повторював один механізм двічі: idempotency-ключ (пошук, replay, claim, збереження відповіді) і reconciliation (lookup, «кілька записів», «провайдер не знає», backoff).

## Рішення

1. **Один проєкт `Payment.Application`** замість Application + Infrastructure. Use cases, `Persistence/` (DbContext, конфігурації, міграції, SQL) і `Provider/` (typed client і resilience pipeline) живуть разом. `Payment.Domain` лишається окремим проєктом без залежностей: у ньому інваріанти, `Money` і переходи статусів.
2. **Інтерфейс лише там, де є друга реалізація або справжня межа:**
   - `IPaymentProviderClient` — зовнішній сервіс; у тестах його підмінює `FakePaymentProvider`;
   - `ICurrentIdentity` — реалізація в Api (заголовки запиту), Application на Api не посилається.
   - Решта — конкретні класи: `PaymentsDbContext`, `ObligationBalances`, `OutboxStore`, `PaymentStatistics`, `SqlServerErrors`.
3. **Спільні механізми — один раз:**
   - `IdempotencyStore` і `IdempotentOutcome<T>` — контракт idempotency для будь-якого POST, що створює ресурс;
   - `ProviderReconciliation<TCheck>` — алгоритм reconciliation. `PaymentReconciliation` / `RefundReconciliation` задають лише свій запит кандидатів, lookup, застосування відповіді й completion;
   - `OutboxDispatcher` (раніше `PaymentSubmission`) — диспетчер outbox для обох типів повідомлень.

Правила з ADR 0004–0011 не змінюються. Змінились лише назви типів, через які вони виконуються: баланс — через `ObligationBalances`, completion — через `PaymentCompletion` / `RefundCompletion`, outbox — через `OutboxDispatcher`. Схема бази не змінилась.

## Наслідки

- Менше файлів і непрямих звернень: щоб зрозуміти use case, не треба шукати реалізацію інтерфейсу.
- Залежність Application від EF Core і SQL Server тепер явна, а не прихована за інтерфейсами, які її не прибирали.
- Заміна бази вимагала б змін у use cases. Для навчального проєкту на SQL Server, де саме поведінка SQL Server і є предметом дослідження, це прийнятно.
- Нова сутність із тим самим життєвим циклом, що й payment або refund (idempotent POST, outbox, reconciliation), додається через спільні механізми, а не копіюванням.
