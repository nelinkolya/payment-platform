using Microsoft.EntityFrameworkCore;
using Payment.Application.Abstractions;
using Payment.Application.Common;
using Payment.Application.Persistence;
using Payment.Domain;
using Payment.Domain.Calendar;
using Payment.Domain.Schedules;

namespace Payment.Application.Schedules;

public sealed record InstalmentDetails(
    Guid Id,
    int Sequence,
    DateOnly NominalDate,
    DateOnly DueDate,
    decimal Amount,
    InstalmentStatus Status,
    string? UpdatedBy,
    DateTimeOffset UpdatedAt
);

/// <summary>GET /api/obligations/{id}/schedule.</summary>
/// <param name="UnscheduledAmount">Outstanding minus planned: owed, but not planned (e.g. a cancelled instalment).</param>
public sealed record ScheduleDetails(
    Guid Id,
    int ObligationId,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    decimal OutstandingAmount,
    decimal PlannedAmount,
    decimal UnscheduledAmount,
    string Currency,
    IReadOnlyList<InstalmentDetails> Instalments
);

public sealed class ScheduleQueries(PaymentsDbContext db, ICurrentIdentity identity)
{
    public async Task<ScheduleDetails> GetByObligationAsync(int obligationId, CancellationToken cancellationToken)
    {
        var scheduleId = await db
            .PaymentSchedules.AsNoTracking()
            .Where(s => s.ObligationId == obligationId && s.PartnerId == identity.PartnerId)
            .Select(s => (Guid?)s.Id)
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException($"Obligation {obligationId} has no payment schedule.");

        return await GetDetailsAsync(db, identity.PartnerId, scheduleId, cancellationToken)
            ?? throw new NotFoundException($"Obligation {obligationId} has no payment schedule.");
    }

    /// <summary>The schedule as the API shows it; null if it does not exist for this partner.</summary>
    public static async Task<ScheduleDetails?> GetDetailsAsync(
        PaymentsDbContext db,
        int partnerId,
        Guid scheduleId,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(db);
        var schedule = await db
            .PaymentSchedules.AsNoTracking()
            .Include(s => s.Instalments)
            .SingleOrDefaultAsync(s => s.Id == scheduleId && s.PartnerId == partnerId, cancellationToken);
        if (schedule is null)
        {
            return null;
        }

        var outstanding = await db
            .Obligations.AsNoTracking()
            .Where(o => o.Id == schedule.ObligationId)
            .Select(o => o.OutstandingAmount)
            .SingleAsync(cancellationToken);
        var operators = await db
            .Operators.AsNoTracking()
            .Where(o => o.PartnerId == partnerId)
            .ToDictionaryAsync(o => o.Id, o => o.Code, cancellationToken);

        var planned = schedule.PlannedAmount;
        return new ScheduleDetails(
            schedule.Id,
            schedule.ObligationId,
            operators[schedule.CreatedByOperatorId],
            schedule.CreatedAt,
            outstanding.Amount,
            planned.Amount,
            // Below zero only if the invariant was broken; show it rather than hide it.
            outstanding.Amount - planned.Amount,
            Money.Currency,
            schedule
                .Instalments.OrderBy(i => i.DueDate)
                .ThenBy(i => i.Sequence)
                .Select(i => new InstalmentDetails(
                    i.Id,
                    i.Sequence,
                    i.NominalDate,
                    i.DueDate,
                    i.Amount.Amount,
                    i.Status,
                    i.UpdatedByOperatorId is { } id ? operators[id] : null,
                    i.UpdatedAt
                ))
                .ToList()
        );
    }
}

internal static class BusinessCalendarLoading
{
    /// <summary>The whole holiday table: about a dozen rows a year, so no range filter is needed.</summary>
    public static async Task<BusinessCalendar> LoadCalendarAsync(
        this PaymentsDbContext db,
        CancellationToken cancellationToken
    ) => new(await db.BankHolidays.AsNoTracking().Select(h => h.Date).ToListAsync(cancellationToken));
}
