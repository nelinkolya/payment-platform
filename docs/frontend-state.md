# Frontend: хто володіє яким станом

Правило: кожен шматок стану має **одного** власника. Server state ніколи не копіюється в client store, а стан, що має пережити перезавантаження чи посилання, живе в URL.

## Ownership

| Стан | Власник | Де в коді | Чому саме там |
|---|---|---|---|
| Список платежів, деталі платежу | TanStack Query cache | `features/payments/api.ts` | Це дані сервера: кешування, фонове оновлення, скасування запитів і повтори вже є в бібліотеці |
| Активні зобов'язання (для діалогу) | TanStack Query cache | `features/obligations/api.ts` | Те саме; інвалідуються після створення платежу, бо платіж змінює `Available` |
| Зобов'язання (список, одне зобов'язання) і його графік | TanStack Query cache (`obligationKeys.list/detail`, `scheduleKeys.detail` під `obligationKeys.all`) | `features/obligations/api.ts`, `features/schedules/api.ts` | Server state. `staleTime: 0` для сторінки зобов'язання: графік змінюється у фоні (успішний платіж його обрізає), тож відкриття сторінки завжди перепитує сервер. Поки частина в `Charging`, графік опитується кожні 5 с. Відповідь мутацій графіка: спершу `cancelQueries` (запит у дорозі не перезапише її старішим станом), потім `setQueryData` і `invalidateQueries` (відповідь повтору за ключем може бути старою) |
| Mandate зобов'язання | TanStack Query (`mandateKeys.detail` під `obligationKeys.all`), опитування кожні 2 с, поки `Pending` | `features/mandates/api.ts` | Реєстрація йде через outbox після запиту, тож стан доходить пізніше. Ключ форми — `useState(() => crypto.randomUUID())` |
| Версія, на якій ґрунтується редагування (If-Match) | `useState` у `EditInstalmentDialog` | `EditInstalmentDialog.tsx` | Версія на момент відкриття, а не з кешу: оновлення кешу не робить зміну «свіжою». Змінюється лише через «Save mine anyway» після 412 (ADR 0017) |
| Частина, відкрита в діалозі редагування | `useState` у `ScheduleSection` — лише id | `ScheduleSection.tsx` | Сама частина читається з кешу запиту. Частина, що вже не `Planned`, закриває діалог; поля, що мають початкове значення (у React Hook Form — «чисті»), слідують за оновленням разом із їхніми помилками (`reset` з `keepDirtyValues`, `clearErrors`), змінені оператором — лишаються |
| Поля форми графіка й редагування частини | React Hook Form | `CreateScheduleForm.tsx`, `EditInstalmentDialog.tsx` | Серверні коди (`not_a_business_day`, `schedule_exceeds_outstanding`…) мапляться на поля |
| `Idempotency-Key` графіка | `useState(() => crypto.randomUUID())` у `CreateScheduleForm` | `CreateScheduleForm.tsx` | Один ключ на форму; після невідомого результату форма заморожена, лишається «Retry» з тим самим ключем |
| Стан live-з'єднання (`connected`) | Zustand (`live/liveStore.ts`) | `useLiveUpdates.ts` | Client state: чи можна не опитувати. Підказка `changed` інвалідовує ключі; після reconnect — усі ключі партнера (ADR 0018) |
| Список партнерів і операторів | TanStack Query cache, `staleTime: Infinity` | `identity/useIdentities.ts` | Майже не змінюється, тому повторно не завантажується |
| Стан API (`/health/ready`) | TanStack Query, `refetchInterval` 15 с | `features/system/useApiHealth.ts` | Періодичне опитування — це server state |
| Налаштування й лічильники симуляції провайдера | TanStack Query (`['simulation']`, не партнерський), `refetchInterval` 2 с | `features/simulation/api.ts` | Глобальний server state провайдера; відповідь PUT/reset кладеться в кеш через `setQueryData` |
| Чернетка налаштувань симуляції | React Hook Form | `SimulationPage.tsx` | Дані з сервера замінюють чернетку лише поки форма не змінена (`isDirty`), щоб опитування не затирало введене |
| Обраний партнер і оператор | Zustand + `localStorage` | `identity/identityStore.ts` | Глобальний client state; потрібен поза React (fetch-обгортка додає заголовки) і має пережити перезавантаження |
| Текст у полі пошуку (поки користувач друкує) | `useState` у `SearchBox` | `SearchBox.tsx` | Локальний стан вводу. У URL потрапляє лише після паузи 300 мс (debounce), інакше кожне натискання давало б запит і запис в історії |
| Режим списку: сторінки чи «Scroll» (`?view=scroll`) | URL search params | `usePaymentFilters.ts` | Посилання відкриває той самий режим. Неактивний режим не завантажується |
| Довгий список (зрізи за курсором) | TanStack Query `useInfiniteQuery` (`paymentKeys.scroll`) | `usePaymentScroll`, `PaymentScrollList.tsx` | Server state; курсор — `pageParam`, а не стан компонента. Не опитується (фаза 7) |
| Позиція прокрутки й видиме вікно рядків | TanStack Virtual (DOM-елемент) | `PaymentScrollList.tsx` | Чистий UI-стан віртуалізатора; у React state не копіюється |
| Застосований пошук (`?q=`) | URL search params | `usePaymentFilters.ts` | Як і фільтр: посилання, reload, back/forward. Поле синхронізується з URL, коли той змінюється ззовні |
| Статистика Collected / Pending / Failed | TanStack Query (`paymentKeys.stats`), опитування, поки щось у дорозі | `usePaymentStats`, `StatsRow.tsx` | Server state, рахує база (`GROUP BY`); інвалідується після створення платежу, refund-у і фіналу платежу |
| Платіж, для якого відкрито діалог refund-у | `useState` (лише id) у `PaymentsPage` | `PaymentsPage.tsx` | Сам платіж лишається в кеші запиту, у state — тільки id |
| Ключі refund-ів із невідомим результатом | `useState` у `PaymentsPage` (мапа платіж → ключ) | `PaymentsPage.tsx` | Переживає закриття діалогу. Ігнорується, щойно рядок показує refund: спроба вже вирішена |
| Фільтр статусу, номер сторінки | URL search params | `features/payments/usePaymentFilters.ts` | Посилання можна передати, переживає reload, працюють back/forward. URL — єдине джерело правди, у `useState` не копіюється |
| Діалог відкрито / закрито | `useState` у `PaymentsPage` або `ObligationPage` | `PaymentsPage.tsx`, `ObligationPage.tsx` | Локальний UI-стан, нікому більше не потрібен. Зі сторінки зобов'язання діалог відкривається з `obligationId`: вибору зобов'язання немає |
| Поля форми, помилки валідації | React Hook Form | `CreatePaymentDialog.tsx` | Неконтрольовані інпути без перерендеру на кожен символ; серверні помилки (ProblemDetails) мапляться назад на поля |
| `Idempotency-Key` платежу | `useState(() => crypto.randomUUID())` у `CreatePaymentDialog` | `CreatePaymentDialog.tsx` | Один ключ на намір, стабільний між повторами |
| Запит із невідомим результатом (мережа, 5xx, 408, 429) разом із ключем | Zustand-стор у `sessionStorage`, окремий запис на кожного партнера, спільний для `PaymentsPage` і `ObligationPage` | `features/payments/pendingPayment.ts`, `PendingPaymentNotice.tsx` | Записується **до** відправки й очищується на визначеній відповіді, тож переживає закриття діалогу, перехід між сторінками і reload посеред запиту. Інакше той самий намір можна відправити вдруге з новим ключем. «Resume payment» відкриває заморожену форму з тим самим ключем. Запит іншого зобов'язання продовжується лише на його сторінці або в Payments. Запис знає свій ключ: відповідь на давніший запит не стирає й не замінює новіший, а новий запит не стартує, поки інший не вирішено. Запит, старший за 23 год, не відправляється (вік перевіряється в момент відправки): сервер тримає ключ 24 год, далі повтор створив би новий платіж |
| Стан мутації (відправляється / помилка) | TanStack Query `useMutation` | `useCreatePayment` | Життєвий цикл запиту — це server state |
| Платежі, які відстежуються до фіналу | `useState` у `PaymentsPage` + detail-запити | `usePaymentUntilFinal` | Локальний список id; самі статуси беруться з кешу detail-запитів |

## Query keys

Ключі будуються фабриками, і **партнер завжди входить у ключ**:

```ts
paymentKeys.all(partner)            // ['payments', 'acme']
paymentKeys.lists(partner)          // ['payments', 'acme', 'list']          ← префікс для invalidation
paymentKeys.list(partner, filters)  // ['payments', 'acme', 'list', {status, search, page, pageSize}]
paymentKeys.stats(partner)          // ['payments', 'acme', 'stats']
paymentKeys.detail(partner, id)     // ['payments', 'acme', 'detail', id]
obligationKeys.active(partner)      // ['obligations', 'acme', 'active']
obligationKeys.detail(partner, id)  // ['obligations', 'acme', 'detail', id]
scheduleKeys.detail(partner, id)    // ['obligations', 'acme', 'schedule', id] ← під obligationKeys.all: платіж інвалідує і графік
```

- Кожен партнер має свої записи в кеші, тож перемикання партнера ніколи не показує чужі дані.
- `placeholderData` при зміні фільтра чи сторінки показує попередню сторінку, але тільки того самого партнера (тест `never shows the previous partner's payments…`).

## Stale data та оновлення

| Механізм | Де | Навіщо |
|---|---|---|
| `staleTime: 30 s` за замовчуванням | `api/queryClient.ts` | Не перезапитувати при кожному монтуванні |
| `refetchOnWindowFocus` | там само | Повернувся у вкладку — бачиш свіжі дані |
| `refetchInterval` 10 с (`STATS_POLL_MS`), поки Pending > 0 або є refund у дорозі | `usePaymentStats` | Рідше, ніж список: агрегат читає індекс по всіх платежах партнера, а `Unknown` може висіти до reconciliation |
| Довгий список: не опитується і не перезапитується при фокусі вкладки | `usePaymentScroll` | Перезапит infinite query повторює всі завантажені зрізи. Після власних змін — `resetQueries` (з першого зрізу) |
| `refetchInterval` 2 с, поки на сторінці є незавершені платежі, **лише без live-з'єднання** | `usePayments` (і інші через `pollUnlessLive`) | З фази 7 зміни приходять SignalR-підказками; опитування — запасний шлях, поки з'єднання лежить |
| Відстеження нового платежу до фіналу | `usePaymentUntilFinal` | Список опитується лише тоді, коли в ньому є «живі» рядки. Платіж, прихований фільтром, інакше ніколи б не оновився |

## Invalidation після мутації

`useCreatePayment.onSuccess`:

1. Кладе відповідь сервера в detail-кеш: `setQueryData(paymentKeys.detail(...))`.
2. Інвалідує `paymentKeys.lists(partner)`, тобто всі сторінки й фільтри списку цього партнера.
3. Інвалідує `paymentKeys.stats(partner)`: змінився Pending.
4. Інвалідує `obligationKeys.all(partner)`, бо змінився `Available`.

Те саме для refund-у (`useRequestRefund`: списки, detail платежу, stats, зобов'язання) і для фіналу платежу (`usePaymentUntilFinal`: списки, stats і зобов'язання — фінал змінює баланс, а успіх обрізає графік). Зобов'язання після **успішного** refund-у інвалідує `useObligationsFollowRefunds`, коли опитування списку бачить refund у `Succeeded`.

Optimistic update не використовується: статус і баланс визначає сервер (резерв, відповідь провайдера), і вгадувати їх на клієнті означало б показувати неправду.

## Скасування (ADR 0011)

- `queryFn` передає `signal` у `fetch`. Запит, ключ якого більше ніхто не спостерігає (новий пошук, інша сторінка, unmount), TanStack Query скасовує, а сервер скасовує його SQL.
- Гонка відповідей неможлива за побудовою: відповідь старого пошуку потрапляє лише в запис кешу старого ключа.
- Мутації, що рухають гроші, `signal` не передають. Обрив з'єднання не скасовує платіж, а повтор іде з тим самим ключем.

## Помилки

- `apiRequest` перетворює ProblemDetails на `ApiError` із полями `status`, `code` і `fieldErrors`.
- Форма мапить `fieldErrors.amount` і код `insufficient_available_amount` на поле суми, а решту помилок показує як загальну помилку форми.
- Мережева помилка, 5xx, 408 і 429 під час створення платежу означають «результат невідомий», а не «не вийшло». Мутація один раз автоматично повторює запит з тим самим `Idempotency-Key`, далі форма пропонує лише «Retry» з тим самим ключем (фаза 3). Закриття діалогу ключ не губить. Інші 4xx — визначена відмова, не повторюються.
