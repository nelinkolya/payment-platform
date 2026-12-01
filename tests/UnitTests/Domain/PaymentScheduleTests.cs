using System.Globalization;
using Payment.Domain;
using Payment.Domain.Calendar;
using Payment.Domain.Obligations;
using Payment.Domain.Payments;
using Payment.Domain.Schedules;

namespace Payment.UnitTests.Domain;

/// <summary>Payment schedule rules (spec §4.1, ADR 0014).</summary>
public sealed class PaymentScheduleTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 15, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = new(2026, 12, 1);
    private const int Alice = 1;

    // Enough of 2027–2028 for the dates below: New Year's Day 2027 (Fri), Washington's Birthday (Mon 15 Feb),
    // Memorial Day (Mon 31 May); one 2028 row so that the year is covered.
    private static readonly BusinessCalendar Calendar = new(
        [new DateOnly(2027, 1, 1), new DateOnly(2027, 2, 15), new DateOnly(2027, 5, 31), new DateOnly(2028, 1, 1)],
        [2027, 2028]
    );

    private static Money Usd(decimal amount) => Money.FromDecimal(amount);

    private static Obligation NewObligation(decimal principal) => new(1, 1, 1, "LN-1", Usd(principal), Now);

    private static PaymentSchedule Create(Obligation obligation, int count, DateOnly first) =>
        PaymentSchedule.Create(Guid.NewGuid(), obligation, count, first, Today, Calendar, Alice, Now);

    private static decimal[] Amounts(PaymentSchedule schedule, InstalmentStatus status = InstalmentStatus.Planned) =>
        schedule
            .Instalments.Where(i => i.Status == status)
            .OrderBy(i => i.Sequence)
            .Select(i => i.Amount.Amount)
            .ToArray();

    [Fact]
    public void Parts_are_rounded_down_and_the_remainder_goes_to_the_last_one()
    {
        var schedule = Create(NewObligation(1000m), 3, new DateOnly(2027, 1, 15));

        Assert.Equal([333.33m, 333.33m, 333.34m], Amounts(schedule));
        Assert.Equal(Usd(1000m), schedule.PlannedAmount);
    }

    [Fact]
    public void Monthly_dates_count_from_the_first_date_and_do_not_drift_after_a_short_month()
    {
        var schedule = Create(NewObligation(400m), 4, new DateOnly(2027, 1, 31));

        Assert.Equal(
            [
                new DateOnly(2027, 1, 31),
                new DateOnly(2027, 2, 28),
                new DateOnly(2027, 3, 31),
                new DateOnly(2027, 4, 30),
            ],
            schedule.Instalments.Select(i => i.NominalDate)
        );
    }

    [Fact]
    public void Due_dates_move_forward_from_weekends_and_holidays()
    {
        // 15 Jan 2027 is a Friday; 15 Feb is a Monday holiday → Tue 16; 15 May is a Saturday → Mon 17.
        var schedule = Create(NewObligation(500m), 5, new DateOnly(2027, 1, 15));

        Assert.Equal(
            [
                new DateOnly(2027, 1, 15),
                new DateOnly(2027, 2, 16),
                new DateOnly(2027, 3, 15),
                new DateOnly(2027, 4, 15),
                new DateOnly(2027, 5, 17),
            ],
            schedule.Instalments.Select(i => i.DueDate)
        );
    }

    [Fact]
    public void The_schedule_splits_what_is_outstanding_not_the_principal()
    {
        var obligation = NewObligation(1000m);
        Settle(obligation, 400m);

        var schedule = Create(obligation, 2, new DateOnly(2027, 1, 15));

        Assert.Equal([300m, 300m], Amounts(schedule));
    }

    [Theory]
    [InlineData(0, "invalid_instalment_count")]
    [InlineData(61, "invalid_instalment_count")]
    public void The_number_of_instalments_is_limited(int count, string code)
    {
        var error = Assert.Throws<DomainException>(() =>
            Create(NewObligation(1000m), count, new DateOnly(2027, 1, 15))
        );
        Assert.Equal(code, error.Code);
    }

    [Fact]
    public void Each_instalment_is_at_least_one_cent()
    {
        var error = Assert.Throws<DomainException>(() => Create(NewObligation(0.02m), 3, new DateOnly(2027, 1, 15)));
        Assert.Equal("instalment_too_small", error.Code);
    }

    [Fact]
    public void The_first_date_must_be_after_today()
    {
        var error = Assert.Throws<DomainException>(() => Create(NewObligation(1000m), 2, Today));
        Assert.Equal("invalid_due_date", error.Code);
    }

    [Fact]
    public void A_paid_off_obligation_gets_no_schedule()
    {
        var obligation = NewObligation(100m);
        Settle(obligation, 100m);

        var error = Assert.Throws<DomainException>(() => Create(obligation, 1, new DateOnly(2027, 1, 15)));
        Assert.Equal("obligation_not_active", error.Code);
    }

    [Fact]
    public void Early_repayment_trims_the_schedule_from_the_end()
    {
        var schedule = Create(NewObligation(1000m), 4, new DateOnly(2027, 1, 15)); // 4 × 250

        Assert.True(schedule.FitTo(Usd(400m), Now)); // 600 paid early

        Assert.Equal([250m, 150m], Amounts(schedule));
        Assert.Equal(
            [3, 4],
            schedule.Instalments.Where(i => i.Status == InstalmentStatus.Removed).Select(i => i.Sequence)
        );
        Assert.Equal(Usd(400m), schedule.PlannedAmount);
    }

    [Fact]
    public void Paying_everything_removes_every_instalment()
    {
        var schedule = Create(NewObligation(1000m), 4, new DateOnly(2027, 1, 15));

        schedule.FitTo(Money.Zero, Now);

        Assert.All(schedule.Instalments, i => Assert.Equal(InstalmentStatus.Removed, i.Status));
    }

    [Fact]
    public void A_schedule_within_the_outstanding_amount_is_left_alone()
    {
        var schedule = Create(NewObligation(1000m), 4, new DateOnly(2027, 1, 15));
        schedule.CancelInstalment(schedule.Instalments[3].Id, Alice, Now); // planned 750

        Assert.False(schedule.FitTo(Usd(800m), Now));
        Assert.Equal([250m, 250m, 250m], Amounts(schedule));
    }

    [Fact]
    public void Trimming_follows_due_dates_not_creation_order()
    {
        var schedule = Create(NewObligation(1000m), 4, new DateOnly(2027, 1, 15));
        // Instalment 1 moved after instalment 4: it is now the latest, so it is trimmed first.
        schedule.ChangeInstalment(
            schedule.Instalments[0].Id,
            new DateOnly(2027, 6, 1),
            Usd(250m),
            Usd(1000m),
            Today,
            Calendar,
            Alice,
            Now
        );

        schedule.FitTo(Usd(900m), Now);

        Assert.Equal([150m, 250m, 250m, 250m], Amounts(schedule));
    }

    [Fact]
    public void An_operator_moves_an_instalment_and_changes_its_amount()
    {
        var schedule = Create(NewObligation(1000m), 4, new DateOnly(2027, 1, 15));
        var second = schedule.Instalments[1];

        schedule.ChangeInstalment(second.Id, new DateOnly(2027, 2, 19), Usd(100m), Usd(1000m), Today, Calendar, 2, Now);

        Assert.Equal(new DateOnly(2027, 2, 19), second.DueDate);
        Assert.Equal(new DateOnly(2027, 2, 19), second.NominalDate);
        Assert.Equal(Usd(100m), second.Amount);
        Assert.Equal(2, second.UpdatedByOperatorId);
        Assert.Equal(Usd(850m), schedule.PlannedAmount); // less than outstanding is allowed
    }

    [Fact]
    public void Planned_instalments_may_not_add_up_to_more_than_is_outstanding()
    {
        var schedule = Create(NewObligation(1000m), 4, new DateOnly(2027, 1, 15));

        var error = Assert.Throws<DomainException>(() =>
            schedule.ChangeInstalment(
                schedule.Instalments[0].Id,
                new DateOnly(2027, 1, 15),
                Usd(250.01m),
                Usd(1000m),
                Today,
                Calendar,
                Alice,
                Now
            )
        );

        Assert.Equal("schedule_exceeds_outstanding", error.Code);
        Assert.Equal(Usd(250m), schedule.Instalments[0].Amount);
    }

    [Theory]
    [InlineData("2027-01-16", "not_a_business_day")] // Saturday
    [InlineData("2027-02-15", "not_a_business_day")] // Washington's Birthday
    [InlineData("2026-12-01", "invalid_due_date")] // today
    [InlineData("2029-01-15", "calendar_not_available")]
    public void An_instalment_is_due_on_a_future_working_day(string date, string code)
    {
        var schedule = Create(NewObligation(1000m), 4, new DateOnly(2027, 1, 15));

        var error = Assert.Throws<DomainException>(() =>
            schedule.ChangeInstalment(
                schedule.Instalments[0].Id,
                DateOnly.Parse(date, CultureInfo.InvariantCulture),
                Usd(250m),
                Usd(1000m),
                Today,
                Calendar,
                Alice,
                Now
            )
        );

        Assert.Equal(code, error.Code);
    }

    [Fact]
    public void A_cancelled_instalment_stays_owed_and_cannot_be_edited()
    {
        var schedule = Create(NewObligation(1000m), 4, new DateOnly(2027, 1, 15));
        var first = schedule.Instalments[0];

        Assert.True(schedule.CancelInstalment(first.Id, Alice, Now));
        Assert.False(schedule.CancelInstalment(first.Id, Alice, Now)); // a repeat is not an error

        Assert.Equal(Usd(750m), schedule.PlannedAmount);
        var error = Assert.Throws<DomainException>(() =>
            schedule.ChangeInstalment(
                first.Id,
                new DateOnly(2027, 1, 15),
                Usd(250m),
                Usd(1000m),
                Today,
                Calendar,
                Alice,
                Now
            )
        );
        Assert.Equal("instalment_not_planned", error.Code);
    }

    [Fact]
    public void A_removed_instalment_cannot_be_cancelled()
    {
        var schedule = Create(NewObligation(1000m), 4, new DateOnly(2027, 1, 15));
        schedule.FitTo(Usd(750m), Now);

        var error = Assert.Throws<DomainException>(() =>
            schedule.CancelInstalment(schedule.Instalments[3].Id, Alice, Now)
        );
        Assert.Equal("instalment_not_planned", error.Code);
    }

    [Fact]
    public void Editing_a_removed_instalment_says_so_before_judging_the_new_values()
    {
        var schedule = Create(NewObligation(1000m), 4, new DateOnly(2027, 1, 15));
        schedule.FitTo(Usd(750m), Now); // instalment 4 removed

        var error = Assert.Throws<DomainException>(() =>
            schedule.ChangeInstalment(
                schedule.Instalments[3].Id,
                new DateOnly(2027, 1, 16), // a Saturday: would be not_a_business_day
                Usd(250m),
                Usd(1000m),
                Today,
                Calendar,
                Alice,
                Now
            )
        );

        Assert.Equal("instalment_not_planned", error.Code);
    }

    [Fact]
    public void A_huge_amount_is_refused_as_too_much_not_an_overflow()
    {
        var schedule = Create(NewObligation(1000m), 4, new DateOnly(2027, 1, 15));

        var error = Assert.Throws<DomainException>(() =>
            schedule.ChangeInstalment(
                schedule.Instalments[0].Id,
                new DateOnly(2027, 1, 15),
                Usd(Money.MaxAbsoluteAmount),
                Usd(1000m),
                Today,
                Calendar,
                Alice,
                Now
            )
        );

        Assert.Equal("schedule_exceeds_outstanding", error.Code);
    }

    private static readonly DateOnly OnFirstDue = new(2027, 1, 15);

    [Fact]
    public void A_debit_charges_its_instalment_then_pays_it_or_misses_it()
    {
        var schedule = Create(NewObligation(1000m), 4, new DateOnly(2027, 1, 15));
        var (first, second) = (schedule.Instalments[0], schedule.Instalments[1]);
        var (paid, declined) = (Guid.NewGuid(), Guid.NewGuid());

        schedule.StartCharge(first.Id, paid, Now);
        schedule.StartCharge(second.Id, declined, Now);
        Assert.Equal(InstalmentStatus.Charging, first.Status);
        Assert.Equal(Usd(1000m), schedule.PlannedAmount); // still to collect

        schedule.ApplyPayment(paid, first.Id, succeeded: true, Usd(250m), Usd(750m), OnFirstDue, Now);
        schedule.ApplyPayment(declined, second.Id, succeeded: false, Usd(250m), Usd(750m), OnFirstDue, Now);

        Assert.Equal((InstalmentStatus.Paid, InstalmentStatus.Missed), (first.Status, second.Status));
        Assert.Equal(Usd(750m), schedule.PlannedAmount); // a missed instalment is still owed
    }

    [Fact]
    public void Only_a_planned_instalment_is_debited()
    {
        var schedule = Create(NewObligation(1000m), 4, new DateOnly(2027, 1, 15));
        schedule.StartCharge(schedule.Instalments[0].Id, Guid.NewGuid(), Now);

        var error = Assert.Throws<DomainException>(() =>
            schedule.StartCharge(schedule.Instalments[0].Id, Guid.NewGuid(), Now)
        );

        Assert.Equal("instalment_not_planned", error.Code);
    }

    [Fact]
    public void A_customers_payment_covers_due_instalments_first_then_trims_from_the_end()
    {
        var schedule = Create(NewObligation(1000m), 4, new DateOnly(2027, 1, 15));

        // 400 paid on the first due date, outstanding now 600: January (250) is covered, 150 is early repayment.
        schedule.ApplyPayment(Guid.NewGuid(), null, succeeded: true, Usd(400m), Usd(600m), OnFirstDue, Now);

        Assert.Equal(
            [
                (InstalmentStatus.Paid, 250m),
                (InstalmentStatus.Planned, 250m),
                (InstalmentStatus.Planned, 250m),
                (InstalmentStatus.Planned, 100m),
            ],
            schedule.Instalments.OrderBy(i => i.Sequence).Select(i => (i.Status, i.Amount.Amount))
        );
    }

    [Fact]
    public void A_partial_payment_lowers_the_due_instalment()
    {
        var schedule = Create(NewObligation(1000m), 4, new DateOnly(2027, 1, 15));

        schedule.ApplyPayment(Guid.NewGuid(), null, succeeded: true, Usd(100m), Usd(900m), OnFirstDue, Now);

        Assert.Equal(
            (InstalmentStatus.Planned, 150m),
            (schedule.Instalments[0].Status, schedule.Instalments[0].Amount.Amount)
        );
        Assert.Equal(Usd(900m), schedule.PlannedAmount);
    }

    [Fact]
    public void Trimming_never_touches_an_instalment_being_debited()
    {
        var schedule = Create(NewObligation(1000m), 2, new DateOnly(2027, 1, 15)); // 2 × 500
        schedule.StartCharge(schedule.Instalments[1].Id, Guid.NewGuid(), Now); // the later one is in flight

        schedule.FitTo(Usd(600m), Now);

        Assert.Equal(
            (InstalmentStatus.Planned, 100m),
            (schedule.Instalments[0].Status, schedule.Instalments[0].Amount.Amount)
        );
        Assert.Equal(
            (InstalmentStatus.Charging, 500m),
            (schedule.Instalments[1].Status, schedule.Instalments[1].Amount.Amount)
        );
    }

    [Fact]
    public void A_missed_instalment_is_rescheduled_by_an_operator()
    {
        var schedule = Create(NewObligation(1000m), 4, new DateOnly(2027, 1, 15));
        var first = schedule.Instalments[0];
        var debit = Guid.NewGuid();
        schedule.StartCharge(first.Id, debit, Now);
        schedule.ApplyPayment(debit, first.Id, succeeded: false, Usd(250m), Usd(1000m), OnFirstDue, Now);

        schedule.ChangeInstalment(
            first.Id,
            new DateOnly(2027, 1, 19),
            Usd(250m),
            Usd(1000m),
            Today,
            Calendar,
            Alice,
            Now
        );

        Assert.Equal((InstalmentStatus.Planned, new DateOnly(2027, 1, 19)), (first.Status, first.DueDate));
    }

    private static void Settle(Obligation obligation, decimal amount)
    {
        var payment = CustomerPayment.Create(obligation, Alice, Usd(amount), Now);
        payment.Complete(obligation, succeeded: true, "prov-1", null, Now);
    }
}
