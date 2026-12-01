# Контракт: MockPaymentProvider

Окремий сервіс (`src/MockPaymentProvider`, порт 5090, база `ProviderDb`), що імітує зовнішнього платіжного провайдера. Payment API звертається до нього лише через HTTP, а результат отримує webhook-ом.

Стан на фазу 6b: платежі, повні refund-и (ADR 0009) і direct-debit mandates (ADR 0015).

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
| `mandateId` | Необов'язковий (фаза 6c): списання за mandate-ом. Mandate немає або відкликано → **400** `mandate_not_found` / `mandate_revoked`, нічого не списано. |
| `route` | Необов'язковий: `standard` (за замовчуванням) або `faster` — рішення без `processingDelayMs`. |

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

## `POST /payments/{id}/refund`

Повний refund успішного платежу провайдера (`{id}` — його id). Приймає й одразу відповідає, результат приходить webhook-ом.

```http
POST /payments/01a22d9c-2426-7210-b8b3-24802d274ad1/refund
Idempotency-Key: 01a2310e-6c1f-7b0a-9d4e-2b4f8c1e5a77
Content-Type: application/json

{ "merchantReference": "01a2310e-6c1f-7b0a-9d4e-2b4f8c1e5a77", "amount": 25.00, "currency": "USD" }
```

| Відповідь | Коли | Payment API трактує як |
|---|---|---|
| **202** + тіло refund-у (`status: pending`) | Прийнято. Повтор із тим самим ключем і тим самим вмістом — **202** з тим самим refund-ом і `Idempotent-Replayed: true` | `Processing` |
| **400** `payment_not_refundable` / `partial_refund_not_supported` / validation | Платіж не `succeeded`; сума ≠ сумі платежу; невалідний запит | Визначена відмова: `Failed` |
| **404** | Платежу немає | Визначена відмова: `Failed` |
| **409** `already_refunded` або «ключ уже використано» | У платежу вже є refund під іншим ключем; ключ використано для іншого refund-у | Немає визначеної відповіді: `Unknown`, далі reconciliation |

- Не більше одного refund-у на платіж (унікальний індекс), лише повна сума.
- Ті самі симуляції збоїв, що й для `POST /payments` (лічильники «наступні N» спільні).
- Payment API надсилає `Idempotency-Key = merchantReference = refund.id`, однакові для всіх повторів.
- Обробка асинхронна (`processingDelayMs`), refund успішного платежу завжди вдається.

## `GET /refunds?merchantReference=…`

Список refund-ів за id refund-у мерчанта, найстаріші першими (reconciliation refund-ів). `status`: `pending` → `succeeded`.

## `POST /mandates`, `POST /mandates/{id}/revoke`, `GET /mandates/{id}`, `GET /mandates?merchantReference=…`

Direct-debit mandate (фаза 6b, [ADR 0015](../adr/0015-mandates.md)). Реєстрація синхронна: відповідь остаточна, webhook-а немає.

```http
POST /mandates
Idempotency-Key: 01a2310e-6c1f-7b0a-9d4e-2b4f8c1e5a77
Content-Type: application/json

{ "merchantReference": "01a2310e-6c1f-7b0a-9d4e-2b4f8c1e5a77", "accountLast4": "6789" }
```

| Відповідь | Коли |
|---|---|
| **201** + `Location: /mandates/{id}`, тіло `{ id, merchantReference, accountLast4, status: "active", createdAt, revokedAt }` | Зареєстровано. Повтор із тим самим ключем і вмістом — 201 з тим самим mandate і `Idempotent-Replayed: true` |
| **400** `account_rejected` | Рахунок, що закінчується на `0013`, банк відхиляє (детерміноване правило, як `.13` для платежів) |
| **400** validation | `merchantReference` відсутній або довший за 100 символів; `accountLast4` — не 4 цифри |
| **409** | Ключ уже використано з іншим вмістом |

- `POST /mandates/{id}/revoke` без тіла: **200** з mandate у стані `revoked`, також повторно; **404** — mandate немає.
- Ті самі симуляції збоїв, що й для `POST /payments` (`failNextRequests`, `timeoutNextRequests` тощо).
- Payment API надсилає `Idempotency-Key = merchantReference = mandate.id`.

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

## Webhook-и до Payment API

На кожен платіж провайдер надсилає дві **події** на `POST {Simulation:WebhookUrl}` (за замовчуванням `http://localhost:5080/api/webhooks/provider`): спершу `payment.processing`, потім рішення.

```json
{
  "eventId": "01a22d9c24267210b8b324802d274ad1:payment.succeeded",
  "type": "payment.succeeded",
  "occurredAt": "2026-11-30T17:58:58.52+00:00",
  "providerPaymentId": "01a22d9c-2426-7210-b8b3-24802d274ad1",
  "merchantReference": "01a22d9c-23ae-7f1e-84fb-f0e4a1fc673b",
  "declineReason": null
}
```

- `type`: `payment.processing`, `payment.succeeded`, `payment.declined` (з `declineReason`).
- **`eventId` стабільний**: повторна доставка тієї самої події має той самий id. Саме так мерчант розпізнає дублікат.
- Доставка at-least-once. Симуляції: `duplicateWebhooks` — кожна подія надсилається ще N разів; `outOfOrderWebhooks` — рішення приходить раніше за `payment.processing`.

Payment API відповідає:

- **204** — подію спожито: застосовано, дублікат або відкинуто машиною станів (ADR 0006);
- **404** — платежу немає (подію не спожито, її можна доставити пізніше);
- **400** — невалідна подія.

Провайдер робить одну спробу доставки кожної копії, без підпису. Недоставлені події повторно відправляються після перезапуску провайдера.

**Refund-и.** Подія `refund.succeeded`: `eventId = {providerRefundId:N}:refund.succeeded`, `merchantReference` — id refund-у мерчанта, `providerPaymentId` — платіж провайдера, `providerRefundId` — refund провайдера. Подія одна (без `processing`), `duplicateWebhooks` діє й на неї.

**Trace (ADR 0010).** Провайдер зберігає W3C `traceparent` вхідного запиту разом із платежем чи refund-ом і продовжує цей trace під час обробки. Тому webhook приходить до мерчанта з `traceparent` того самого trace.
