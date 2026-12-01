using Microsoft.EntityFrameworkCore;
using Payment.Application.Abstractions;
using Payment.Application.Common;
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
/// Deliberately naive (phase 6): the request is not checked against the version the operator was looking at.
/// Two operators editing the same instalment — or an edit made on a screen from before an early repayment
/// trimmed the schedule — end with the last write winning. Phase 7 reproduces that lost edit and fixes it
/// with <c>rowversion</c> and <c>If-Match</c> (412).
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
        CancellationToken cancellationToken
    ) =>
        ApplyAsync(
            obligationId,
            instalmentId,
            (schedule, _, _, operatorId, now) => schedule.CancelInstalment(instalmentId, operatorId, now),
            cancellationToken
        );

    private async Task<ScheduleDetails> ApplyAsync(
        int obligationId,
        Guid instalmentId,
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
            if (schedule is null || schedule.Instalments.All(i => i.Id != instalmentId))
            {
                throw new NotFoundException($"Instalment {instalmentId} of obligation {obligationId} was not found.");
            }

            change(schedule, obligation.OutstandingAmount, calendar, operatorId, time.GetUtcNow());
            await db.SaveChangesAsync(cancellationToken);
            // Money-moving operations honour cancellation until commit (ADR 0011); so does this one.
            await transaction.CommitAsync(CancellationToken.None);
            db.ChangeTracker.Clear();

            return await ScheduleQueries.GetDetailsAsync(db, identity.PartnerId, schedule.Id, CancellationToken.None)
                ?? throw new InvalidOperationException($"Schedule {schedule.Id} disappeared after a change.");
        }
    }
}
