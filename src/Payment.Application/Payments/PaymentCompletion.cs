using Microsoft.EntityFrameworkCore;
using Payment.Application.Abstractions;
using Payment.Application.Common;

namespace Payment.Application.Payments;

/// <summary>
/// Applies a payment's final result to the payment and its obligation, safely under concurrency.
/// Used by the provider webhook and by an outright provider rejection.
/// </summary>
/// <remarks>
/// One transaction: lock the obligation (UPDLOCK), read the payment fresh, let the domain decide
/// (<c>CustomerPayment.Complete</c> ignores an already final payment), save. Concurrent completions of
/// payments of the same obligation queue on that lock, so none of them works on a stale balance, and
/// duplicate webhooks see the first one's result. Reservations lock the same row first too, so the two
/// paths cannot deadlock each other. See ADR 0004.
/// <para>
/// It clears the change tracker first: EF identity resolution would otherwise hand back an entity tracked
/// earlier with its old values instead of the row just read under the lock, and the stale balance would be
/// written while holding the lock. Callers must not rely on entities they tracked before this call.
/// </para>
/// </remarks>
public sealed class PaymentCompletion(IApplicationDbContext db, IObligationBalances balances, TimeProvider time)
{
    /// <returns>False when the payment was already final (nothing changed).</returns>
    public async Task<bool> CompleteAsync(
        Guid paymentId,
        bool succeeded,
        string? providerPaymentId,
        string? failureReason,
        CancellationToken cancellationToken
    )
    {
        db.ChangeTracker.Clear();

        var obligationId = await db
            .Payments.AsNoTracking()
            .Where(p => p.Id == paymentId)
            .Select(p => (int?)p.ObligationId)
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException($"Payment {paymentId} was not found.");

        // Joins the caller's transaction if there is one (the webhook inbox), otherwise owns its own.
        var ownTransaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;
        await using var _ = ownTransaction;

        var obligation = await balances.LockAsync(obligationId, cancellationToken)
            ?? throw new InvalidOperationException($"Obligation {obligationId} of payment {paymentId} is missing.");

        // Read after the lock is held: the latest committed status, not one from before a concurrent completion.
        var payment = await db.Payments.SingleAsync(p => p.Id == paymentId, cancellationToken);
        var changed = payment.Complete(obligation, succeeded, providerPaymentId, failureReason, time.GetUtcNow());

        if (changed)
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        if (ownTransaction is not null)
        {
            await ownTransaction.CommitAsync(CancellationToken.None);
        }

        return changed;
    }
}
