using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Payment.Api.Background;
using Payment.Application.Identities;
using Payment.Application.Mandates;
using Payment.Application.Payments;
using Payment.Application.Persistence;
using Payment.Application.Schedules;
using Payment.Domain.Payments;
using Payment.Domain.Schedules;
using Payment.TestInfrastructure;

namespace Payment.IntegrationTests.Schedules;

/// <summary>
/// Scheduled debits (phase 6c, ADR 0016). The clock starts on 1 Dec 2026 (to create schedules) and moves to the
/// first due date (Fri 15 Jan 2027, New York) to debit.
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class ScheduledDebitTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    private static readonly DateOnly FirstDate = new(2027, 1, 15);
    private static readonly DateTimeOffset OnFirstDueDate = new(2027, 1, 15, 15, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.Zero));

    protected override TimeProvider Time => _clock;

    [Fact]
    public async Task A_due_instalment_is_debited_under_the_mandate_and_paid_when_the_debit_succeeds()
    {
        var (obligationId, mandate, schedule) = await ScheduleWithMandateAsync(1000m, 4);
        _clock.SetUtcNow(OnFirstDueDate);

        var outcomes = await RunJobAsync();

        Assert.Equal(1, outcomes.GetValueOrDefault(CollectionOutcome.Charged));
        var first = schedule.Instalments[0];
        var debit = await PaymentOfAsync(first.Id);
        Assert.Equal((PaymentStatus.Processing, 250m), (debit.Status, debit.Amount.Amount));
        Assert.Equal(mandate.Id, debit.MandateId);
        // The provider was told the mandate behind the debit, so it can refuse a revoked one.
        Assert.Equal(mandate.ProviderMandateId, Provider.Routings[debit.Id].ProviderMandateId);
        Assert.Equal(InstalmentStatus.Charging, await InstalmentStatusAsync(first.Id));
        Assert.Equal(250m, (await ReadObligationAsync(obligationId)).ReservedAmount.Amount);

        using (var succeeded = await SendWebhookAsync(debit.Id, "succeeded"))
        {
            Assert.Equal(HttpStatusCode.NoContent, succeeded.StatusCode);
        }

        Assert.Equal(InstalmentStatus.Paid, await InstalmentStatusAsync(first.Id));
        var stored = await ReadScheduleAsync(obligationId);
        Assert.Equal(750m, stored.PlannedAmount.Amount);
        Assert.Equal(750m, (await ReadObligationAsync(obligationId)).OutstandingAmount.Amount);
        Assert.All(stored.Instalments.Where(i => i.Sequence > 1), i =>
            Assert.Equal(InstalmentStatus.Planned, i.Status)
        );

        using var client = ClientFor();
        var shown = await client.GetFromJsonAsync<PaymentDetails>($"/api/payments/{debit.Id}", Json, Ct);
        Assert.Equal(("system", first.Id), (shown!.CreatedBy, shown.InstalmentId));
    }

    [Fact]
    public async Task Running_again_after_a_restart_never_debits_an_instalment_twice()
    {
        var (_, _, schedule) = await ScheduleWithMandateAsync(1000m, 4);
        _clock.SetUtcNow(OnFirstDueDate);

        var first = await RunJobAsync();
        var second = await RunJobAsync(); // the job restarted: the same instalment is due again

        Assert.Equal(1, first.GetValueOrDefault(CollectionOutcome.Charged));
        Assert.Equal(0, second.GetValueOrDefault(CollectionOutcome.Charged));
        Assert.Equal(1, await DebitCountAsync(schedule.Instalments[0].Id));
    }

    [Fact]
    public async Task A_declined_debit_misses_the_instalment_until_an_operator_reschedules_it()
    {
        var (obligationId, _, schedule) = await ScheduleWithMandateAsync(1000m, 4);
        var first = schedule.Instalments[0];
        _clock.SetUtcNow(OnFirstDueDate);
        await RunJobAsync();
        var debit = await PaymentOfAsync(first.Id);
        using (await SendWebhookAsync(debit.Id, "declined", "insufficient_funds")) { }

        Assert.Equal(InstalmentStatus.Missed, await InstalmentStatusAsync(first.Id));
        Assert.Equal(0, (await RunJobAsync()).GetValueOrDefault(CollectionOutcome.Charged)); // not retried by itself
        Assert.Equal(1000m, (await ReadScheduleAsync(obligationId)).PlannedAmount.Amount); // still owed

        // The operator moves it to Tue 19 Jan (Mon 18 is MLK Day); that day it is debited again (the declined debit freed it).
        using (var moved = await PutInstalmentAsync(obligationId, first.Id, new DateOnly(2027, 1, 19), 250m))
        {
            Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
        }

        _clock.SetUtcNow(new DateTimeOffset(2027, 1, 19, 15, 0, 0, TimeSpan.Zero));
        Assert.Equal(1, (await RunJobAsync()).GetValueOrDefault(CollectionOutcome.Charged));
        Assert.Equal(2, await DebitCountAsync(first.Id, includeFailed: true));
    }

    [Fact]
    public async Task Nothing_is_debited_without_an_active_mandate()
    {
        var withoutMandate = await CreateObligationAsync(1000m);
        await CreateScheduleAsync(withoutMandate, 4, FirstDate);
        var (revokedId, revoked, _) = await ScheduleWithMandateAsync(1000m, 4);
        using (await RevokeAsync(revokedId, mandateId: revoked.Id)) { }
        _clock.SetUtcNow(OnFirstDueDate);

        await RunJobAsync();

        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        Assert.False(
            await db.Payments.AnyAsync(p => p.ObligationId == withoutMandate || p.ObligationId == revokedId, Ct)
        );
    }

    [Fact]
    public async Task A_customers_own_payment_covers_the_due_instalment_so_it_is_not_debited_too()
    {
        var (obligationId, _, schedule) = await ScheduleWithMandateAsync(1000m, 4);
        _clock.SetUtcNow(OnFirstDueDate);

        await CreateSucceededPaymentAsync(obligationId, 250m); // the customer paid January themselves

        Assert.Equal(InstalmentStatus.Paid, await InstalmentStatusAsync(schedule.Instalments[0].Id));
        Assert.Equal(0, (await RunJobAsync()).GetValueOrDefault(CollectionOutcome.Charged));
        // The rest of the schedule is as agreed: nothing was trimmed from the end.
        var stored = await ReadScheduleAsync(obligationId);
        Assert.Equal(
            [InstalmentStatus.Paid, InstalmentStatus.Planned, InstalmentStatus.Planned, InstalmentStatus.Planned],
            stored.Instalments.OrderBy(i => i.Sequence).Select(i => i.Status)
        );
    }

    [Fact]
    public async Task A_payment_larger_than_what_is_due_covers_it_and_trims_the_rest_from_the_end()
    {
        var (obligationId, _, _) = await ScheduleWithMandateAsync(1000m, 4);
        _clock.SetUtcNow(OnFirstDueDate);

        await CreateSucceededPaymentAsync(obligationId, 400m); // January (250) + 150 early

        var stored = await ReadScheduleAsync(obligationId);
        Assert.Equal(
            [
                (InstalmentStatus.Paid, 250m),
                (InstalmentStatus.Planned, 250m),
                (InstalmentStatus.Planned, 250m),
                (InstalmentStatus.Planned, 100m),
            ],
            stored.Instalments.OrderBy(i => i.Sequence).Select(i => (i.Status, i.Amount.Amount))
        );
    }

    [Fact]
    public async Task Not_enough_available_leaves_the_instalment_for_the_next_run()
    {
        var (obligationId, _, schedule) = await ScheduleWithMandateAsync(1000m, 4);
        await CreatePaymentAsync(obligationId, 900m); // in flight: only 100 available
        _clock.SetUtcNow(OnFirstDueDate);

        var outcomes = await RunJobAsync();

        Assert.Equal(1, outcomes.GetValueOrDefault(CollectionOutcome.InsufficientAvailable));
        Assert.Equal(InstalmentStatus.Planned, await InstalmentStatusAsync(schedule.Instalments[0].Id));
        Assert.Equal(900m, (await ReadObligationAsync(obligationId)).ReservedAmount.Amount);
    }

    [Fact]
    public async Task A_faster_payment_travels_on_the_faster_route_and_is_a_different_request_under_a_key()
    {
        var obligationId = await CreateObligationAsync(1000m);
        using var client = ClientFor();
        var key = Guid.NewGuid().ToString();

        using var faster = await PostAsync(client, key, obligationId, 100m, faster: true);
        var payment = (await faster.Content.ReadFromJsonAsync<PaymentDetails>(Json, Ct))!;
        using var standardUnderSameKey = await PostAsync(client, key, obligationId, 100m, faster: false);

        Assert.True(payment.Faster);
        Assert.True(Provider.Routings[payment.Id].Faster);
        Assert.Equal(HttpStatusCode.Conflict, standardUnderSameKey.StatusCode);
        Assert.Equal("idempotency_key_reused", await ProblemCodeAsync(standardUnderSameKey));
    }

    [Fact]
    public async Task The_system_operator_is_not_a_dashboard_user()
    {
        using var asSystem = ClientFor(@operator: "system");
        var obligationId = await CreateObligationAsync(100m);

        using var response = await PostPaymentAsync(asSystem, obligationId, 10m);
        using var anonymous = ClientFor(partner: null, @operator: null);
        var identities = await anonymous.GetFromJsonAsync<List<PartnerIdentity>>("/api/identities", Json, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.DoesNotContain(identities!.SelectMany(p => p.Operators), o => o.Code == "system");
    }

    private async Task<(int ObligationId, MandateDetails Mandate, ScheduleDetails Schedule)> ScheduleWithMandateAsync(
        decimal principal,
        int instalments
    )
    {
        var obligationId = await CreateObligationAsync(principal);
        var schedule = await CreateScheduleAsync(obligationId, instalments, FirstDate);
        using var created = await PostMandateAsync(obligationId, "6789");
        var mandate = (await created.Content.ReadFromJsonAsync<MandateDetails>(Json, Ct))!;
        return (obligationId, mandate, schedule);
    }

    private async Task<Dictionary<CollectionOutcome, int>> RunJobAsync()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<CollectionJob>().RunAsync(Ct);
    }

    private async Task<CustomerPayment> PaymentOfAsync(Guid instalmentId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db.Payments.AsNoTracking().SingleAsync(p => p.InstalmentId == instalmentId, Ct);
    }

    private async Task<int> DebitCountAsync(Guid instalmentId, bool includeFailed = false)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db.Payments.CountAsync(
            p => p.InstalmentId == instalmentId && (includeFailed || p.Status != PaymentStatus.Failed),
            Ct
        );
    }

    private async Task<InstalmentStatus> InstalmentStatusAsync(Guid instalmentId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db.ScheduledInstalments.Where(i => i.Id == instalmentId).Select(i => i.Status).SingleAsync(Ct);
    }

    private static async Task<HttpResponseMessage> PostAsync(
        HttpClient client,
        string key,
        int obligationId,
        decimal amount,
        bool faster
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/payments")
        {
            Content = JsonContent.Create(
                new
                {
                    obligationId,
                    amount,
                    currency = "USD",
                    faster,
                }
            ),
        };
        request.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(request, Ct);
    }
}
