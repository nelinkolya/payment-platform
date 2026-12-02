using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Payment.Api.Background;
using Payment.Application.Abstractions;
using Payment.Application.Common;
using Payment.Application.Identities;
using Payment.Application.Mandates;
using Payment.Application.Messaging;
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

    // The worker must not dispatch on its own: the tests dispatch the job's messages themselves.
    protected override IReadOnlyDictionary<string, string?> Settings =>
        new Dictionary<string, string?>
        {
            ["Outbox:PollInterval"] = "01:00:00",
            ["DevelopmentApi:Enabled"] = "true", // the demo's "due now" (development tooling)
        };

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
    public async Task Development_due_now_makes_one_instalment_due_today_and_the_job_debits_it()
    {
        var (obligationId, mandate, schedule) = await ScheduleWithMandateAsync(1000m, 4);
        // The first one (15 Jan): this test leaves nothing planned that falls due on a date other tests move the
        // clock to, because the collection job debits every due instalment in the shared database, not one test's.
        var chosen = schedule.Instalments[0];
        Assert.Equal(0, (await RunJobAsync()).GetValueOrDefault(CollectionOutcome.Charged)); // nothing due yet

        using var response = await DueNowAsync(obligationId, chosen.Id, chosen.Version);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // No Hangfire in tests: the job is not triggered here; the test runs it below.
        Assert.False((await response.Content.ReadFromJsonAsync<DueNowAnswer>(Json, Ct))!.CollectionStarted);
        var after = await ReadScheduleAsync(obligationId);
        var made = after.Instalments.Single(i => i.Id == chosen.Id);
        Assert.Equal(new DateOnly(2026, 12, 1), made.DueDate);
        Assert.Equal(chosen.NominalDate, made.NominalDate); // still says where it came from
        Assert.NotEqual(chosen.Version, EntityTags.Format(made.Version)); // a change like any other (ADR 0017)
        Assert.NotNull(made.UpdatedByOperatorId); // and audited like one
        Assert.All(after.Instalments.Where(i => i.Id != chosen.Id), i =>
            Assert.Equal(schedule.Instalments.Single(s => s.Id == i.Id).DueDate, i.DueDate)
        );

        var outcomes = await RunJobAsync();

        Assert.Equal(1, outcomes.GetValueOrDefault(CollectionOutcome.Charged));
        var debit = await PaymentOfAsync(chosen.Id);
        Assert.Equal((mandate.Id, 250m), (debit.MandateId, debit.Amount.Amount));
        Assert.Equal(InstalmentStatus.Charging, await InstalmentStatusAsync(chosen.Id));
    }

    [Fact]
    public async Task Development_due_now_refuses_an_instalment_that_is_not_open_and_another_partners()
    {
        var (obligationId, _, schedule) = await ScheduleWithMandateAsync(1000m, 4);
        var first = schedule.Instalments[0];
        using (var cancelled = await CancelInstalmentAsync(obligationId, first.Id))
        {
            Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        }

        var cancelledVersion = EntityTags.Format(
            (await ReadScheduleAsync(obligationId)).Instalments.Single(i => i.Id == first.Id).Version
        );
        var second = schedule.Instalments[1];

        using var notOpen = await DueNowAsync(obligationId, first.Id, cancelledVersion);
        using var stale = await DueNowAsync(obligationId, first.Id, first.Version);
        using var withoutVersion = await DueNowAsync(obligationId, second.Id, null);
        using var globex = ClientFor("globex", "carol");
        using var foreign = await globex.SendAsync(DueNowRequest(obligationId, second.Id, second.Version), Ct);

        Assert.Equal(HttpStatusCode.Conflict, notOpen.StatusCode);
        Assert.Contains("instalment_not_planned", await notOpen.Content.ReadAsStringAsync(Ct));
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal((HttpStatusCode)428, withoutVersion.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
    }

    [Fact]
    public async Task Development_due_now_on_a_missed_instalment_plans_it_again_so_the_job_debits_it()
    {
        var (obligationId, _, schedule) = await ScheduleWithMandateAsync(1000m, 4);
        var first = schedule.Instalments[0];
        _clock.SetUtcNow(OnFirstDueDate);
        await RunJobAsync();
        using (await SendWebhookAsync((await PaymentOfAsync(first.Id)).Id, "declined", "insufficient_funds")) { }
        Assert.Equal(InstalmentStatus.Missed, await InstalmentStatusAsync(first.Id));
        var missed = (await ReadScheduleAsync(obligationId)).Instalments.Single(i => i.Id == first.Id);

        using var response = await DueNowAsync(obligationId, first.Id, EntityTags.Format(missed.Version));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(InstalmentStatus.Planned, await InstalmentStatusAsync(first.Id));
        Assert.Equal(1, (await RunJobAsync()).GetValueOrDefault(CollectionOutcome.Charged));
        Assert.Equal(InstalmentStatus.Charging, await InstalmentStatusAsync(first.Id));
    }

    private sealed record DueNowAnswer(DateOnly DueDate, bool CollectionStarted);

    private static HttpRequestMessage DueNowRequest(int obligationId, Guid instalmentId, string? version)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/dev/obligations/{obligationId}/schedule/instalments/{instalmentId}/due-now"
        );
        if (version is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", version);
        }

        return request;
    }

    private async Task<HttpResponseMessage> DueNowAsync(int obligationId, Guid instalmentId, string? version)
    {
        using var client = ClientFor();
        using var request = DueNowRequest(obligationId, instalmentId, version);
        return await client.SendAsync(request, Ct);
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

        // Not even picked: an instalment that does not fit now would otherwise head every batch.
        Assert.Equal(0, outcomes.GetValueOrDefault(CollectionOutcome.Charged));
        Assert.Equal(InstalmentStatus.Planned, await InstalmentStatusAsync(schedule.Instalments[0].Id));
        Assert.Equal(900m, (await ReadObligationAsync(obligationId)).ReservedAmount.Amount);
    }

    [Fact]
    public async Task A_debit_the_provider_refuses_for_a_revoked_mandate_misses_the_instalment_and_frees_the_money()
    {
        var (obligationId, _, schedule) = await ScheduleWithMandateAsync(1000m, 4);
        Provider.RejectAll("mandate_revoked"); // revoked at the provider before our revocation got there
        _clock.SetUtcNow(OnFirstDueDate);

        await RunJobAsync();

        var debit = await PaymentOfAsync(schedule.Instalments[0].Id, includeFailed: true);
        Assert.Equal((PaymentStatus.Failed, "mandate_revoked"), (debit.Status, debit.FailureReason));
        Assert.Equal(InstalmentStatus.Missed, await InstalmentStatusAsync(schedule.Instalments[0].Id));
        Assert.Equal(0m, (await ReadObligationAsync(obligationId)).ReservedAmount.Amount);
    }

    [Fact]
    public async Task A_debit_without_an_answer_keeps_its_instalment_charging_and_its_reservation()
    {
        var (obligationId, _, schedule) = await ScheduleWithMandateAsync(1000m, 4);
        Provider.BeUnavailable();
        _clock.SetUtcNow(OnFirstDueDate);

        await RunJobAsync();

        var debit = await PaymentOfAsync(schedule.Instalments[0].Id);
        Assert.Equal(PaymentStatus.Unknown, debit.Status); // the provider may have taken it: not Failed
        Assert.Equal(InstalmentStatus.Charging, await InstalmentStatusAsync(schedule.Instalments[0].Id));
        Assert.Equal(250m, (await ReadObligationAsync(obligationId)).ReservedAmount.Amount);
        Assert.Equal(0, (await RunJobAsync()).GetValueOrDefault(CollectionOutcome.Charged)); // not debited again
    }

    [Fact]
    public async Task A_debit_failed_by_reconciliation_misses_its_instalment()
    {
        var (_, _, schedule) = await ScheduleWithMandateAsync(1000m, 4);
        Provider.BeUnavailable();
        _clock.SetUtcNow(OnFirstDueDate);
        await RunJobAsync();
        var debit = await PaymentOfAsync(schedule.Instalments[0].Id);

        // Reconciliation's "the provider has no record" ends it through PaymentCompletion (ADR 0007 §4).
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            await scope
                .ServiceProvider.GetRequiredService<PaymentCompletion>()
                .CompleteAsync(debit.Id, false, null, "provider_has_no_record", Ct);
        }

        Assert.Equal(InstalmentStatus.Missed, await InstalmentStatusAsync(schedule.Instalments[0].Id));
    }

    [Fact]
    public async Task A_late_duplicate_webhook_changes_nothing_once_the_instalment_is_paid()
    {
        var (obligationId, _, schedule) = await ScheduleWithMandateAsync(1000m, 4);
        _clock.SetUtcNow(OnFirstDueDate);
        await RunJobAsync();
        var debit = await PaymentOfAsync(schedule.Instalments[0].Id);
        using (await SendWebhookAsync(debit.Id, "succeeded")) { }

        using (var duplicate = await SendWebhookAsync(debit.Id, "succeeded"))
        using (
            var contradicting = await SendWebhookAsync(
                debit.Id,
                "declined",
                "insufficient_funds",
                eventId: "late-decline"
            )
        )
        {
            Assert.Equal(HttpStatusCode.NoContent, duplicate.StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, contradicting.StatusCode);
        }

        Assert.Equal(InstalmentStatus.Paid, await InstalmentStatusAsync(schedule.Instalments[0].Id));
        Assert.Equal(750m, (await ReadObligationAsync(obligationId)).OutstandingAmount.Amount);
    }

    [Fact]
    public async Task A_refusal_after_a_send_that_may_have_reached_the_provider_is_not_taken_as_final()
    {
        // The process died after the provider accepted, before the answer was recorded: the message was sent
        // (SentAt) but no attempt was counted. The retry is refused (e.g. a simulated 400): that proves nothing.
        var (obligationId, _, schedule) = await ScheduleWithMandateAsync(1000m, 4);
        _clock.SetUtcNow(OnFirstDueDate);
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<CollectionJob>().RunAsync(Ct); // queued, not sent
            var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            await db
                .OutboxMessages.Where(m => m.ProcessedAt == null && m.Type == OutboxMessage.SubmitPayment)
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.SentAt, DateTimeOffset.UtcNow), Ct);
        }

        Provider.RejectAll("provider_rejected_400");
        await RunJobAsync();

        var debit = await PaymentOfAsync(schedule.Instalments[0].Id);
        Assert.Equal(PaymentStatus.Unknown, debit.Status); // not Failed: the reservation stays
        Assert.Equal(InstalmentStatus.Charging, await InstalmentStatusAsync(schedule.Instalments[0].Id));
        Assert.Equal(250m, (await ReadObligationAsync(obligationId)).ReservedAmount.Amount);
    }

    [Fact]
    public async Task The_database_allows_one_live_debit_per_instalment()
    {
        var (obligationId, mandate, schedule) = await ScheduleWithMandateAsync(1000m, 4);
        _clock.SetUtcNow(OnFirstDueDate);
        await RunJobAsync();
        var instalmentId = schedule.Instalments[0].Id;

        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        db.Payments.Add(
            CustomerPayment.CreateScheduled(
                AcmePartnerId,
                obligationId,
                4,
                Payment.Domain.Money.FromDecimal(1m),
                instalmentId,
                mandate.Id,
                DateTimeOffset.UtcNow
            )
        );
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        Assert.True(SqlServerErrors.IsUniqueKeyViolation(error)); // UX_Payments_Instalment_Live

        // A failed debit does not count: after the decline the instalment may be debited again.
        db.ChangeTracker.Clear();
        var live = await PaymentOfAsync(instalmentId);
        using (await SendWebhookAsync(live.Id, "declined", "insufficient_funds")) { }
        db.Payments.Add(
            CustomerPayment.CreateScheduled(
                AcmePartnerId,
                obligationId,
                4,
                Payment.Domain.Money.FromDecimal(1m),
                instalmentId,
                mandate.Id,
                DateTimeOffset.UtcNow
            )
        );
        await db.SaveChangesAsync(Ct);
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

    /// <summary>Runs the job, then what the outbox worker would do next: submit the debits it queued.</summary>
    private async Task<Dictionary<CollectionOutcome, int>> RunJobAsync()
    {
        Dictionary<CollectionOutcome, int> outcomes;
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            outcomes = await scope.ServiceProvider.GetRequiredService<CollectionJob>().RunAsync(Ct);
        }

        List<long> queued;
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            queued = await db
                .OutboxMessages.Where(m => m.ProcessedAt == null && m.Type == OutboxMessage.SubmitPayment)
                .Select(m => m.Id)
                .ToListAsync(Ct);
        }

        foreach (var id in queued)
        {
            await using var scope = Factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchAsync(id, Ct);
        }

        return outcomes;
    }

    /// <summary>The instalment's live debit (or, with <paramref name="includeFailed"/>, its only one).</summary>
    private async Task<CustomerPayment> PaymentOfAsync(Guid instalmentId, bool includeFailed = false)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db
            .Payments.AsNoTracking()
            .SingleAsync(
                p => p.InstalmentId == instalmentId && (includeFailed || p.Status != PaymentStatus.Failed),
                Ct
            );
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
