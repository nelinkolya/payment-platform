using Microsoft.EntityFrameworkCore;
using Payment.Application.Abstractions;
using Payment.Application.Common;
using Payment.Application.Notifications;
using Payment.Application.Persistence;
using Payment.Domain;
using Payment.Domain.Calendar;
using Payment.Domain.Schedules;

namespace Payment.Application.Schedules;

/// <summary>
/// Development tooling, never part of the product: makes one open instalment due today, so a demo or a manual
/// check can watch the scheduled debit (ADR 0016) without waiting for its real date. Only the development API
/// calls it (POST /api/dev/…/due-now). It deliberately bypasses the "due dates are in the future" rule of
/// <see cref="PaymentSchedule"/>, and today may be a weekend; it keeps every other rule of a schedule write:
/// the obligation's UPDLOCK first, then the schedule (ADR 0014), a new rowversion (ADR 0017), and a live
/// notification in the same transaction (ADR 0018). The nominal date stays, so the UI shows where it came from.
/// </summary>
public sealed class InstalmentDueNow(
    PaymentsDbContext db,
    ObligationBalances balances,
    ICurrentIdentity identity,
    TimeProvider time
)
{
    public async Task<DateOnly> MakeDueAsync(int obligationId, Guid instalmentId, CancellationToken cancellationToken)
    {
        var today = BusinessTime.DateAt(time.GetUtcNow());
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var obligation = await balances.LockAsync(obligationId, cancellationToken);
        if (obligation is null || obligation.PartnerId != identity.PartnerId)
        {
            throw new NotFoundException($"Obligation {obligationId} was not found.");
        }

        var instalment = await db
            .ScheduledInstalments.Where(i =>
                i.Id == instalmentId
                && db.PaymentSchedules.Any(s => s.Id == i.ScheduleId && s.ObligationId == obligationId)
            )
            .Select(i => new { i.Status })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException($"Instalment {instalmentId} of obligation {obligationId} was not found.");
        if (instalment.Status is not (InstalmentStatus.Planned or InstalmentStatus.Missed))
        {
            throw new DomainException(
                "instalment_not_editable",
                $"Only a planned or missed instalment can be made due (this one is {instalment.Status})."
            );
        }

        // Under the lock nothing else changes it; the status is checked again in the UPDATE all the same.
        await db
            .ScheduledInstalments.Where(i =>
                i.Id == instalmentId && (i.Status == InstalmentStatus.Planned || i.Status == InstalmentStatus.Missed)
            )
            .ExecuteUpdateAsync(set => set.SetProperty(i => i.DueDate, today), cancellationToken);
        Notifications.Notifications.Add(db, identity.PartnerId, ChangeKinds.Obligations, time.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(CancellationToken.None);
        return today;
    }
}
