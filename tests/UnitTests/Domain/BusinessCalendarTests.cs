using System.Globalization;
using Payment.Domain;
using Payment.Domain.Calendar;

namespace Payment.UnitTests.Domain;

/// <summary>Working days (spec §6) and the "following" rule (ADR 0014).</summary>
public sealed class BusinessCalendarTests
{
    // 2027: New Year's Day Fri 1 Jan, MLK Mon 18 Jan, Independence Day observed Mon 5 Jul, Christmas Sat 25 Dec.
    // 2028: New Year's Day Sat 1 Jan: the Fed stays open on Fri 31 Dec 2027.
    private static readonly BusinessCalendar Calendar = new(
        [
            new DateOnly(2027, 1, 1),
            new DateOnly(2027, 1, 18),
            new DateOnly(2027, 7, 5),
            new DateOnly(2027, 12, 25),
            new DateOnly(2028, 1, 1),
        ],
        [2027, 2028]
    );

    [Theory]
    [InlineData("2027-01-04", "2027-01-04")] // a Monday that is a working day stays
    [InlineData("2027-01-02", "2027-01-04")] // Saturday → Monday
    [InlineData("2027-01-03", "2027-01-04")] // Sunday → Monday
    [InlineData("2027-01-18", "2027-01-19")] // MLK Day (Monday holiday) → Tuesday
    [InlineData("2027-07-03", "2027-07-06")] // Saturday, Sunday, observed holiday Monday → Tuesday
    [InlineData("2027-12-31", "2027-12-31")] // Friday before a Saturday holiday is a working day
    [InlineData("2027-12-25", "2027-12-27")] // Saturday holiday → Monday
    [InlineData("2028-01-01", "2028-01-03")] // Saturday holiday, across the year end
    public void A_date_moves_forward_to_the_next_working_day(string date, string expected)
    {
        Assert.Equal(
            DateOnly.Parse(expected, CultureInfo.InvariantCulture),
            Calendar.OnOrNextBusinessDay(DateOnly.Parse(date, CultureInfo.InvariantCulture))
        );
    }

    [Fact]
    public void A_year_without_holiday_data_is_refused_not_guessed()
    {
        var error = Assert.Throws<DomainException>(() => Calendar.IsBusinessDay(new DateOnly(2029, 3, 1)));
        Assert.Equal("calendar_not_available", error.Code);
    }

    [Fact]
    public void Rolling_into_a_year_without_data_is_refused()
    {
        var calendar = new BusinessCalendar([new DateOnly(2027, 12, 31)], [2027]); // Friday, a holiday here
        var error = Assert.Throws<DomainException>(() => calendar.OnOrNextBusinessDay(new DateOnly(2027, 12, 31)));
        Assert.Equal("calendar_not_available", error.Code);
    }

    private static readonly (DateOnly, string)[] Federal2027 =
    [
        (new(2027, 1, 1), "New Year's Day"),
        (new(2027, 1, 18), "Birthday of Martin Luther King, Jr."),
        (new(2027, 2, 15), "Washington's Birthday"),
        (new(2027, 5, 31), "Memorial Day"),
        (new(2027, 6, 19), "Juneteenth National Independence Day"),
        (new(2027, 7, 5), "Independence Day"),
        (new(2027, 9, 6), "Labor Day"),
        (new(2027, 10, 11), "Columbus Day"),
        (new(2027, 11, 11), "Veterans Day"),
        (new(2027, 11, 25), "Thanksgiving Day"),
        (new(2027, 12, 25), "Christmas Day"),
    ];

    [Fact]
    public void A_year_with_all_eleven_federal_holidays_is_known()
    {
        var calendar = BusinessCalendar.FromHolidays(Federal2027);

        Assert.True(calendar.Covers(new DateOnly(2027, 3, 1)));
    }

    [Fact]
    public void A_one_off_closure_does_not_make_a_year_known()
    {
        var calendar = BusinessCalendar.FromHolidays([.. Federal2027, (new DateOnly(2028, 3, 1), "Day of mourning")]);

        Assert.False(calendar.Covers(new DateOnly(2028, 5, 1)));
    }

    [Fact]
    public void Ten_federal_holidays_and_a_closure_are_not_a_known_year()
    {
        // Eleven rows, but Juneteenth is missing: it would otherwise be scheduled as a working day.
        var calendar = BusinessCalendar.FromHolidays([
            .. Federal2027.Where(h => h.Item2 != "Juneteenth National Independence Day"),
            (new DateOnly(2027, 3, 1), "Day of mourning"),
        ]);

        Assert.False(calendar.Covers(new DateOnly(2027, 6, 21)));
    }

    [Fact]
    public void The_business_date_is_the_date_in_New_York()
    {
        // 02:30 UTC on 2 Dec is still 1 Dec in New York (UTC−5 in winter).
        Assert.Equal(
            new DateOnly(2026, 12, 1),
            BusinessTime.DateAt(new DateTimeOffset(2026, 12, 2, 2, 30, 0, TimeSpan.Zero))
        );
        // 04:30 UTC on 2 Jul is 00:30 on 2 Jul in New York (UTC−4 in summer).
        Assert.Equal(
            new DateOnly(2027, 7, 2),
            BusinessTime.DateAt(new DateTimeOffset(2027, 7, 2, 4, 30, 0, TimeSpan.Zero))
        );
    }
}
