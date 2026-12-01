using Microsoft.EntityFrameworkCore;
using Payment.Application.Abstractions;
using Payment.Application.Common;
using Payment.Application.Idempotency;
using Payment.Application.Notifications;
using Payment.Application.Persistence;
using Payment.Domain;
using Payment.Domain.Calendar;
using Payment.Domain.Schedules;

namespace Payment.Application.Schedules;

public sealed record CreateScheduleCommand(int InstalmentCount, DateOnly FirstDueDate);

/// <summary>POST /api/obligations/{id}/schedule: monthly instalments for the outstanding amount (ADR 0014).</summary>
/// <remarks>
/// The idempotency contract of every state-creating POST: the key row first, then the schedule, in one
/// transaction. One schedule per obligation is decided by a unique index; a second schedule under another key
/// is 409 <c>schedule_already_exists</c> and does not consume that key.
/// <para>
/// The obligation is locked (UPDLOCK) before its outstanding amount is read, in the same order as payment
/// completion: a payment that succeeds meanwhile either finishes first (the schedule splits the smaller
/// amount) or waits and then trims the new schedule. Without the lock it could do neither.
/// </para>
/// </remarks>
public sealed class CreateScheduleHandler(
    PaymentsDbContext db,
    ICurrentIdentity identity,
    ObligationBalances balances,
    IdempotencyStore idempotency,
    TimeProvider time
)
{
    private const string Operation = IdempotencyKeys.CreateScheduleOperation;
    private const int MaxAttempts = 3;

    public static string LocationOf(int obligationId) => $"/api/obligations/{obligationId}/schedule";

    public async Task<IdempotentOutcome<ScheduleDetails>> HandleAsync(
        int obligationId,
        CreateScheduleCommand command,
        string? idempotencyKey,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(command);
        var operatorId = identity.OperatorId ?? throw new OperatorRequiredException();
        var key = IdempotencyKeys.Validate(idempotencyKey);
        var fingerprint = IdempotencyKeys.CreateScheduleFingerprint(
            obligationId,
            command.InstalmentCount,
            command.FirstDueDate
        );

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            if (await idempotency.FindLiveAsync(Operation, key, cancellationToken) is { } existing)
            {
                return await IdempotencyStore.ReplayAsync(
                    existing,
                    fingerprint,
                    (id, ct) => ScheduleQueries.GetDetailsAsync(db, identity.PartnerId, id, ct),
                    _ => LocationOf(obligationId),
                    cancellationToken
                );
            }

            if (
                await TryCreateAsync(obligationId, command, operatorId, key, fingerprint, cancellationToken)
                is not { } scheduleId
            )
            {
                continue; // an identical request won the key meanwhile: replay its record
            }

            var details = await ScheduleQueries.GetDetailsAsync(
                db,
                identity.PartnerId,
                scheduleId,
                CancellationToken.None
            ) ?? throw new InvalidOperationException($"Schedule {scheduleId} disappeared after creation.");
            var location = LocationOf(obligationId);
            await idempotency.StoreCreatedAsync(Operation, key, details.Id, details, location);
            return new IdempotentOutcome<ScheduleDetails>.Created(details, location);
        }

        throw new InvalidOperationException(
            $"Could not register idempotency key '{key}' after {MaxAttempts} attempts."
        );
    }

    /// <summary>One transaction: key record, obligation lock, schedule. Null if an identical request won the key.</summary>
    private async Task<Guid?> TryCreateAsync(
        int obligationId,
        CreateScheduleCommand command,
        int operatorId,
        string key,
        byte[] fingerprint,
        CancellationToken cancellationToken
    )
    {
        db.ChangeTracker.Clear();
        var calendar = await db.LoadCalendarAsync(cancellationToken);
        var now = time.GetUtcNow();
        // The key is claimed for the schedule before the schedule can be built (it needs the locked obligation).
        var resourceId = Guid.CreateVersion7();

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // 1. Claim the key first: an identical concurrent request blocks here until we finish.
        if (!await idempotency.TryClaimAsync(Operation, key, fingerprint, resourceId, now, cancellationToken))
        {
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear();
            return null;
        }

        // 2. Lock the obligation, 3. split what is outstanding now. Any refusal rolls the key back too.
        var obligation = await balances.LockAsync(obligationId, cancellationToken);
        if (obligation is null || obligation.PartnerId != identity.PartnerId)
        {
            throw new NotFoundException($"Obligation {obligationId} was not found.");
        }

        var schedule = PaymentSchedule.Create(
            resourceId,
            obligation,
            command.InstalmentCount,
            command.FirstDueDate,
            BusinessTime.DateAt(now),
            calendar,
            operatorId,
            now
        );
        db.PaymentSchedules.Add(schedule);
        Notifications.Notifications.Add(db, identity.PartnerId, ChangeKinds.Obligations, now);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (SqlServerErrors.IsUniqueKeyViolation(ex))
        {
            // The key row is ours (claimed above), so the violation is the one-schedule-per-obligation index.
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear();
            throw new DomainException(
                "schedule_already_exists",
                $"Obligation {obligationId} already has a payment schedule."
            );
        }

        await transaction.CommitAsync(CancellationToken.None);
        return schedule.Id;
    }
}
