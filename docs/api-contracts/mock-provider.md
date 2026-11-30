# Контракт: MockPaymentProvider

Окремий сервіс (`src/MockPaymentProvider`, порт 5090, база `ProviderDb`), що імітує зовнішнього платіжного провайдера. Payment API звертається до нього лише через HTTP, а результат отримує webhook-ом.

Стан на фазу 1. Симуляції збоїв (затримки, 429/5xx, timeouts, дублікати й out-of-order webhooks), idempotency key та refund додаються у фазі 4.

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

Без idempotency: повторний запит створює другий платіж у провайдера. Це навмисно до фази 4.

## `GET /payments/{id}`

200 з тим самим тілом, або 404.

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

## Обробка та правило результату

Після `Simulation:ProcessingDelay` (за замовчуванням 1 с) провайдер визначає результат:

- центи суми дорівнюють `Simulation:DeclineCents` (за замовчуванням **13**, тобто `$10.13`, `$2.13`) → `declined`, `declineReason: "insufficient_funds"`;
- будь-яка інша сума → `succeeded`.

Детерміноване правило дає тестам і E2E обидва шляхи без налаштувань під час виконання.

Черга обробки в пам'яті. Після перезапуску провайдер повторно ставить у чергу всі `pending` платежі з бази.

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
