using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Payment.Application.Persistence;
using Payment.Application.Schedules;
using Payment.Domain.Schedules;
using Payment.TestInfrastructure;

namespace Payment.IntegrationTests.Schedules;

/// <summary>Payment schedules over HTTP (spec §4.1, ADR 0014), on a fixed clock: today is 1 Dec 2026 in New York.</summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class PaymentScheduleTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    private static readonly DateOnly FirstDate = new(2027, 1, 15); // a Friday

    protected override TimeProvider Time { get; } =
        new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task Creating_a_schedule_splits_the_outstanding_amount_into_monthly_instalments_on_working_days()
    {
        var obligationId = await CreateObligationAsync(1000m);

        using var response = await PostScheduleAsync(obligationId, 3, FirstDate);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal($"/api/obligations/{obligationId}/schedule", response.Headers.Location?.OriginalString);
        var schedule = await ReadScheduleResponseAsync(response);
        Assert.Equal("alice", schedule.CreatedBy);
        Assert.Equal([333.33m, 333.33m, 333.34m], schedule.Instalments.Select(i => i.Amount));
        // 15 Feb 2027 is Washington's Birthday (seeded holiday): due the next working day.
        Assert.Equal(
            [new DateOnly(2027, 1, 15), new DateOnly(2027, 2, 16), new DateOnly(2027, 3, 15)],
            schedule.Instalments.Select(i => i.DueDate)
        );
        Assert.Equal(new DateOnly(2027, 2, 15), schedule.Instalments[1].NominalDate);
        Assert.Equal(
            (1000m, 1000m, 0m),
            (schedule.OutstandingAmount, schedule.PlannedAmount, schedule.UnscheduledAmount)
        );

        using var client = ClientFor();
        var read = await client.GetFromJsonAsync<ScheduleDetails>(
            $"/api/obligations/{obligationId}/schedule",
            Json,
            Ct
        );
        Assert.Equal(schedule.Id, read!.Id);
        Assert.Equal(schedule.Instalments.Select(i => i.Id), read.Instalments.Select(i => i.Id));
    }

    [Fact]
    public async Task A_repeat_with_the_same_key_replays_and_different_content_under_it_is_refused()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var key = Guid.NewGuid().ToString();
        using var first = await PostScheduleAsync(obligationId, 3, FirstDate, key);
        var created = await ReadScheduleResponseAsync(first);

        using var repeat = await PostScheduleAsync(obligationId, 3, FirstDate, key);
        Assert.Equal(HttpStatusCode.Created, repeat.StatusCode);
        Assert.True(repeat.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal(created.Id, (await ReadScheduleResponseAsync(repeat)).Id);

        using var different = await PostScheduleAsync(obligationId, 4, FirstDate, key);
        Assert.Equal(HttpStatusCode.Conflict, different.StatusCode);
        Assert.Equal("idempotency_key_reused", await ProblemCodeAsync(different));
        Assert.Equal(1, await ScheduleCountAsync(obligationId));
    }

    [Fact]
    public async Task An_obligation_has_one_schedule_and_refusing_a_second_does_not_consume_its_key()
    {
        var obligationId = await CreateObligationAsync(1000m);
        using (var first = await PostScheduleAsync(obligationId, 3, FirstDate))
        {
            Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        }

        var key = Guid.NewGuid().ToString();
        using var second = await PostScheduleAsync(obligationId, 6, FirstDate, key);

        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("schedule_already_exists", await ProblemCodeAsync(second));
        Assert.Equal(1, await ScheduleCountAsync(obligationId));

        // The refusal rolled the key back: it is free for another obligation.
        var otherId = await CreateObligationAsync(500m);
        using var reused = await PostScheduleAsync(otherId, 2, FirstDate, key);
        Assert.Equal(HttpStatusCode.Created, reused.StatusCode);
    }

    [Theory]
    [InlineData(3, "2026-12-01", HttpStatusCode.BadRequest, "invalid_due_date")] // today
    [InlineData(0, "2027-01-15", HttpStatusCode.BadRequest, "invalid_instalment_count")]
    [InlineData(61, "2027-01-15", HttpStatusCode.BadRequest, "invalid_instalment_count")]
    [InlineData(3, "2040-01-15", HttpStatusCode.BadRequest, "calendar_not_available")]
    public async Task Invalid_schedules_are_refused(int count, string firstDate, HttpStatusCode status, string code)
    {
        var obligationId = await CreateObligationAsync(1000m);

        using var response = await PostScheduleAsync(obligationId, count, DateOnly.ParseExact(firstDate, "yyyy-MM-dd"));

        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, await ProblemCodeAsync(response));
        Assert.Equal(0, await ScheduleCountAsync(obligationId));
    }

    [Fact]
    public async Task Creating_needs_a_key_and_an_operator()
    {
        var obligationId = await CreateObligationAsync(1000m);

        using var noKey = await PostScheduleAsync(obligationId, 3, FirstDate, sendKey: false);
        Assert.Equal(HttpStatusCode.BadRequest, noKey.StatusCode);
        Assert.Equal("idempotency_key_required", await ProblemCodeAsync(noKey));

        using var anonymous = ClientFor(@operator: null);
        using var noOperator = await PostScheduleAsync(obligationId, 3, FirstDate, client: anonymous);
        Assert.Equal(HttpStatusCode.Unauthorized, noOperator.StatusCode);
    }

    [Fact]
    public async Task Another_partner_sees_neither_the_obligation_nor_its_schedule()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var schedule = await CreateScheduleAsync(obligationId, 3, FirstDate);
        using var globex = ClientFor("globex", "carol");

        using var read = await globex.GetAsync($"/api/obligations/{obligationId}/schedule", Ct);
        using var create = await PostScheduleAsync(obligationId, 3, FirstDate, client: globex);
        using var change = await PutInstalmentAsync(obligationId, schedule.Instalments[0].Id, FirstDate, 1m, globex);
        using var cancel = await CancelInstalmentAsync(obligationId, schedule.Instalments[0].Id, globex);

        Assert.All([read, create, change, cancel], r => Assert.Equal(HttpStatusCode.NotFound, r.StatusCode));
    }

    [Fact]
    public async Task An_obligation_without_a_schedule_answers_404()
    {
        var obligationId = await CreateObligationAsync(1000m);
        using var client = ClientFor();

        using var response = await client.GetAsync($"/api/obligations/{obligationId}/schedule", Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task An_operator_moves_an_instalment_and_changes_its_amount()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var schedule = await CreateScheduleAsync(obligationId, 4, FirstDate);
        var second = schedule.Instalments[1];
        using var bob = ClientFor(@operator: "bob");

        using var response = await PutInstalmentAsync(obligationId, second.Id, new DateOnly(2027, 2, 19), 100m, bob);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var changed = (await ReadScheduleResponseAsync(response)).Instalments.Single(i => i.Id == second.Id);
        Assert.Equal((new DateOnly(2027, 2, 19), 100m, "bob"), (changed.DueDate, changed.Amount, changed.UpdatedBy));
        var stored = await ReadScheduleAsync(obligationId);
        Assert.Equal(850m, stored.PlannedAmount.Amount);
    }

    [Theory]
    [InlineData("2027-01-16", "250.00", HttpStatusCode.BadRequest, "not_a_business_day")] // Saturday
    [InlineData("2027-07-05", "250.00", HttpStatusCode.BadRequest, "not_a_business_day")] // Independence Day observed
    [InlineData("2026-12-01", "250.00", HttpStatusCode.BadRequest, "invalid_due_date")]
    [InlineData("2027-01-15", "250.001", HttpStatusCode.BadRequest, "validation_failed")]
    [InlineData("2027-01-15", "0", HttpStatusCode.BadRequest, "invalid_amount")]
    [InlineData("2027-01-15", "250.01", HttpStatusCode.Conflict, "schedule_exceeds_outstanding")]
    public async Task Invalid_changes_are_refused_and_change_nothing(
        string dueDate,
        string amount,
        HttpStatusCode status,
        string code
    )
    {
        var obligationId = await CreateObligationAsync(1000m);
        var schedule = await CreateScheduleAsync(obligationId, 4, FirstDate);
        var first = schedule.Instalments[0];

        using var response = await PutInstalmentAsync(
            obligationId,
            first.Id,
            DateOnly.ParseExact(dueDate, "yyyy-MM-dd"),
            decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture)
        );

        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, await ProblemCodeAsync(response));
        var stored = (await ReadScheduleAsync(obligationId)).Instalments.Single(i => i.Id == first.Id);
        Assert.Equal((FirstDate, 250m), (stored.DueDate, stored.Amount.Amount));
    }

    [Fact]
    public async Task A_cancelled_instalment_stays_owed_and_cancelling_again_is_not_an_error()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var schedule = await CreateScheduleAsync(obligationId, 4, FirstDate);
        var first = schedule.Instalments[0];

        using var cancelled = await CancelInstalmentAsync(obligationId, first.Id);
        using var again = await CancelInstalmentAsync(obligationId, first.Id);

        Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        var result = await ReadScheduleResponseAsync(again);
        Assert.Equal(InstalmentStatus.Cancelled, result.Instalments.Single(i => i.Id == first.Id).Status);
        Assert.Equal((750m, 250m), (result.PlannedAmount, result.UnscheduledAmount));

        using var edit = await PutInstalmentAsync(obligationId, first.Id, FirstDate, 250m);
        Assert.Equal(HttpStatusCode.Conflict, edit.StatusCode);
        Assert.Equal("instalment_not_planned", await ProblemCodeAsync(edit));
    }

    [Fact]
    public async Task Changing_an_instalment_that_does_not_exist_answers_404()
    {
        var obligationId = await CreateObligationAsync(1000m);
        await CreateScheduleAsync(obligationId, 2, FirstDate);

        using var change = await PutInstalmentAsync(obligationId, Guid.NewGuid(), FirstDate, 1m);
        using var cancel = await CancelInstalmentAsync(obligationId, Guid.NewGuid());

        Assert.Equal(HttpStatusCode.NotFound, change.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, cancel.StatusCode);
    }

    [Fact]
    public async Task An_early_repayment_trims_the_schedule_from_the_end()
    {
        var obligationId = await CreateObligationAsync(1000m);
        await CreateScheduleAsync(obligationId, 4, FirstDate); // 4 × 250

        await CreateSucceededPaymentAsync(obligationId, 600m);

        var schedule = await ReadScheduleAsync(obligationId);
        Assert.Equal(
            [
                (1, InstalmentStatus.Planned, 250m),
                (2, InstalmentStatus.Planned, 150m),
                (3, InstalmentStatus.Removed, 250m),
                (4, InstalmentStatus.Removed, 250m),
            ],
            schedule.Instalments.OrderBy(i => i.Sequence).Select(i => (i.Sequence, i.Status, i.Amount.Amount))
        );
        Assert.All(schedule.Instalments.Where(i => i.Sequence > 1), i => Assert.Null(i.UpdatedByOperatorId));
    }

    [Fact]
    public async Task Paying_off_early_removes_every_instalment()
    {
        var obligationId = await CreateObligationAsync(1000m);
        await CreateScheduleAsync(obligationId, 4, FirstDate);

        await CreateSucceededPaymentAsync(obligationId, 1000m);

        Assert.All((await ReadScheduleAsync(obligationId)).Instalments, i =>
            Assert.Equal(InstalmentStatus.Removed, i.Status)
        );
    }

    [Fact]
    public async Task Payments_in_flight_and_declined_payments_leave_the_schedule_alone()
    {
        var obligationId = await CreateObligationAsync(1000m);
        await CreateScheduleAsync(obligationId, 4, FirstDate);

        var payment = await CreatePaymentAsync(obligationId, 300m); // Processing: not paid yet
        Assert.Equal(1000m, (await ReadScheduleAsync(obligationId)).PlannedAmount.Amount);

        using (var declined = await SendWebhookAsync(payment.Id, "declined", "insufficient_funds"))
        {
            Assert.Equal(HttpStatusCode.NoContent, declined.StatusCode);
        }

        var schedule = await ReadScheduleAsync(obligationId);
        Assert.All(schedule.Instalments, i =>
            Assert.Equal((InstalmentStatus.Planned, 250m), (i.Status, i.Amount.Amount))
        );
    }

    [Fact]
    public async Task A_schedule_created_while_a_payment_is_in_flight_is_trimmed_when_it_succeeds()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreatePaymentAsync(obligationId, 300m);
        await CreateScheduleAsync(obligationId, 4, FirstDate); // splits the outstanding 1000: the payment may still fail

        using (var succeeded = await SendWebhookAsync(payment.Id, "succeeded"))
        {
            Assert.Equal(HttpStatusCode.NoContent, succeeded.StatusCode);
        }

        Assert.Equal(700m, (await ReadScheduleAsync(obligationId)).PlannedAmount.Amount);
    }

    [Fact]
    public async Task The_migration_seeds_the_Federal_Reserve_holidays()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();

        var holidays = await db.BankHolidays.AsNoTracking().ToListAsync(Ct);

        Assert.Equal(110, holidays.Count); // 11 a year, 2026–2035
        Assert.Contains(holidays, h => h.Date == new DateOnly(2027, 7, 5) && h.Name == "Independence Day");
        Assert.DoesNotContain(holidays, h => h.Date == new DateOnly(2027, 12, 24)); // Christmas on a Saturday
        // Every seeded year has the eleven federal holidays by name, so each is a known year.
        var calendar = Payment.Domain.Calendar.BusinessCalendar.FromHolidays(
            holidays.Select(h => (h.Date, h.Name)).ToList()
        );
        Assert.All(Enumerable.Range(2026, 10), year => Assert.True(calendar.Covers(new DateOnly(year, 6, 1))));
    }
}
