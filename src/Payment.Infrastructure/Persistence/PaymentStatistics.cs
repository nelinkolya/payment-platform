using Microsoft.EntityFrameworkCore;
using Payment.Application.Abstractions;

namespace Payment.Infrastructure.Persistence;

/// <summary>SQL Server GROUP BY totals for the dashboard's stats row.</summary>
internal sealed class PaymentStatistics(PaymentsDbContext db) : IPaymentStatistics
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
