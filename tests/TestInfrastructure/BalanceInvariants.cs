using Microsoft.EntityFrameworkCore;
using Payment.Domain.Ledger;
using Payment.Domain.Payments;
using Payment.Domain.Refunds;
using Payment.Infrastructure.Persistence;

namespace Payment.TestInfrastructure;

/// <summary>An obligation's balance next to what its payments say it should be (spec §3).</summary>
public sealed record BalanceSnapshot(
    decimal Principal,
    decimal Outstanding,
    decimal Reserved,
    int PaymentCount,
    decimal InFlightSum,
    decimal SucceededSum,
    int SucceededCount,
    decimal LedgerSettledSum,
    int LedgerSettledCount,
    decimal RefundedSum = 0,
    int RefundedCount = 0,
    decimal LedgerCompensatedSum = 0,
    int LedgerCompensatedCount = 0
)
{
    /// <summary>Reserved must equal the sum of payments without a final result.</summary>
    public bool ReservedMatchesPayments => Reserved == InFlightSum;

    /// <summary>Outstanding must equal principal minus everything that succeeded, plus everything refunded.</summary>
    public bool OutstandingMatchesPayments => Outstanding == Principal - SucceededSum + RefundedSum;

    /// <summary>
    /// The ledger explains the debt: one settlement entry per succeeded payment, one compensation per succeeded
    /// refund, and principal minus settlements plus compensations is exactly what is outstanding (ADR 0008, 0009).
    /// </summary>
    public bool LedgerMatchesBalance =>
        LedgerSettledCount == SucceededCount
        && LedgerCompensatedCount == RefundedCount
        && Outstanding == Principal - LedgerSettledSum + LedgerCompensatedSum;

    public bool IsConsistent =>
        ReservedMatchesPayments
        && OutstandingMatchesPayments
        && LedgerMatchesBalance
        && Reserved >= 0
        && Reserved <= Outstanding;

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

        var entries = await db
            .LedgerEntries.AsNoTracking()
            .Where(e => e.ObligationId == obligationId)
            .Select(e => new { e.Type, e.Amount })
            .ToListAsync(cancellationToken);
        var ledger = entries.Where(e => e.Type == LedgerEntryType.PaymentSettled).Select(e => e.Amount).ToList();
        var compensations = entries
            .Where(e => e.Type == LedgerEntryType.RefundCompensation)
            .Select(e => e.Amount)
            .ToList();
        var refunded = await db
            .Refunds.AsNoTracking()
            .Where(r => r.ObligationId == obligationId && r.Status == RefundStatus.Succeeded)
            .Select(r => r.Amount)
            .ToListAsync(cancellationToken);

        return new BalanceSnapshot(
            obligation.PrincipalAmount.Amount,
            obligation.OutstandingAmount.Amount,
            obligation.ReservedAmount.Amount,
            payments.Count,
            payments.Where(p => !p.Status.IsFinal()).Sum(p => p.Amount.Amount),
            payments.Where(p => p.Status == PaymentStatus.Succeeded).Sum(p => p.Amount.Amount),
            payments.Count(p => p.Status == PaymentStatus.Succeeded),
            ledger.Sum(a => a.Amount),
            ledger.Count,
            refunded.Sum(a => a.Amount),
            refunded.Count,
            compensations.Sum(a => a.Amount),
            compensations.Count
        );
    }
}
