namespace Payment.Domain.Calendar;

/// <summary>
/// Working days (spec §6): Monday to Friday, except Federal Reserve holidays. Built from the
/// <c>BankHolidays</c> rows and the years they fully cover; a date in any other year is refused rather than
/// guessed (a missing holiday would schedule a charge on a day banks are closed).
/// </summary>
public sealed class BusinessCalendar
{
    private readonly HashSet<DateOnly> _holidays;
    private readonly HashSet<int> _years;

    /// <summary>The eleven federal holidays the Federal Reserve observes every year.</summary>
    public const int FederalHolidaysPerYear = 11;

    /// <param name="holidays">Every holiday in the table.</param>
    /// <param name="coveredYears">
    /// The years whose holidays are all present. Explicit, not "any row in that year": a one-off closure added
    /// for a future year must not make that whole year look known.
    /// </param>
    public BusinessCalendar(IEnumerable<DateOnly> holidays, IEnumerable<int> coveredYears)
    {
        ArgumentNullException.ThrowIfNull(holidays);
        ArgumentNullException.ThrowIfNull(coveredYears);
        _holidays = holidays.ToHashSet();
        _years = coveredYears.ToHashSet();
    }

    /// <summary>
    /// A calendar from the table's rows: a year is covered when it has at least the eleven federal holidays.
    /// </summary>
    public static BusinessCalendar FromHolidays(IReadOnlyCollection<DateOnly> holidays)
    {
        ArgumentNullException.ThrowIfNull(holidays);
        var covered = holidays.GroupBy(d => d.Year).Where(g => g.Count() >= FederalHolidaysPerYear).Select(g => g.Key);
        return new BusinessCalendar(holidays, covered);
    }

    public bool Covers(DateOnly date) => _years.Contains(date.Year);

    public bool IsBusinessDay(DateOnly date)
    {
        EnsureCovered(date);
        return date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && !_holidays.Contains(date);
    }

    /// <summary>
    /// The date itself if it is a working day, otherwise the next working day ("following" rule, ADR 0014):
    /// a charge is never taken before the date the customer agreed to.
    /// </summary>
    public DateOnly OnOrNextBusinessDay(DateOnly date)
    {
        while (!IsBusinessDay(date))
        {
            date = date.AddDays(1);
        }

        return date;
    }

    private void EnsureCovered(DateOnly date)
    {
        if (!Covers(date))
        {
            throw new DomainException(
                "calendar_not_available",
                $"The bank holiday calendar has no data for {date.Year}; dates in that year cannot be scheduled."
            );
        }
    }
}
