namespace Payment.Domain.Calendar;

/// <summary>Business dates are dates in America/New_York (spec §6): the business is in Jacksonville, FL.</summary>
public static class BusinessTime
{
    public static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    /// <summary>The business date at the instant <paramref name="now"/> (from a <c>TimeProvider</c>).</summary>
    public static DateOnly DateAt(DateTimeOffset now) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, Zone).Date);
}
