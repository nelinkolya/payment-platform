using Microsoft.EntityFrameworkCore;
using Payment.Application.Common;
using Payment.Application.Notifications;
using Payment.Application.Persistence;
using Payment.Domain.Refunds;

namespace Payment.Application.Refunds;

/// <summary>
/// Applies a refund's final result to the refund, its obligation and the ledger: the refund counterpart of
/// <see cref="Payments.PaymentCompletion"/>, with the same locking (ADR 0004) and the same single transaction for
/// balance, status and ledger entry (ADR 0008). Every path that finalises a refund comes here: the provider's
/// webhook, reconciliation (through the same inbox handler, or "not found") and an outright refusal.
/// </summary>
public sealed class RefundCompletion(PaymentsDbContext db, ObligationBalances balances, TimeProvider time)
{
    /// <returns>False when the refund was already final (nothing changed).</returns>
    public async Task<bool> CompleteAsync(
        Guid refundId,
        bool succeeded,
        string? providerRefundId,
        string? failureReason,
        CancellationToken cancellationToken
    )
    {
        db.ChangeTracker.Clear();

        var obligationId = await db
            .Refunds.AsNoTracking()
            .Where(r => r.Id == refundId)
            .Select(r => (int?)r.ObligationId)
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException($"Refund {refundId} was not found.");

        // Joins the caller's transaction if there is one (the webhook inbox), otherwise owns its own.
        var ownTransaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;
        await using var _ = ownTransaction;

        var obligation = await balances.LockAsync(obligationId, cancellationToken)
            ?? throw new InvalidOperationException($"Obligation {obligationId} of refund {refundId} is missing.");

        // Read after the lock is held: the latest committed status, not one from before a concurrent completion.
        var refund = await db.Refunds.SingleAsync(r => r.Id == refundId, cancellationToken);
        var result = refund.Complete(obligation, succeeded, providerRefundId, failureReason, time.GetUtcNow());

        if (result.Changed)
        {
            if (result.LedgerEntry is { } entry)
            {
                db.LedgerEntries.Add(entry);
            }

            Notifications.Notifications.Add(
                db,
                obligation.PartnerId,
                ChangeKinds.Payments | ChangeKinds.Obligations,
                time.GetUtcNow()
            );

            await db.SaveChangesAsync(cancellationToken);
        }

        if (ownTransaction is not null)
        {
            await ownTransaction.CommitAsync(CancellationToken.None);
        }

        return result.Changed;
    }
}
