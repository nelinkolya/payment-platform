namespace Payment.Domain.Calendar;

/// <summary>
/// Working days (spec §6): Monday to Friday, except Federal Reserve holidays. Built from the
/// <c>BankHolidays</c> rows; a year without any row is a year the calendar does not know, and a date in it is
/// refused rather than guessed (a missing holiday would schedule a charge on a day banks are closed).
/// </summary>
public sealed class BusinessCalendar
{
    private readonly HashSet<DateOnly> _holidays;
    private readonly HashSet<int> _years;

    public BusinessCalendar(IEnumerable<DateOnly> holidays)
    {
        ArgumentNullException.ThrowIfNull(holidays);
        _holidays = holidays.ToHashSet();
        _years = _holidays.Select(d => d.Year).ToHashSet();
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
