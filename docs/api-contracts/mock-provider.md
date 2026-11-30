# Контракт: MockPaymentProvider

Окремий сервіс (`src/MockPaymentProvider`, порт 5090, база `ProviderDb`), що імітує зовнішнього платіжного провайдера. Payment API звертається до нього лише через HTTP, а результат отримує webhook-ом.

Стан на фазу 4a. Дублікати й out-of-order webhooks — фаза 4b, refund — 4d.

## `POST /payments`

Приймає платіж до обробки й одразу відповідає. Результат приходить пізніше webhook-ом.

```http
POST /payments
Content-Type: application/json

{ "merchantReference": "01a22d9c-23ae-7f1e-84fb-f0e4a1fc673b", "amount": 25.00, "currency": "USD" }
```

| Поле | Правило |
|---|---|
| `merchantReference` | Обов'язкове, до 100 символів. Payment API передає свій `payment.id`. |
| `amount` | `> 0`, не більше двох знаків після коми. |
| `currency` | Лише `USD`. |

Відповіді:

- **202 Accepted** + `Location: /payments/{id}`, тіло — платіж зі статусом `pending`.
- **400** — ValidationProblemDetails. Payment API трактує будь-який 4xx (крім 408/429) як остаточну відмову: гроші не рухались, платіж → `Failed`, резерв звільняється.

**Idempotency.** Заголовок `Idempotency-Key` (до 100 символів, необов'язковий). Повтор із тим самим ключем і тим самим вмістом повертає вже створений платіж: **202**, той самий `id`, заголовок `Idempotent-Replayed: true`. Повтор з іншим вмістом → **409**. Унікальність забезпечує фільтрований унікальний індекс, а не попередня перевірка. Без ключа кожен запит — новий платіж. Payment API завжди надсилає `Idempotency-Key = payment.id`, однаковий для всіх повторів.

## `GET /payments/{id}`, `GET /payments?merchantReference=…`

200 з тим самим тілом (або 404). Пошук за `merchantReference` повертає список: так мерчант дізнається, що сталося з запитом, відповіді на який не отримав (reconciliation, фаза 4c).

```json
{
  "id": "01a22d9c-2426-7210-b8b3-24802d274ad1",
  "merchantReference": "01a22d9c-23ae-7f1e-84fb-f0e4a1fc673b",
  "amount": 25.00,
  "currency": "USD",
  "status": "succeeded",
  "declineReason": null,
  "createdAt": "2026-11-30T17:58:57.41+00:00",
  "completedAt": "2026-11-30T17:58:58.52+00:00"
}
```

`status`: `pending` → `succeeded` | `declined`.

## Симуляції збоїв: `GET` / `PUT /simulation/settings`, `POST /simulation/reset`

Налаштування в пам'яті процесу. Те саме доступне на сторінці **Provider simulation** у дашборді (через dev-proxy `/provider/*`).

| Поле | Що робить |
|---|---|
| `failNextRequests`, `failureStatusCode` (400/429/500/502/503), `retryAfterSeconds` | Наступні N запитів `POST /payments` одразу відповідають цим статусом, нічого не створюючи. Для 429/503 додається `Retry-After`. |
| `failureRate` (0–1) | Решта запитів падають так само з цією ймовірністю. |
| `timeoutNextRequests`, `timeoutMode`, `hangMs` | Наступні N запитів зависають на `hangMs`, потім 504. `beforeProcessing` — нічого не створено; `afterCharge` — платіж створено (гроші списано), але відповідь «загублено». |
| `latencyMs` | Затримка перед обробкою кожного запиту. |
| `processingDelayMs`, `declineCents` | Час до рішення й webhook-а; центи, що означають відмову. |

Спершу спрацьовують лічильники «наступні N», потім ймовірність. Тому тести можуть описати точний сценарій. Відповідь містить також лічильники `paymentRequests`, `failed`, `timedOut`, `replayed`.

## Обробка та правило результату

Після `processingDelayMs` (за замовчуванням 1 с) провайдер визначає результат:

- центи суми дорівнюють `declineCents` (за замовчуванням **13**, тобто `$10.13`, `$2.13`) → `declined`, `declineReason: "insufficient_funds"`;
- будь-яка інша сума → `succeeded`.

Детерміноване правило дає тестам і E2E обидва шляхи без налаштувань під час виконання.

Черга обробки в пам'яті. Після перезапуску провайдер повторно ставить у чергу всі `pending` платежі та платежі з недоставленим webhook-ом.

## Webhook до Payment API

`POST {Simulation:WebhookUrl}` (за замовчуванням `http://localhost:5080/api/webhooks/provider`):

```json
{
  "providerPaymentId": "01a22d9c-2426-7210-b8b3-24802d274ad1",
  "merchantReference": "01a22d9c-23ae-7f1e-84fb-f0e4a1fc673b",
  "status": "succeeded",
  "declineReason": null
}
```

Payment API відповідає:

- **204**, зокрема на повторний webhook для вже завершеного платежу (він ігнорується);
- **404**, якщо платежу немає;
- **400**, якщо `status` невідомий.

Провайдер робить одну спробу доставки, без повторів і без підпису (фаза 4).
