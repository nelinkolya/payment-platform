using Microsoft.EntityFrameworkCore;
using Payment.Application.Abstractions;
using Payment.Application.Common;
using Payment.Application.Notifications;
using Payment.Application.Persistence;
using Payment.Domain;
using Payment.Domain.Calendar;
using Payment.Domain.Schedules;

namespace Payment.Application.Schedules;

public sealed record ChangeInstalmentCommand(DateOnly DueDate, decimal Amount);

/// <summary>An operator edits or cancels an instalment (PUT …/instalments/{id}, POST …/instalments/{id}/cancel).</summary>
/// <remarks>
/// <para>
/// Each change locks the obligation (UPDLOCK) and reads the schedule after the lock, like payment completion:
/// a payment that succeeds at the same moment cannot interleave with the edit, so "planned ≤ outstanding"
/// holds (ADR 0014).
/// </para>
/// <para>
/// Optimistic concurrency (phase 7, ADR 0017): every change names the version of the instalment it is based on
/// (If-Match, the instalment's rowversion). A different version means someone changed it meanwhile — another
/// operator, a debit, a payment that trimmed it — and the change is refused with 412 instead of silently
/// overwriting theirs (the lost edit of phase 6). The lock alone cannot prevent that: the operator read the
/// form in another request, long before this transaction.
/// </para>
/// </remarks>
public sealed class ScheduleChanges(
    PaymentsDbContext db,
    ICurrentIdentity identity,
    ObligationBalances balances,
    TimeProvider time
)
{
    public Task<ScheduleDetails> ChangeInstalmentAsync(
        int obligationId,
        Guid instalmentId,
        ChangeInstalmentCommand command,
        string? ifMatch,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!Money.TryFromDecimal(command.Amount, out var amount))
        {
            throw new RequestValidationException(
                new Dictionary<string, string[]>
                {
                    ["amount"] = [$"Amount must have at most {Money.Scale} decimal places."],
                }
            );
        }

        return ApplyAsync(
            obligationId,
            instalmentId,
            ifMatch,
            (schedule, obligationOutstanding, calendar, operatorId, now) =>
                schedule.ChangeInstalment(
                    instalmentId,
                    command.DueDate,
                    amount,
                    obligationOutstanding,
                    BusinessTime.DateAt(now),
                    calendar,
                    operatorId,
                    now
                ),
            cancellationToken
        );
    }

    /// <summary>Cancelling an already cancelled instalment answers the schedule as it is (idempotent).</summary>
    public Task<ScheduleDetails> CancelInstalmentAsync(
        int obligationId,
        Guid instalmentId,
        string? ifMatch,
        CancellationToken cancellationToken
    ) =>
        ApplyAsync(
            obligationId,
            instalmentId,
            ifMatch,
            (schedule, _, _, operatorId, now) => schedule.CancelInstalment(instalmentId, operatorId, now),
            cancellationToken
        );

    private async Task<ScheduleDetails> ApplyAsync(
        int obligationId,
        Guid instalmentId,
        string? ifMatch,
        Action<PaymentSchedule, Money, BusinessCalendar, int, DateTimeOffset> change,
        CancellationToken cancellationToken
    )
    {
        var operatorId = identity.OperatorId ?? throw new OperatorRequiredException();
        db.ChangeTracker.Clear();
        var calendar = await db.LoadCalendarAsync(cancellationToken);

        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            var obligation = await balances.LockAsync(obligationId, cancellationToken);
            if (obligation is null || obligation.PartnerId != identity.PartnerId)
            {
                throw new NotFoundException($"Obligation {obligationId} was not found.");
            }

            // Read after the lock: the schedule as the last completion or edit left it.
            var schedule = await db
                .PaymentSchedules.Include(s => s.Instalments)
                .SingleOrDefaultAsync(s => s.ObligationId == obligationId, cancellationToken);
            var instalment = schedule?.Instalments.SingleOrDefault(i => i.Id == instalmentId)
                ?? throw new NotFoundException(
                    $"Instalment {instalmentId} of obligation {obligationId} was not found."
                );

            // After the lookup, so that another partner's request is 404 (spec §5), not 428. Then the version the
            // operator's change is based on, under the lock: nothing can change the row between this comparison
            // and the write. A repeated cancel with the old version is a conflict too: the client cannot know
            // what it would be confirming.
            switch (EntityTags.Evaluate(ifMatch, instalment.Version))
            {
                case IfMatchResult.Missing:
                    throw new PreconditionRequiredException();
                case IfMatchResult.Stale:
                    throw new PreconditionFailedException(
                        $"Instalment {instalment.Sequence} changed since you read it ({(instalment.UpdatedByOperatorId is null ? "by the system" : "by an operator")}); reload it and decide again."
                    );
            }

            // Also the concurrency token EF checks in the UPDATE itself (belt and braces).
            db.Entry(instalment).Property(i => i.Version).OriginalValue = instalment.Version.ToArray();
            change(schedule!, obligation.OutstandingAmount, calendar, operatorId, time.GetUtcNow());
            Notifications.Notifications.Add(db, identity.PartnerId, ChangeKinds.Obligations, time.GetUtcNow());
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException ex)
            {
                throw new PreconditionFailedException("The instalment changed while saving; reload it.", ex);
            }
            // Money-moving operations honour cancellation until commit (ADR 0011); so does this one.
            await transaction.CommitAsync(CancellationToken.None);
            db.ChangeTracker.Clear();

            return await ScheduleQueries.GetDetailsAsync(db, identity.PartnerId, schedule!.Id, CancellationToken.None)
                ?? throw new InvalidOperationException($"Schedule {schedule.Id} disappeared after a change.");
        }
    }
}
