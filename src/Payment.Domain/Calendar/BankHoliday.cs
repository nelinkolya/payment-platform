namespace Payment.Domain.Calendar;

/// <summary>
/// A day the Federal Reserve is closed (spec §6). Stored in a table, not computed in code: the calendar is
/// reference data that changes by decision (Juneteenth was added in 2021), not by a formula.
/// </summary>
/// <remarks>
/// A fixed-date holiday that falls on a Sunday is observed on the Monday and stored as that Monday. One that
/// falls on a Saturday is stored as the Saturday: the Federal Reserve stays open on the Friday before.
/// </remarks>
public sealed class BankHoliday
{
    public const int MaxNameLength = 100;

    private BankHoliday() { }

    public BankHoliday(DateOnly date, string name)
    {
        Date = date;
        Name = name;
    }

    public DateOnly Date { get; private set; }

    public string Name { get; private set; } = null!;
}
