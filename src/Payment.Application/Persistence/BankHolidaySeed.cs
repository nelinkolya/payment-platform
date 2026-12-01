using Payment.Domain.Calendar;

namespace Payment.Application.Persistence;

/// <summary>
/// Federal Reserve holidays (spec §6), 2026–2035, listed by the Fed's rules: the eleven federal holidays; a
/// Sunday holiday is observed on the Monday; a Saturday holiday stays on the Saturday (the Fed is open the
/// Friday before). The Fed publishes its own list only a few years ahead, so later years are projections.
/// A year missing here is a year the scheduler refuses (BusinessCalendar): extend the list by migration.
/// </summary>
internal static class BankHolidaySeed
{
    public static BankHoliday[] Holidays =>
        [
            new(new DateOnly(2026, 1, 1), "New Year's Day"), // Thu
            new(new DateOnly(2026, 1, 19), "Birthday of Martin Luther King, Jr."), // Mon
            new(new DateOnly(2026, 2, 16), "Washington's Birthday"), // Mon
            new(new DateOnly(2026, 5, 25), "Memorial Day"), // Mon
            new(new DateOnly(2026, 6, 19), "Juneteenth National Independence Day"), // Fri
            new(new DateOnly(2026, 7, 4), "Independence Day"), // Sat
            new(new DateOnly(2026, 9, 7), "Labor Day"), // Mon
            new(new DateOnly(2026, 10, 12), "Columbus Day"), // Mon
            new(new DateOnly(2026, 11, 11), "Veterans Day"), // Wed
            new(new DateOnly(2026, 11, 26), "Thanksgiving Day"), // Thu
            new(new DateOnly(2026, 12, 25), "Christmas Day"), // Fri
            new(new DateOnly(2027, 1, 1), "New Year's Day"), // Fri
            new(new DateOnly(2027, 1, 18), "Birthday of Martin Luther King, Jr."), // Mon
            new(new DateOnly(2027, 2, 15), "Washington's Birthday"), // Mon
            new(new DateOnly(2027, 5, 31), "Memorial Day"), // Mon
            new(new DateOnly(2027, 6, 19), "Juneteenth National Independence Day"), // Sat
            new(new DateOnly(2027, 7, 5), "Independence Day"), // Mon
            new(new DateOnly(2027, 9, 6), "Labor Day"), // Mon
            new(new DateOnly(2027, 10, 11), "Columbus Day"), // Mon
            new(new DateOnly(2027, 11, 11), "Veterans Day"), // Thu
            new(new DateOnly(2027, 11, 25), "Thanksgiving Day"), // Thu
            new(new DateOnly(2027, 12, 25), "Christmas Day"), // Sat
            new(new DateOnly(2028, 1, 1), "New Year's Day"), // Sat
            new(new DateOnly(2028, 1, 17), "Birthday of Martin Luther King, Jr."), // Mon
            new(new DateOnly(2028, 2, 21), "Washington's Birthday"), // Mon
            new(new DateOnly(2028, 5, 29), "Memorial Day"), // Mon
            new(new DateOnly(2028, 6, 19), "Juneteenth National Independence Day"), // Mon
            new(new DateOnly(2028, 7, 4), "Independence Day"), // Tue
            new(new DateOnly(2028, 9, 4), "Labor Day"), // Mon
            new(new DateOnly(2028, 10, 9), "Columbus Day"), // Mon
            new(new DateOnly(2028, 11, 11), "Veterans Day"), // Sat
            new(new DateOnly(2028, 11, 23), "Thanksgiving Day"), // Thu
            new(new DateOnly(2028, 12, 25), "Christmas Day"), // Mon
            new(new DateOnly(2029, 1, 1), "New Year's Day"), // Mon
            new(new DateOnly(2029, 1, 15), "Birthday of Martin Luther King, Jr."), // Mon
            new(new DateOnly(2029, 2, 19), "Washington's Birthday"), // Mon
            new(new DateOnly(2029, 5, 28), "Memorial Day"), // Mon
            new(new DateOnly(2029, 6, 19), "Juneteenth National Independence Day"), // Tue
            new(new DateOnly(2029, 7, 4), "Independence Day"), // Wed
            new(new DateOnly(2029, 9, 3), "Labor Day"), // Mon
            new(new DateOnly(2029, 10, 8), "Columbus Day"), // Mon
            new(new DateOnly(2029, 11, 12), "Veterans Day"), // Mon
            new(new DateOnly(2029, 11, 22), "Thanksgiving Day"), // Thu
            new(new DateOnly(2029, 12, 25), "Christmas Day"), // Tue
            new(new DateOnly(2030, 1, 1), "New Year's Day"), // Tue
            new(new DateOnly(2030, 1, 21), "Birthday of Martin Luther King, Jr."), // Mon
            new(new DateOnly(2030, 2, 18), "Washington's Birthday"), // Mon
            new(new DateOnly(2030, 5, 27), "Memorial Day"), // Mon
            new(new DateOnly(2030, 6, 19), "Juneteenth National Independence Day"), // Wed
            new(new DateOnly(2030, 7, 4), "Independence Day"), // Thu
            new(new DateOnly(2030, 9, 2), "Labor Day"), // Mon
            new(new DateOnly(2030, 10, 14), "Columbus Day"), // Mon
            new(new DateOnly(2030, 11, 11), "Veterans Day"), // Mon
            new(new DateOnly(2030, 11, 28), "Thanksgiving Day"), // Thu
            new(new DateOnly(2030, 12, 25), "Christmas Day"), // Wed
            new(new DateOnly(2031, 1, 1), "New Year's Day"), // Wed
            new(new DateOnly(2031, 1, 20), "Birthday of Martin Luther King, Jr."), // Mon
            new(new DateOnly(2031, 2, 17), "Washington's Birthday"), // Mon
            new(new DateOnly(2031, 5, 26), "Memorial Day"), // Mon
            new(new DateOnly(2031, 6, 19), "Juneteenth National Independence Day"), // Thu
            new(new DateOnly(2031, 7, 4), "Independence Day"), // Fri
            new(new DateOnly(2031, 9, 1), "Labor Day"), // Mon
            new(new DateOnly(2031, 10, 13), "Columbus Day"), // Mon
            new(new DateOnly(2031, 11, 11), "Veterans Day"), // Tue
            new(new DateOnly(2031, 11, 27), "Thanksgiving Day"), // Thu
            new(new DateOnly(2031, 12, 25), "Christmas Day"), // Thu
            new(new DateOnly(2032, 1, 1), "New Year's Day"), // Thu
            new(new DateOnly(2032, 1, 19), "Birthday of Martin Luther King, Jr."), // Mon
            new(new DateOnly(2032, 2, 16), "Washington's Birthday"), // Mon
            new(new DateOnly(2032, 5, 31), "Memorial Day"), // Mon
            new(new DateOnly(2032, 6, 19), "Juneteenth National Independence Day"), // Sat
            new(new DateOnly(2032, 7, 5), "Independence Day"), // Mon
            new(new DateOnly(2032, 9, 6), "Labor Day"), // Mon
            new(new DateOnly(2032, 10, 11), "Columbus Day"), // Mon
            new(new DateOnly(2032, 11, 11), "Veterans Day"), // Thu
            new(new DateOnly(2032, 11, 25), "Thanksgiving Day"), // Thu
            new(new DateOnly(2032, 12, 25), "Christmas Day"), // Sat
            new(new DateOnly(2033, 1, 1), "New Year's Day"), // Sat
            new(new DateOnly(2033, 1, 17), "Birthday of Martin Luther King, Jr."), // Mon
            new(new DateOnly(2033, 2, 21), "Washington's Birthday"), // Mon
            new(new DateOnly(2033, 5, 30), "Memorial Day"), // Mon
            new(new DateOnly(2033, 6, 20), "Juneteenth National Independence Day"), // Mon
            new(new DateOnly(2033, 7, 4), "Independence Day"), // Mon
            new(new DateOnly(2033, 9, 5), "Labor Day"), // Mon
            new(new DateOnly(2033, 10, 10), "Columbus Day"), // Mon
            new(new DateOnly(2033, 11, 11), "Veterans Day"), // Fri
            new(new DateOnly(2033, 11, 24), "Thanksgiving Day"), // Thu
            new(new DateOnly(2033, 12, 26), "Christmas Day"), // Mon
            new(new DateOnly(2034, 1, 2), "New Year's Day"), // Mon
            new(new DateOnly(2034, 1, 16), "Birthday of Martin Luther King, Jr."), // Mon
            new(new DateOnly(2034, 2, 20), "Washington's Birthday"), // Mon
            new(new DateOnly(2034, 5, 29), "Memorial Day"), // Mon
            new(new DateOnly(2034, 6, 19), "Juneteenth National Independence Day"), // Mon
            new(new DateOnly(2034, 7, 4), "Independence Day"), // Tue
            new(new DateOnly(2034, 9, 4), "Labor Day"), // Mon
            new(new DateOnly(2034, 10, 9), "Columbus Day"), // Mon
            new(new DateOnly(2034, 11, 11), "Veterans Day"), // Sat
            new(new DateOnly(2034, 11, 23), "Thanksgiving Day"), // Thu
            new(new DateOnly(2034, 12, 25), "Christmas Day"), // Mon
            new(new DateOnly(2035, 1, 1), "New Year's Day"), // Mon
            new(new DateOnly(2035, 1, 15), "Birthday of Martin Luther King, Jr."), // Mon
            new(new DateOnly(2035, 2, 19), "Washington's Birthday"), // Mon
            new(new DateOnly(2035, 5, 28), "Memorial Day"), // Mon
            new(new DateOnly(2035, 6, 19), "Juneteenth National Independence Day"), // Tue
            new(new DateOnly(2035, 7, 4), "Independence Day"), // Wed
            new(new DateOnly(2035, 9, 3), "Labor Day"), // Mon
            new(new DateOnly(2035, 10, 8), "Columbus Day"), // Mon
            new(new DateOnly(2035, 11, 12), "Veterans Day"), // Mon
            new(new DateOnly(2035, 11, 22), "Thanksgiving Day"), // Thu
            new(new DateOnly(2035, 12, 25), "Christmas Day"), // Tue
        ];
}
