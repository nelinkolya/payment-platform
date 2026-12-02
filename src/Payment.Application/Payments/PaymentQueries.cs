using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Payment.Application.Abstractions;
using Payment.Application.Common;
using Payment.Application.Persistence;
using Payment.Application.Persistence.Configurations;
using Payment.Domain.Payments;
using Payment.Domain.Refunds;

namespace Payment.Application.Payments;

public sealed record PaymentDetails(
    Guid Id,
    PaymentStatus Status,
    decimal Amount,
    string Currency,
    int ObligationId,
    string ObligationReference,
    int CustomerId,
    string CustomerName,
    string CreatedBy,
    string? ProviderPaymentId,
    string? FailureReason,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    RefundSummary? Refund,
    Guid? InstalmentId = null,
    bool Faster = false
);

/// <summary>The payment's latest refund, if any (ADR 0009).</summary>
public sealed record RefundSummary(Guid Id, RefundStatus Status, string? FailureReason);

/// <param name="Search">
/// A transaction number (our payment id or the provider's payment id), a whole obligation reference, or a
/// customer name fragment.
/// </param>
public sealed record ListPaymentsQuery(PaymentStatus? Status, int? Page, int? PageSize, string? Search = null);

/// <param name="Cursor">Opaque: the <c>NextCursor</c> of the previous slice; null for the first one.</param>
public sealed record ScrollPaymentsQuery(PaymentStatus? Status, string? Search, string? Cursor, int? PageSize);

/// <summary>A slice of a keyset-paginated list (ADR 0012). No total: counting a million rows is the expensive part.</summary>
/// <param name="NextCursor">Pass it back to get the next slice; null when this is the last one.</param>
public sealed record CursorPage<T>(IReadOnlyList<T> Items, string? NextCursor);

/// <summary>Totals for the dashboard's stats row (spec §4, "Statistics"): what came in, what is open, what failed.</summary>
/// <param name="CollectedAmount">Succeeded payments minus succeeded refunds.</param>
/// <param name="RefundsInFlight">Refunds still waiting for the provider: the collected total will change.</param>
public sealed record PaymentStats(
    decimal CollectedAmount,
    int SucceededCount,
    decimal PendingAmount,
    int PendingCount,
    decimal FailedAmount,
    int FailedCount,
    decimal RefundedAmount,
    int RefundsInFlight
);

/// <summary>Read side of payments, always scoped to the calling partner.</summary>
public sealed class SearchOptions
{
    public const string SectionName = "Search";

    /// <summary>
    /// Up to this many matching customers a name search starts from the customers; above it, from the payments
    /// (measured on 1M payments: "mary hill" vs "a", docs/scenarios/large-lists.md).
    /// </summary>
    public int SelectiveCustomers { get; set; } = 1_000;
}

public sealed class PaymentQueries(
    PaymentsDbContext db,
    ICurrentIdentity identity,
    PaymentStatistics statistics,
    IOptions<SearchOptions> searchOptions
)
{
    public async Task<PagedResult<PaymentDetails>> ListAsync(
        ListPaymentsQuery query,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(query);
        var (page, pageSize) = Paging.Normalize(query.Page, query.PageSize);

        var payments = db.Payments.AsNoTracking().Where(p => p.PartnerId == identity.PartnerId);
        if (query.Status is { } status)
        {
            payments = payments.Where(p => p.Status == status);
        }

        payments = await ApplySearchAsync(payments, query.Search, cancellationToken);

        var total = await payments.CountAsync(cancellationToken);

        // OFFSET/FETCH: SQL Server still reads every skipped row, so a deep page costs as much as all pages before
        // it (docs/scenarios/large-lists.md). Kept for numbered pages; long lists use ScrollAsync (keyset).
        // Id is the unique tie-breaker that makes the order stable.
        var items = await Project(
                db,
                payments
                    .OrderByDescending(p => p.CreatedAt)
                    .ThenByDescending(p => p.Id)
                    .Skip((page - 1) * pageSize)
                    .Take(pageSize)
            )
            .ToListAsync(cancellationToken);

        return new PagedResult<PaymentDetails>(items.Select(Map).ToList(), page, pageSize, total);
    }

    /// <summary>
    /// Keyset pagination (ADR 0012): "the next 20 after this (CreatedAt, Id)", an index seek however deep the
    /// slice. Newest first, the same order as <see cref="ListAsync"/>, with Id as the unique tie-breaker.
    /// </summary>
    public async Task<CursorPage<PaymentDetails>> ScrollAsync(
        ScrollPaymentsQuery query,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(query);
        var (_, pageSize) = Paging.Normalize(1, query.PageSize);
        PaymentCursor? after = query.Cursor is null ? null : PaymentCursor.Decode(query.Cursor);

        var payments = db.Payments.AsNoTracking().Where(p => p.PartnerId == identity.PartnerId);
        if (query.Status is { } status)
        {
            payments = payments.Where(p => p.Status == status);
        }

        payments = await ApplySearchAsync(payments, query.Search, cancellationToken);
        if (after is { } cursor)
        {
            payments = payments.Where(p =>
                p.CreatedAt < cursor.CreatedAt || (p.CreatedAt == cursor.CreatedAt && p.Id.CompareTo(cursor.Id) < 0)
            );
        }

        // One more than asked: whether there is a next slice, without counting.
        var rows = await Project(
                db,
                payments.OrderByDescending(p => p.CreatedAt).ThenByDescending(p => p.Id).Take(pageSize + 1)
            )
            .ToListAsync(cancellationToken);

        var items = rows.Take(pageSize).Select(Map).ToList();
        var next = rows.Count > pageSize ? PaymentCursor.Encode(items[^1].CreatedAt, items[^1].Id) : null;
        return new CursorPage<PaymentDetails>(items, next);
    }

    /// <summary>The partner's totals by status, in one grouped query each (not by loading payments).</summary>
    public async Task<PaymentStats> GetStatsAsync(CancellationToken cancellationToken)
    {
        var byStatus = await statistics.PaymentTotalsAsync(identity.PartnerId, cancellationToken);
        var refunds = await statistics.RefundTotalsAsync(identity.PartnerId, cancellationToken);

        StatusTotal Of(IEnumerable<StatusTotal> rows, params string[] statuses) =>
            rows.Where(r => statuses.Contains(r.Status))
                .Aggregate(new StatusTotal("", 0, 0m), (a, r) =>
                    new StatusTotal("", a.Count + r.Count, a.Total + r.Total)
                );

        var succeeded = Of(byStatus, nameof(PaymentStatus.Succeeded));
        var pending = Of(
            byStatus,
            nameof(PaymentStatus.Reserved),
            nameof(PaymentStatus.Processing),
            nameof(PaymentStatus.Unknown)
        );
        var failed = Of(byStatus, nameof(PaymentStatus.Failed));
        var refunded = Of(refunds, nameof(RefundStatus.Succeeded));
        var refundsInFlight = Of(
            refunds,
            nameof(RefundStatus.Requested),
            nameof(RefundStatus.Processing),
            nameof(RefundStatus.Unknown)
        );

        return new PaymentStats(
            succeeded.Total - refunded.Total,
            succeeded.Count,
            pending.Total,
            pending.Count,
            failed.Total,
            failed.Count,
            refunded.Total,
            refundsInFlight.Count
        );
    }

    /// <summary>
    /// A transaction number (our payment id, or the provider's) matches exactly; so does an obligation's
    /// reference (case-insensitively), finding that obligation's payments; anything else is a customer name
    /// fragment (LIKE, with the user's % and _ taken literally).
    /// </summary>
    /// <remarks>
    /// Shaped for a large table (docs/scenarios/large-lists.md). A name search first finds the partner's
    /// matching customers (a small table; LIKE '%x%' cannot use an index, so it must not run once per payment),
    /// then their payments through the obligation index; no matching customer, no payment query at all. A
    /// transaction number is two index seeks (primary key; (PartnerId, ProviderPaymentId)) rather than one OR
    /// that scans. An obligation reference is one seek on the unique (PartnerId, Reference) index, then the
    /// payments through the obligation index; a term that is no reference falls through to the name search.
    /// </remarks>
    private async Task<IQueryable<CustomerPayment>> ApplySearchAsync(
        IQueryable<CustomerPayment> payments,
        string? search,
        CancellationToken cancellationToken
    )
    {
        var term = search?.Trim();
        if (string.IsNullOrEmpty(term))
        {
            return payments;
        }

        if (term.Length > MaxSearchLength)
        {
            throw new RequestValidationException(
                new Dictionary<string, string[]> { ["search"] = [$"At most {MaxSearchLength} characters."] }
            );
        }

        if (Guid.TryParse(term, out var id))
        {
            var text = id.ToString("D");
            return payments.Where(p => p.Id == id).Union(payments.Where(p => p.ProviderPaymentId == text));
        }

        var partnerId = identity.PartnerId;
        if (term.Length <= ObligationConfiguration.ReferenceMaxLength)
        {
            // Case-insensitive through the column's collation (the database default, CI): the same rule the
            // unique (PartnerId, Reference) index uses, so at most one obligation of the partner matches.
            var obligationIds = await db
                .Obligations.Where(o => o.PartnerId == partnerId && o.Reference == term)
                .Select(o => o.Id)
                .ToListAsync(cancellationToken);
            if (obligationIds is [var obligationId])
            {
                return payments.Where(p => p.ObligationId == obligationId);
            }
        }

        var pattern = "%" + EscapeLike(term) + "%";
        var matching = db.Customers.Where(c =>
            c.PartnerId == partnerId && EF.Functions.Like(c.FullName, pattern, @"\")
        );

        // Which plan is cheap depends on how many customers match, and SQL Server cannot know that from a
        // LIKE '%…%' estimate (docs/scenarios/large-lists.md). So ask first: a scan of the small customers table,
        // bounded by the threshold.
        var selective = searchOptions.Value.SelectiveCustomers;
        var customerIds = await matching.Select(c => c.Id).Take(selective + 1).ToListAsync(cancellationToken);
        if (customerIds.Count == 0)
        {
            return payments.Where(_ => false); // nobody matches: no payment query at all
        }

        if (customerIds.Count <= selective)
        {
            // A rare term: start from these customers' obligations, then their payments (index on ObligationId).
            return payments.Where(p =>
                db.Obligations.Any(o => o.Id == p.ObligationId && customerIds.Contains(o.CustomerId))
            );
        }

        // A common term: most payments match, so walking the payments in list order and checking each one
        // stops after a page; the same subquery inside SQL lets the optimizer do exactly that.
        return payments.Where(p =>
            db.Obligations.Any(o => o.Id == p.ObligationId && matching.Any(c => c.Id == o.CustomerId))
        );
    }

    public const int MaxSearchLength = 100;

    private static string EscapeLike(string value) =>
        value
            .Replace(@"\", @"\\", StringComparison.Ordinal)
            .Replace("%", @"\%", StringComparison.Ordinal)
            .Replace("_", @"\_", StringComparison.Ordinal)
            .Replace("[", @"\[", StringComparison.Ordinal);

    public async Task<PaymentDetails> GetAsync(Guid id, CancellationToken cancellationToken) =>
        await GetDetailsAsync(db, identity.PartnerId, id, cancellationToken)
        ?? throw new NotFoundException($"Payment {id} was not found.");

    internal static async Task<PaymentDetails?> GetDetailsAsync(
        PaymentsDbContext db,
        int partnerId,
        Guid id,
        CancellationToken cancellationToken
    )
    {
        var row = await Project(db, db.Payments.AsNoTracking().Where(p => p.Id == id && p.PartnerId == partnerId))
            .SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : Map(row);
    }

    private static IQueryable<Row> Project(PaymentsDbContext db, IQueryable<CustomerPayment> payments) =>
        from p in payments
        join o in db.Obligations on p.ObligationId equals o.Id
        join c in db.Customers on o.CustomerId equals c.Id
        join op in db.Operators on p.CreatedByOperatorId equals op.Id
        select new Row(
            p,
            o.Reference,
            c.Id,
            c.FullName,
            op.Code,
            // The live refund if there is one (at most one), otherwise the latest failed one: a tie on
            // CreatedAt can never hide a live refund behind a failed one.
            db.Refunds.Where(r => r.PaymentId == p.Id)
                .OrderBy(r => r.Status == RefundStatus.Failed ? 1 : 0)
                .ThenByDescending(r => r.CreatedAt)
                .Select(r => new RefundSummary(r.Id, r.Status, r.FailureReason))
                .FirstOrDefault()
        );

    // Money is a value-converted type: EF materializes it, but cannot translate p.Amount.Amount,
    // so the decimal is taken after materialization.
    private static PaymentDetails Map(Row row) =>
        new(
            row.Payment.Id,
            row.Payment.Status,
            row.Payment.Amount.Amount,
            row.Payment.Currency,
            row.Payment.ObligationId,
            row.ObligationReference,
            row.CustomerId,
            row.CustomerName,
            row.OperatorCode,
            row.Payment.ProviderPaymentId,
            row.Payment.FailureReason,
            row.Payment.CreatedAt,
            row.Payment.UpdatedAt,
            row.Refund,
            row.Payment.InstalmentId,
            row.Payment.Faster
        );

    private sealed record Row(
        CustomerPayment Payment,
        string ObligationReference,
        int CustomerId,
        string CustomerName,
        string OperatorCode,
        RefundSummary? Refund
    );
}
