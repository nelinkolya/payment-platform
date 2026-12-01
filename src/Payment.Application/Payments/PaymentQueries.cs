using Microsoft.EntityFrameworkCore;
using Payment.Application.Abstractions;
using Payment.Application.Common;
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
    RefundSummary? Refund
);

/// <summary>The payment's latest refund, if any (ADR 0009).</summary>
public sealed record RefundSummary(Guid Id, RefundStatus Status, string? FailureReason);

/// <param name="Search">
/// A customer name fragment, or a transaction number: our payment id or the provider's payment id.
/// </param>
public sealed record ListPaymentsQuery(PaymentStatus? Status, int? Page, int? PageSize, string? Search = null);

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
public sealed class PaymentQueries(IApplicationDbContext db, ICurrentIdentity identity, IPaymentStatistics statistics)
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

        payments = ApplySearch(payments, query.Search);

        var total = await payments.CountAsync(cancellationToken);

        // OFFSET/FETCH pagination; keyset pagination is compared in phase 5.
        // Id (UUIDv7) is the unique tie-breaker that makes the order stable.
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
    /// A transaction number (our payment id, or the provider's) matches exactly; anything else is a customer
    /// name fragment (LIKE, with the user's % and _ taken literally).
    /// </summary>
    private IQueryable<CustomerPayment> ApplySearch(IQueryable<CustomerPayment> payments, string? search)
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
            return payments.Where(p => p.Id == id || p.ProviderPaymentId == text);
        }

        var pattern = "%" + EscapeLike(term) + "%";
        return payments.Where(p =>
            p.ProviderPaymentId == term
            || db.Obligations.Any(o =>
                o.Id == p.ObligationId
                && db.Customers.Any(c => c.Id == o.CustomerId && EF.Functions.Like(c.FullName, pattern, @"\"))
            )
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
        IApplicationDbContext db,
        int partnerId,
        Guid id,
        CancellationToken cancellationToken
    )
    {
        var row = await Project(db, db.Payments.AsNoTracking().Where(p => p.Id == id && p.PartnerId == partnerId))
            .SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : Map(row);
    }

    private static IQueryable<Row> Project(IApplicationDbContext db, IQueryable<CustomerPayment> payments) =>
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
            row.Refund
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
