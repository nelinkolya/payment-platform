using Microsoft.EntityFrameworkCore;
using Payment.Domain.Payments;
using Payment.Infrastructure.Persistence;

namespace Payment.TestInfrastructure;

/// <summary>An obligation's balance next to what its payments say it should be (spec §3).</summary>
public sealed record BalanceSnapshot(
    decimal Principal,
    decimal Outstanding,
    decimal Reserved,
    int PaymentCount,
    decimal InFlightSum,
    decimal SucceededSum
)
{
    /// <summary>Reserved must equal the sum of payments without a final result.</summary>
    public bool ReservedMatchesPayments => Reserved == InFlightSum;

    /// <summary>Outstanding must equal principal minus everything that succeeded.</summary>
    public bool OutstandingMatchesPayments => Outstanding == Principal - SucceededSum;

    public bool IsConsistent =>
        ReservedMatchesPayments && OutstandingMatchesPayments && Reserved >= 0 && Reserved <= Outstanding;

    public static async Task<BalanceSnapshot> ReadAsync(
        PaymentsDbContext db,
        int obligationId,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(db);
        var obligation = await db.Obligations.AsNoTracking().SingleAsync(o => o.Id == obligationId, cancellationToken);
        var payments = await db
            .Payments.AsNoTracking()
            .Where(p => p.ObligationId == obligationId)
            .Select(p => new { p.Status, p.Amount })
            .ToListAsync(cancellationToken);

        return new BalanceSnapshot(
            obligation.PrincipalAmount.Amount,
            obligation.OutstandingAmount.Amount,
            obligation.ReservedAmount.Amount,
            payments.Count,
            payments.Where(p => !p.Status.IsFinal()).Sum(p => p.Amount.Amount),
            payments.Where(p => p.Status == PaymentStatus.Succeeded).Sum(p => p.Amount.Amount)
        );
    }
}
