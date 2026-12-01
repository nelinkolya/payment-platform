# ADR 0001: Modular monolith і окремий mock provider

- **Статус:** прийнято; шари всередині Payment Management спрощено в [ADR 0013](0013-simplified-application-structure.md)
- **Дата:** 2026-11-30

## Контекст

Проєкт навчальний, працює лише локально, розробник один. Треба досліджувати concurrency, idempotency, outbox/inbox і reconciliation. Для цього потрібна справжня мережева межа з провайдером, але без накладних витрат мікросервісів усередині застосунку.

## Рішення

- **Payment Management** — один процес (ASP.NET Core) з шарами `Domain → Application → Infrastructure → Api`. Залежності йдуть лише всередину: Domain ні від чого не залежить, Api — composition root.
- **MockPaymentProvider** — окремий процес зі своєю базою (`ProviderDb`). Спілкування лише через HTTP (запити до провайдера, webhooks від нього).
- **Hangfire** працює в процесі API (фаза 4), сховище — окрема база `HangfireDb`.
- Один контейнер SQL Server з трьома базами. Сервіс ніколи не читає й не пише таблиці чужої бази.
- Спільний для всіх сервісів код (OpenTelemetry, health checks, ProblemDetails) — у `Payment.ServiceDefaults`. Він не містить бізнес-логіки.

## Наслідки

- Межа з провайдером справжня: timeouts, повтори, втрачені відповіді й out-of-order webhooks відтворюються чесно.
- Усередині застосунку транзакції локальні: резерв + Payment + outbox записуються атомарно без distributed transactions.
- Якщо модуль колись треба буде винести, межі вже проведені шарами й окремими базами.
- Масштабування кількох інстансів API досліджуємо лише точково (обмеження `SemaphoreSlim` у фазі 2), без балансувальника.
