using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Payment.Application.Messaging;
using Payment.Application.Notifications;
using Payment.Application.Persistence;
using Payment.Domain.Calendar;
using Payment.Domain.Mandates;
using Payment.Domain.Obligations;
using Payment.Domain.Partners;
using Payment.Domain.Payments;
using Payment.Domain.Schedules;

namespace Payment.Application.Schedules;

public sealed class CollectionOptions
{
    public const string SectionName = "Collection";

    /// <summary>Hangfire cron (UTC). 14:00 UTC is morning in New York all year: due dates are business dates there.</summary>
    public string Schedule { get; set; } = "0 14 * * *";

    /// <summary>At most this many instalments per run; the rest wait for the next run (oldest due first).</summary>
    public int BatchSize { get; set; } = 500;
}

/// <summary>What one attempt to debit an instalment did.</summary>
public enum CollectionOutcome
{
    /// <summary>A payment was created for it (reserved, queued for the provider).</summary>
    Charged,

    /// <summary>It is no longer planned (already being debited, paid, missed, cancelled, removed).</summary>
    NotPlanned,

    /// <summary>Not due yet (the date moved since it was found).</summary>
    NotDue,

    /// <summary>The obligation has no active mandate (none, pending, failed, or revoked meanwhile).</summary>
    NoActiveMandate,

    /// <summary>The obligation is no longer active (paid off since it was found).</summary>
    ObligationNotActive,

    /// <summary>Collecting it threw; the run logged it and went on (counted by the job only).</summary>
    Error,

    /// <summary>
    /// Less is available than the instalment (other payments are in flight, or the obligation is paid off): not
    /// debited now; the next run tries again.
    /// </summary>
    InsufficientAvailable,
}

public sealed record DueInstalment(int ObligationId, Guid InstalmentId);

/// <summary>
/// Scheduled debits (phase 6c, ADR 0016): every planned instalment that is due is collected under the
/// obligation's active mandate, with the same machinery as a payment an operator makes (reservation, outbox).
/// </summary>
/// <remarks>
/// <para>
/// One transaction per instalment: lock the obligation (UPDLOCK: the lock that mandate revocation, schedule edits
/// and payment completion take), re-check everything under it (still planned, still due, mandate still active,
/// enough available), reserve, create the payment, mark the instalment Charging, write the outbox message. A
/// revocation therefore either happened before (no debit) or waits until the debit is committed.
/// </para>
/// <para>
/// The instalment is the debit's stable key: a filtered unique index allows one payment per instalment that has
/// not failed. A run that repeats (the job restarted after a crash, two instances) finds the instalment Charging,
/// or loses on the index, and debits nothing twice. The provider call (made by the outbox worker, not the job)
/// carries Idempotency-Key = payment id as for every payment.
/// </para>
/// </remarks>
public sealed class ScheduledDebits(
    PaymentsDbContext db,
    ObligationBalances balances,
    IOptions<CollectionOptions> options,
    TimeProvider time
)
{
    /// <summary>
    /// Planned instalments due today or earlier, of active obligations with an active mandate, oldest due first,
    /// and only those that fit what is available now: an instalment blocked by another payment in flight would
    /// otherwise stay at the head of every batch and starve the ones behind it.
    /// </summary>
    public async Task<IReadOnlyList<DueInstalment>> FindDueAsync(CancellationToken cancellationToken)
    {
        var today = BusinessTime.DateAt(time.GetUtcNow());
        var batch = options.Value.BatchSize;
        // Raw SQL: "available ≥ amount" compares Money columns, which LINQ over the converted type cannot express.
        return await db
            .Database.SqlQuery<DueInstalment>(
                $"""
                SELECT TOP ({batch}) s.ObligationId, i.Id AS InstalmentId
                FROM dbo.ScheduledInstalments AS i
                JOIN dbo.PaymentSchedules AS s ON s.Id = i.ScheduleId
                JOIN dbo.Obligations AS o ON o.Id = s.ObligationId
                WHERE i.Status = 'Planned'
                  AND i.DueDate <= {today}
                  AND o.Status = 'Active'
                  AND o.OutstandingAmount - o.ReservedAmount >= i.Amount
                  AND EXISTS (SELECT 1 FROM dbo.Mandates AS m WHERE m.ObligationId = o.Id AND m.Status = 'Active')
                ORDER BY i.DueDate, i.Sequence
                """
            )
            .ToListAsync(cancellationToken);
    }

    public async Task<CollectionOutcome> CollectAsync(DueInstalment due, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(due);
        db.ChangeTracker.Clear();
        var now = time.GetUtcNow();
        var today = BusinessTime.DateAt(now);

        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            var obligation = await balances.LockAsync(due.ObligationId, cancellationToken)
                ?? throw new InvalidOperationException($"Obligation {due.ObligationId} is missing.");

            // Everything below is read under the lock: no revocation, edit or completion can be in between.
            var schedule = await db
                .PaymentSchedules.Include(s => s.Instalments)
                .SingleAsync(s => s.ObligationId == obligation.Id, cancellationToken);
            var instalment = schedule.Instalments.SingleOrDefault(i => i.Id == due.InstalmentId);
            if (instalment?.Status != InstalmentStatus.Planned)
            {
                return CollectionOutcome.NotPlanned;
            }

            if (instalment.DueDate > today)
            {
                return CollectionOutcome.NotDue;
            }

            var mandateId = await db
                .Mandates.Where(m => m.ObligationId == obligation.Id && m.Status == MandateStatus.Active)
                .Select(m => (Guid?)m.Id)
                .SingleOrDefaultAsync(cancellationToken);
            if (mandateId is null)
            {
                return CollectionOutcome.NoActiveMandate;
            }

            // The same atomic reservation as any payment (ADR 0004); refused if less is available.
            if (
                !await balances.TryReserveAsync(
                    obligation.PartnerId,
                    obligation.Id,
                    instalment.Amount,
                    cancellationToken
                )
            )
            {
                return CollectionOutcome.InsufficientAvailable;
            }

            var systemOperatorId = await db
                .Operators.Where(o => o.PartnerId == obligation.PartnerId && o.Code == Operator.SystemCode)
                .Select(o => o.Id)
                .SingleAsync(cancellationToken);
            var payment = CustomerPayment.CreateScheduled(
                obligation.PartnerId,
                obligation.Id,
                systemOperatorId,
                instalment.Amount,
                instalment.Id,
                mandateId.Value,
                now
            );
            schedule.StartCharge(instalment.Id, payment.Id, now);
            db.Payments.Add(payment);
            // Due at once for the outbox worker: the job itself never calls the provider, so a provider that is
            // down costs the run nothing (it would otherwise wait out every call's timeouts in turn).
            var message = new OutboxMessage(OutboxMessage.SubmitPayment, payment.Id, now, dueAt: now);
            db.OutboxMessages.Add(message);
            Notifications.Notifications.Add(
                db,
                obligation.PartnerId,
                ChangeKinds.Payments | ChangeKinds.Obligations,
                now
            );
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (SqlServerErrors.IsUniqueKeyViolation(ex))
            {
                // Another run debited it first (the index is the last word, not the status we read).
                await transaction.RollbackAsync(cancellationToken);
                db.ChangeTracker.Clear();
                return CollectionOutcome.NotPlanned;
            }

            await transaction.CommitAsync(CancellationToken.None);
        }

        return CollectionOutcome.Charged;
    }
}
