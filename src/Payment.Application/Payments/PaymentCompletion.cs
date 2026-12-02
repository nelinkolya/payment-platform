using Microsoft.EntityFrameworkCore;
using Payment.Application.Common;
using Payment.Application.Notifications;
using Payment.Application.Persistence;
using Payment.Domain.Payments;

namespace Payment.Application.Payments;

/// <summary>
/// Applies a payment's final result to the payment, its obligation and the ledger, safely under concurrency.
/// The only way a payment becomes final: the provider webhook, reconciliation (through the same inbox handler,
/// or "not found"), and an outright provider rejection all come here, so every completion side effect lives
/// here (ADR 0007, 0008).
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
public sealed class PaymentCompletion(PaymentsDbContext db, ObligationBalances balances, TimeProvider time)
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
        var result = payment.Complete(obligation, succeeded, providerPaymentId, failureReason, time.GetUtcNow());

        if (result.Changed)
        {
            // The ledger entry and the balance change it records: one SaveChanges, one transaction (ADR 0008).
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

            // The schedule follows (ADR 0014, ADR 0016): a scheduled debit settles its instalment (paid or missed);
            // a customer's own payment covers instalments already due, then trims from the end; and the schedule
            // never plans more than is owed. Under the same obligation lock as schedule edits and debits.
            var schedule = await db
                .PaymentSchedules.Include(s => s.Instalments)
                .SingleOrDefaultAsync(s => s.ObligationId == obligationId, cancellationToken);
            schedule?.ApplyPayment(
                payment.Id,
                payment.InstalmentId,
                payment.Status == PaymentStatus.Succeeded,
                payment.Amount,
                obligation.OutstandingAmount,
                Domain.Calendar.BusinessTime.DateAt(time.GetUtcNow()),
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
