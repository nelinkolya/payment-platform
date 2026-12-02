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
    DateTimeOffset UpdatedAt,
    /// <summary>The instalment's version: send it back as If-Match (a quoted ETag) to change it (ADR 0017).</summary>
    string Version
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
        // One statement, one snapshot (READ COMMITTED SNAPSHOT): the schedule and the outstanding amount it is
        // measured against come from the same moment. Two queries could straddle a payment's completion and
        // show a trimmed-looking gap, or a negative "unscheduled" amount, that never existed.
        var row = await (
            from s in db.PaymentSchedules.AsNoTracking().Include(s => s.Instalments)
            join o in db.Obligations.AsNoTracking() on s.ObligationId equals o.Id
            where s.Id == scheduleId && s.PartnerId == partnerId
            select new { Schedule = s, o.OutstandingAmount }
        ).SingleOrDefaultAsync(cancellationToken);
        if (row is null)
        {
            return null;
        }

        var (schedule, outstanding) = (row.Schedule, row.OutstandingAmount);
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
                    i.UpdatedAt,
                    EntityTags.Format(i.Version)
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
    )
    {
        var rows = await db
            .BankHolidays.AsNoTracking()
            .Select(h => new { h.Date, h.Name })
            .ToListAsync(cancellationToken);
        return BusinessCalendar.FromHolidays(rows.Select(r => (r.Date, r.Name)).ToList());
    }
}
