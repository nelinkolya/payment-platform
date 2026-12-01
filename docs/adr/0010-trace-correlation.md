# ADR 0010: Correlation ID — W3C trace наскрізь через outbox, Hangfire і провайдера

- **Статус:** прийнято
- **Дата:** 2026-12-01
- **Сценарії:** [docs/scenarios/refunds.md](../scenarios/refunds.md#correlation-one-trace-for-one-payment)

## Контекст

З фази 4b історія одного платежу розірвана в часі й між процесами:

- запит створює платіж і outbox-повідомлення;
- провайдера викликає або той самий запит (inline), або воркер — секунди чи хвилини потому;
- провайдер обробляє платіж у фоні й шле webhook;
- reconciliation у Hangfire може дійти до платежу через годину.

Без спільного ідентифікатора ці частини в логах і трейсах не пов'язати. OpenTelemetry вже налаштований (ServiceDefaults), а ASP.NET Core і `HttpClient` самі передають W3C `traceparent` у межах одного запиту. Проте робота поза запитом починає новий trace.

## Рішення

1. **Correlation ID — це W3C trace id.** Окремого заголовка `X-Correlation-Id` немає: `traceparent` уже є стандартом. Його розуміють OpenTelemetry, Aspire Dashboard і HttpClient. До того ж ProblemDetails уже містить `traceId`.
2. **Trace зберігається поряд із роботою, що переживає запит.**
   - `OutboxMessage.TraceParent` — `Activity.Current.Id` запиту, що записав повідомлення.
   - `ProviderPayment.TraceParent` і `ProviderRefund.TraceParent` у mock provider — trace мерчанта з вхідного запиту.
3. **Робота продовжує збережений trace.**
   - **Dispatcher.** `PaymentTelemetry.StartContinuation` створює activity з батьком зі збереженого `traceparent`, тож HTTP-виклик провайдера несе оригінальний trace, навіть коли його робить воркер.
   - **Провайдер.** Обробка й webhook ідуть як дочірні activity збереженого trace, тому webhook повертається до нас у тому самому trace. ASP.NET Core продовжує його далі в inbox-обробнику.
   - **Reconciliation.** Кожен запуск має власний trace. Перевірка кожного платежу чи refund-у стає частиною trace цього платежу і має **link** на запуск. Так видно і всю історію платежу, і те, що зробив конкретний запуск.
4. **Свої `ActivitySource`** (`Payment.Application`, `MockPaymentProvider.Processing`) зареєстровано в ServiceDefaults. Без слухача `StartActivity` повертає `null`, тож код працює й без експорту.

## Відкинуті варіанти

- **Власний `X-Correlation-Id` у заголовках і логах.** Дублює `traceparent`, вимагає ручної передачі через кожен HTTP-виклик і не з'являється у трейсах.
- **Reconciliation як дочірня activity запуску (без зв'язку з платежем).** Тоді годинний запуск — один великий trace, а історія платежу губиться.
- **Reconciliation цілком у trace платежу (без link-а).** Тоді не видно, який саме запуск Hangfire це зробив.
- **Зберігати trace у `Payments`.** Для кожної відкладеної роботи вже є outbox-повідомлення. Друга копія trace в іншій таблиці нічого не додає.

## Наслідки

- В Aspire Dashboard (`OTEL_EXPORTER_OTLP_ENDPOINT`) один trace показує створення платежу, виклик провайдера (навіть із воркера), обробку в провайдері, webhook і inbox, а також перевірку reconciliation з link-ом на запуск.
- **Тести:**
  - `TraceCorrelationTests`: in-process fake provider записує trace кожного виклику;
  - `ProviderTraceTests`: справжній провайдер на Kestrel і приймач webhook-а, що записує отриманий `traceparent`.

  Обидва падають, якщо прибрати продовження trace (перевірено).
- Якщо клієнт API не надсилає `traceparent`, ASP.NET Core починає новий trace, і вже він стає correlation id платежу.
