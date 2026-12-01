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

    /// <summary>The eleven federal holidays the Federal Reserve observes every year (the seed's names).</summary>
    public static readonly IReadOnlySet<string> FederalHolidays = new HashSet<string>(StringComparer.Ordinal)
    {
        "New Year's Day",
        "Birthday of Martin Luther King, Jr.",
        "Washington's Birthday",
        "Memorial Day",
        "Juneteenth National Independence Day",
        "Independence Day",
        "Labor Day",
        "Columbus Day",
        "Veterans Day",
        "Thanksgiving Day",
        "Christmas Day",
    };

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
    /// A calendar from the table's rows. A year is covered when each of the eleven federal holidays is there by
    /// name, not when it merely has eleven rows: ten holidays and a one-off closure would otherwise pass, and the
    /// missing holiday would be treated as a working day.
    /// </summary>
    public static BusinessCalendar FromHolidays(IReadOnlyCollection<(DateOnly Date, string Name)> holidays)
    {
        ArgumentNullException.ThrowIfNull(holidays);
        var covered = holidays
            .GroupBy(h => h.Date.Year)
            .Where(year => FederalHolidays.IsSubsetOf(year.Select(h => h.Name)))
            .Select(year => year.Key);
        return new BusinessCalendar(holidays.Select(h => h.Date), covered);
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
