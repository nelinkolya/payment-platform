using Microsoft.EntityFrameworkCore;

namespace Payment.Application.Persistence;

/// <summary>Count and sum of amounts for one status.</summary>
public sealed record StatusTotal(string Status, int Count, decimal Total);

/// <summary>
/// Grouped totals computed by the database (GROUP BY), never by loading rows: the dashboard's stats row must
/// stay cheap on a table of a million payments (phase 5b).
/// </summary>
public sealed class PaymentStatistics(PaymentsDbContext db)
{
    public async Task<IReadOnlyList<StatusTotal>> PaymentTotalsAsync(
        int partnerId,
        CancellationToken cancellationToken
    ) =>
        await db
            .Database.SqlQuery<StatusTotal>(
                $"""
                SELECT Status, COUNT(*) AS [Count], COALESCE(SUM(Amount), 0) AS Total
                FROM dbo.Payments
                WHERE PartnerId = {partnerId}
                GROUP BY Status
                """
            )
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<StatusTotal>> RefundTotalsAsync(
        int partnerId,
        CancellationToken cancellationToken
    ) =>
        await db
            .Database.SqlQuery<StatusTotal>(
                $"""
                SELECT Status, COUNT(*) AS [Count], COALESCE(SUM(Amount), 0) AS Total
                FROM dbo.Refunds
                WHERE PartnerId = {partnerId}
                GROUP BY Status
                """
            )
            .ToListAsync(cancellationToken);
}
