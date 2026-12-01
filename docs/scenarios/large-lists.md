# Large lists: a million payments

Phase 5b. Decision: [ADR 0012](../adr/0012-large-lists.md).

## Setup

`tools/Payment.LargeDataset` fills a separate database. The dev `PaymentDb` and the tests stay small, and the tool refuses any database whose name doesn't end in `Large`.

```bash
dotnet run --project tools/Payment.LargeDataset -- seed    --connection "<…;Database=PaymentDbLarge;…>" --payments 1000000
dotnet run --project tools/Payment.LargeDataset -- measure --connection "<…>" --out report.md
dotnet run --project tools/Payment.LargeDataset -- reset   --connection "<…>"
```

- **Data:** 1,000,000 payments (90 % of them for one partner, `acme`), 20,000 customers, 100,000 obligations, spread over two years. Statuses are about 80 % Succeeded, 10 % Failed and the rest in flight. Ids are UUIDv7 taken from each payment's own `CreatedAt`, as the domain makes them. Seeding takes about 30 s with `SqlBulkCopy`.
- **Not for money tests:** balances are not reconciled with the payments, so the ledger invariants don't hold in this database.
- **What `measure` measures:** it runs the application's own query code (`PaymentQueries`, built with the same `AddInfrastructure`/`AddApplication` as the API) against SQL Server 2022 on the dev Docker host. For each scenario it reports:
  - **logical reads**, the stable number. It is read from `sys.dm_exec_sessions` around each connection use: `SET STATISTICS IO` messages trailing a result set read through an async reader are dropped by SqlClient, and EF reads exactly that way;
  - the **median wall time** of five warm runs over the LAN;
  - the **rows** returned.

## Results (partner `acme`, ~900,000 payments)

| Scenario | Before: ms | Before: logical reads | After: ms | After: logical reads |
|---|---:|---:|---:|---:|
| Page 1 (OFFSET 0), with total | 25.6 | 8,796 | 19.5 | 8,108 |
| Page 1,001 (OFFSET 20,000) | 78.2 | 72,696 | 71.1 | 72,071 |
| Page 25,001 (OFFSET 500,000) | 1,225 | 1,607,019 | 1,233 | 1,606,394 |
| **Keyset**: first slice | — | — | 3.4 | 237 |
| **Keyset**: after row 20,000 | — | — | 4.6 | 240 |
| **Keyset**: after row 500,000 | — | — | 3.9 | 240 |
| Status Failed, page 1 | 29.2 | 1,303 | 13.1 | 915 |
| Status Failed, page 2,001 (OFFSET 40,000) | 128.5 | 129,222 | 110.4 | 128,666 |
| **Keyset**: status Failed, after row 40,000 | — | — | 3.9 | 240 |
| Search "zzz" (no match) | **6,155** | **11,899,705** | 20.1 | 312 |
| Search "mary hill" (a few customers), page 1 | — | — | 26.3 | 4,238 |
| **Keyset**: search "mary hill", first slice | — | — | 22.5 | 2,388 |
| Search "lopez" (~450 customers), page 1 | 433 | 4,533,927 | 144 | 20,727 |
| **Keyset**: search "lopez", first slice | — | — | 27.4 | 3,884 |
| Search "a" (most customers), page 1 | — | — | 142 | 17,119 |
| **Keyset**: search "a", first slice | — | — | 5.8 | 372 |
| Search by our payment id | 54.8 | 66,989 | 5.2 | 21 |
| Search by the provider's id | 55.5 | 66,989 | 5.2 | 27 |
| Stats row (GROUP BY) | 26.1 | 33,491 | 25.8 | 7,881 |

"After row N" is OFFSET N, the same depth as page N / 20 + 1.

### What the numbers say

- **OFFSET costs as much as everything it skips.** Page 25,000 reads 1.6 million pages to throw away 500,000 rows, and an index can't change that: OFFSET is in the "before" and "after" columns alike, because it can only be replaced, not tuned.
- **Keyset is flat.** "The next 20 after (CreatedAt, Id)" is an index seek on `(PartnerId, CreatedAt DESC, Id DESC)`, about 240 reads at any depth.
  - With a status filter, the `(PartnerId, Status, CreatedAt)` index serves the seek. The clustered key `Id` rides along in every non-clustered index, so it works as the tie-breaker for free.
  - The tie-breaker is required: `PaymentScrollTests` walks a list where eight payments share one `CreatedAt`, and without `Id` in the cursor the walk skips rows (checked by hand).
- **The total is the hidden cost.** Of page 1's 8,108 reads, almost all are the `COUNT(*)` over the partner's 900,000 rows; the 20 rows themselves cost about 240. That is why the keyset endpoint returns no total.
- **Search by name was the worst query in the app.** The old shape was `ProviderPaymentId = @term OR EXISTS(... Customers ... LIKE '%x%')`. The `OR` stopped SQL Server from turning the `EXISTS` into a join, so a leading-wildcard `LIKE` ran for each of the 900,000 payments, twice (count and page). A term with no match had no early exit at all: 12 million reads, 6 s.
- **Which plan is cheap depends on how many customers match, and the optimizer can't know that up front.** Each single plan lost somewhere:
  - **Customers first** (their ids passed as a list parameter). Fine for "zzz", "mary hill" and "lopez". But for "a", most of the partner's 18,000 customers match: 5.5 million reads for the page and 2.8 million even for one keyset slice. SQL Server gives a list parameter a small fixed estimate, so it always starts from the customers.
  - **The customer subquery left inside SQL.** Fine for "a": the optimizer walks the payments in list order and stops after a page. But for "zzz" it still walks: 7.7 million reads to find nothing. A `LIKE '%zzz%'` estimate can't promise zero rows.
- **So the search asks first.** It runs a bounded read of the small customers table (`Take(limit + 1)`, about 150 reads), then picks a plan:
  - nobody matches: no payment query at all;
  - up to `Search:SelectiveCustomers` (1,000) match: customers first;
  - more match: the subquery, in list order.

  Both shapes run through the same search test suite: `PaymentSearchCommonTermTests` runs it with the limit at 0. The review asked for the broad term to be measured, and that is how this was found.
- **A transaction number** was one `OR` across the primary key and an unindexed column, so it scanned. Now it is two seeks, one on the primary key and one on a filtered `(PartnerId, ProviderPaymentId)`, combined with `UNION`.
- **Stats:** `(PartnerId, Status) INCLUDE (Amount)` lets the `GROUP BY` read the narrow index instead of the table, with 4× fewer reads. It still touches every partner row. An indexed view would make it constant, at the price of locking on every payment write, so it is not done here. Instead the stats row polls every 10 s, not 2 s, because one stuck `Unknown` payment could otherwise keep every dashboard aggregating forever.

## The browser side

| Approach | DOM | Measured by |
|---|---|---|
| Numbered pages (20 rows) | ~20 rows | — |
| Infinite list without virtualization | grows by 100 rows per slice: 10,000 loaded → 10,000 rows × 6 elements in the DOM | (not built: it is the thing to avoid) |
| Infinite list, TanStack Virtual | the rows in view + 8 above and below: **≤ 26 rows** whether 100 or 200 are loaded | `PaymentScrollList.test.tsx` |
| Appending a slice, rows `memo` | rows already on screen don't re-render; only the few newly in range do | `PaymentScrollList.test.tsx` (fails without `memo`, checked) |
| A slice fails (500, network) | the loaded rows stay; the marker row says why and offers Retry; **one** request, not a loop | `PaymentScrollList.test.tsx` (fails without the guard, checked) |
| Own change (new payment, refund, a payment becoming final) | the list restarts from its first slice: one request, not a refetch of every loaded slice | `PaymentScrollList.test.tsx` (fails without the reset, checked) |

- **Fetching.** The Scroll view is a TanStack `useInfiniteQuery` over `/api/payments/scroll`. The next slice of 100 is requested when the last loaded rows come into view.
- **Filters.** Search and status work as on numbered pages: they are part of the query key and live in the URL (`?view=scroll&q=…`).
- **No duplicate queries.** The paged query is disabled while the Scroll view is shown, so no `COUNT` runs for a view that doesn't display it.
- **Not polled, not refetched on window focus.** Refetching an infinite query refetches every loaded slice. Live updates of long lists come with SignalR in phase 7.
- **Found in review.** When a next slice failed, the effect that loads more saw the user still at the end and asked again, forever (two requests per round with `retry: 1`). And the error replaced the whole list. The scroll list also missed the invalidations of the user's own changes, because its key is a sibling of the paged `lists` key.

## Interview version

> I seeded a million payments into a separate database and measured the app's own queries, counting logical reads rather than milliseconds because they don't depend on the network.
>
> Three findings. First, OFFSET pagination costs as much as everything it skips: page 25,000 read 1.6 million pages. No index fixes that, so long lists use keyset pagination, "the next 20 after this CreatedAt and Id". That costs 240 reads at any depth, and the Id tie-breaker is essential: I have a test where equal timestamps would otherwise skip rows. Second, the total count is often the expensive part of a page, so the keyset endpoint doesn't return one. Third, our search-by-name evaluated a leading-wildcard LIKE once per payment. A search with no match read 12 million pages and took 6 seconds. Finding the matching customers first brought it to 312 reads.
>
> On the client, the long list is an infinite query plus TanStack Virtual, so the DOM holds about 26 rows whether a hundred or ten thousand are loaded. Rows are memoized, and there's a test that fails without the memo: appending a slice doesn't re-render the rows already on screen.
