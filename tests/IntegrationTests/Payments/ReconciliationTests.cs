using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Payment.Api.Background;
using Payment.Application.Abstractions;
using Payment.Application.Messaging;
using Payment.Application.Payments;
using Payment.Application.Persistence;
using Payment.Application.Reconciliation;
using Payment.Domain;
using Payment.Domain.Payments;
using Payment.TestInfrastructure;

namespace Payment.IntegrationTests.Payments;

/// <summary>
/// Reconciliation (ADR 0007). Each test reconciles its own payment and asserts the exact outcome (the
/// database is shared by the class, so whole-run counts would include other tests' payments). Thresholds
/// are zero and the outbox gives up after one attempt, so every scenario is deterministic.
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class ReconciliationTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    protected override IReadOnlyDictionary<string, string?> Settings =>
        new Dictionary<string, string?>
        {
            ["Outbox:MaxAttempts"] = "1",
            ["Outbox:PollInterval"] = "01:00:00",
            ["Reconciliation:UnknownAfter"] = "00:00:00",
            ["Reconciliation:ProcessingStaleAfter"] = "00:00:00",
            ["Reconciliation:ReservedStaleAfter"] = "00:00:00",
            ["Reconciliation:NotFoundFailAfter"] = "00:00:00",
        };

    [Fact]
    public async Task An_Unknown_payment_the_provider_charged_is_settled_and_the_late_webhook_is_a_duplicate()
    {
        var (obligationId, payment) = await CreateUnknownPaymentAsync(300m);
        Provider.SetCharge(payment, ProviderChargeState.Succeeded);

        Assert.Equal(ReconciliationOutcome.Applied, await ReconcileAsync(payment));

        Assert.Equal(PaymentStatus.Succeeded, await StatusOfAsync(payment));
        Assert.Equal(Money.FromDecimal(700m), (await ReadObligationAsync(obligationId)).OutstandingAmount);

        // The provider's own webhook arrives afterwards: same event id (GUID provider id), so a duplicate.
        using var late = await SendWebhookAsync(payment, "succeeded");
        Assert.Equal(HttpStatusCode.NoContent, late.StatusCode);
        Assert.Equal(1, await InboxCountAsync(payment, "payment.succeeded"));
        Assert.Equal(Money.FromDecimal(700m), (await ReadObligationAsync(obligationId)).OutstandingAmount);
    }

    [Fact]
    public async Task An_Unknown_payment_the_provider_declined_is_failed_and_its_reservation_released()
    {
        var (obligationId, payment) = await CreateUnknownPaymentAsync(300m);
        Provider.SetCharge(payment, ProviderChargeState.Declined, "insufficient_funds");

        Assert.Equal(ReconciliationOutcome.Applied, await ReconcileAsync(payment));

        Assert.Equal(PaymentStatus.Failed, await StatusOfAsync(payment));
        Assert.Equal(Money.Zero, (await ReadObligationAsync(obligationId)).ReservedAmount);
    }

    [Fact]
    public async Task An_Unknown_payment_still_pending_at_the_provider_becomes_Processing()
    {
        var (_, payment) = await CreateUnknownPaymentAsync(300m);
        Provider.SetCharge(payment, ProviderChargeState.Pending);

        Assert.Equal(ReconciliationOutcome.Applied, await ReconcileAsync(payment));

        Assert.Equal(PaymentStatus.Processing, await StatusOfAsync(payment));
    }

    [Fact]
    public async Task A_payment_the_provider_never_received_is_failed_once_nothing_is_pending()
    {
        var (obligationId, payment) = await CreateUnknownPaymentAsync(300m);

        Assert.Equal(ReconciliationOutcome.FailedNotFound, await ReconcileAsync(payment));

        Assert.Equal(PaymentStatus.Failed, await StatusOfAsync(payment));
        Assert.Equal(Money.Zero, (await ReadObligationAsync(obligationId)).ReservedAmount);
    }

    [Fact]
    public async Task A_payment_not_found_while_its_submission_is_still_pending_is_left_alone()
    {
        var (_, payment) = await CreateUnknownPaymentAsync(300m);
        await ExecuteSqlAsync($"UPDATE dbo.OutboxMessages SET ProcessedAt = NULL WHERE PaymentId = {payment}");

        Assert.Equal(ReconciliationOutcome.Unchanged, await ReconcileAsync(payment));

        Assert.Equal(PaymentStatus.Unknown, await StatusOfAsync(payment));
    }

    [Fact]
    public async Task Not_found_while_a_retry_is_being_accepted_never_fails_a_charged_payment()
    {
        // Reconciliation sees "not found" while an outbox retry is in flight. The exact interleavings (between
        // reconciliation's two reads, between the dispatcher's two writes) are in ConcurrentReconciliationTests.
        var (obligationId, payment) = await CreateUnknownPaymentAsync(300m);
        var messageId = await ReopenOutboxMessageAsync(payment);
        var held = Provider.HoldNextSubmission();

        await using var dispatchScope = Factory.Services.CreateAsyncScope();
        var dispatch = dispatchScope
            .ServiceProvider.GetRequiredService<OutboxDispatcher>()
            .DispatchAsync(messageId, Ct);
        await held.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct); // claimed, at the provider, not done

        // The provider has no record yet: reconciliation must not fail it while the submission is open.
        Assert.Equal(ReconciliationOutcome.Unchanged, await ReconcileAsync(payment));

        held.Answer.SetResult(new ProviderSubmission.Accepted(FakePaymentProvider.ProviderIdFor(payment)));
        await dispatch;
        Provider.Charges.TryRemove(payment, out _); // the provider accepted it, then "loses" it…

        // …an anomaly, not a failure: nothing changes, it is flagged for a human.
        Assert.Equal(ReconciliationOutcome.NeedsAttention, await ReconcileAsync(payment));
        Assert.Equal(PaymentStatus.Processing, await StatusOfAsync(payment));
        Assert.Equal(Money.FromDecimal(300m), (await ReadObligationAsync(obligationId)).ReservedAmount);
    }

    [Fact]
    public async Task Quiet_time_counts_from_the_last_submission_attempt_not_from_the_payment()
    {
        await using var factory = new PaymentApiFactory(
            SqlServer.GetConnectionString("ReconciliationQuiet"),
            settings: new Dictionary<string, string?>(Settings) { ["Reconciliation:NotFoundFailAfter"] = "00:10:00" }
        );
        factory.Provider.BeUnavailable();
        var obligationId = await CreateObligationInAsync(factory, 1000m);
        var payment = await CreatePaymentInAsync(factory, obligationId);

        // The payment itself has been Unknown for hours, but the last attempt (outbox) ended just now.
        await ExecuteSqlInAsync(
            factory,
            $"UPDATE dbo.Payments SET UpdatedAt = DATEADD(HOUR, -2, SYSUTCDATETIME()) WHERE Id = {payment}"
        );
        Assert.Equal(ReconciliationOutcome.Unchanged, await ReconcileInAsync(factory, payment));

        await ExecuteSqlInAsync(
            factory,
            $"UPDATE dbo.OutboxMessages SET ProcessedAt = DATEADD(HOUR, -2, SYSUTCDATETIME()) WHERE PaymentId = {payment}"
        );
        Assert.Equal(ReconciliationOutcome.FailedNotFound, await ReconcileInAsync(factory, payment));
    }

    [Fact]
    public async Task Several_charges_for_one_payment_change_nothing()
    {
        var (obligationId, payment) = await CreateUnknownPaymentAsync(300m);
        var now = DateTimeOffset.UtcNow;
        Provider.SetCharges(
            payment,
            new ProviderCharge(Guid.NewGuid().ToString(), ProviderChargeState.Declined, "insufficient_funds", now),
            new ProviderCharge(Guid.NewGuid().ToString(), ProviderChargeState.Succeeded, null, now.AddSeconds(1))
        );

        Assert.Equal(ReconciliationOutcome.NeedsAttention, await ReconcileAsync(payment));

        Assert.Equal(PaymentStatus.Unknown, await StatusOfAsync(payment));
        Assert.Equal(Money.FromDecimal(300m), (await ReadObligationAsync(obligationId)).ReservedAmount);
    }

    [Fact]
    public async Task A_Processing_payment_whose_webhook_was_lost_is_settled()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var payment = (await CreatePaymentAsync(obligationId, 300m)).Id;
        Assert.Equal(PaymentStatus.Processing, await StatusOfAsync(payment));
        Provider.SetCharge(payment, ProviderChargeState.Succeeded);

        Assert.Equal(ReconciliationOutcome.Applied, await ReconcileAsync(payment));

        Assert.Equal(PaymentStatus.Succeeded, await StatusOfAsync(payment));
        Assert.Equal(Money.FromDecimal(700m), (await ReadObligationAsync(obligationId)).OutstandingAmount);
    }

    [Fact]
    public async Task When_the_provider_cannot_be_asked_nothing_changes_and_the_payment_backs_off()
    {
        var (_, payment) = await CreateUnknownPaymentAsync(300m);
        Provider.LookupUnavailable = true;

        Assert.Equal(ReconciliationOutcome.ProviderUnavailable, await ReconcileAsync(payment));

        Assert.Equal(PaymentStatus.Unknown, await StatusOfAsync(payment));
        // Checked just now: not a candidate again until its next check is due (no head-of-queue starvation).
        await using var scope = Factory.Services.CreateAsyncScope();
        var candidates = await scope
            .ServiceProvider.GetRequiredService<PaymentReconciliation>()
            .FindCandidatesAsync(Ct);
        Assert.DoesNotContain(payment, candidates);
    }

    [Fact]
    public async Task The_scheduled_job_reconciles_a_due_payment()
    {
        var (_, payment) = await CreateUnknownPaymentAsync(300m);
        Provider.SetCharge(payment, ProviderChargeState.Succeeded);

        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ReconciliationJob>().RunAsync(Ct);

        Assert.Equal(PaymentStatus.Succeeded, await StatusOfAsync(payment));
    }

    [Fact]
    public async Task Cleanup_deletes_only_what_has_outlived_its_purpose()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var expired = (await CreatePaymentAsync(obligationId, 10m)).Id;
        var live = (await CreatePaymentAsync(obligationId, 20m)).Id;
        var inProgress = (await CreatePaymentAsync(obligationId, 30m)).Id;
        var (_, unknown) = await CreateUnknownPaymentAsync(40m);

        // Keys: an expired completed one goes; an unexpired completed one and an expired in-progress one stay.
        await ExecuteSqlAsync(
            $"UPDATE dbo.IdempotencyRecords SET ExpiresAt = DATEADD(DAY, -1, SYSUTCDATETIME()) WHERE ResourceId IN ({expired}, {inProgress})"
        );
        await ExecuteSqlAsync(
            $"UPDATE dbo.IdempotencyRecords SET Status = 'InProgress' WHERE ResourceId = {inProgress}"
        );
        // Outbox: an old processed message goes, recent ones stay.
        await ExecuteSqlAsync(
            $"UPDATE dbo.OutboxMessages SET ProcessedAt = DATEADD(DAY, -8, SYSUTCDATETIME()) WHERE PaymentId = {expired}"
        );
        // Inbox: an event past retention goes; a recent one must keep filtering duplicates.
        using (var old = await SendWebhookAsync(expired, "succeeded"))
        using (var recent = await SendWebhookAsync(live, "succeeded"))
        {
            Assert.Equal(HttpStatusCode.NoContent, old.StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, recent.StatusCode);
        }
        await ExecuteSqlAsync(
            $"UPDATE dbo.InboxMessages SET ReceivedAt = DATEADD(DAY, -31, SYSUTCDATETIME()) WHERE PaymentId = {expired}"
        );
        // Checks: the row of a final payment goes; an Unknown payment keeps its backoff.
        Provider.LookupUnavailable = true;
        Assert.Equal(ReconciliationOutcome.ProviderUnavailable, await ReconcileAsync(unknown));
        Provider.LookupUnavailable = false;
        Provider.SetCharge(expired, ProviderChargeState.Succeeded);
        Assert.Equal(ReconciliationOutcome.Unchanged, await ReconcileAsync(expired)); // already Succeeded: a row

        await using var scope = Factory.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<CleanupJob>().RunAsync(Ct);

        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        Assert.False(await db.IdempotencyRecords.AnyAsync(r => r.ResourceId == expired, Ct));
        Assert.True(await db.IdempotencyRecords.AnyAsync(r => r.ResourceId == live, Ct)); // not expired yet
        Assert.True(await db.IdempotencyRecords.AnyAsync(r => r.ResourceId == inProgress, Ct)); // never expires
        Assert.False(await db.OutboxMessages.AnyAsync(m => m.PaymentId == expired, Ct));
        Assert.True(await db.OutboxMessages.AnyAsync(m => m.PaymentId == live, Ct)); // too recent
        Assert.False(await db.InboxMessages.AnyAsync(m => m.PaymentId == expired, Ct));
        Assert.True(await db.InboxMessages.AnyAsync(m => m.PaymentId == live, Ct)); // still the duplicate filter
        Assert.False(await db.ReconciliationChecks.AnyAsync(c => c.PaymentId == expired, Ct));
        Assert.True(await db.ReconciliationChecks.AnyAsync(c => c.PaymentId == unknown, Ct));
        Assert.True(
            result
                is { IdempotencyRecords: >= 1, OutboxMessages: >= 1, InboxMessages: >= 1, ReconciliationChecks: >= 1 }
        );

        // The recent inbox row still does its job: a redelivery is a duplicate.
        using var redelivered = await SendWebhookAsync(live, "succeeded");
        Assert.Equal(HttpStatusCode.NoContent, redelivered.StatusCode);
        Assert.Equal(1, await InboxCountAsync(live, "payment.succeeded"));
    }

    private async Task<(int ObligationId, Guid PaymentId)> CreateUnknownPaymentAsync(decimal amount)
    {
        Provider.BeUnavailable();
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreatePaymentAsync(obligationId, amount);
        Assert.Equal(PaymentStatus.Unknown, payment.Status);
        Provider.AcceptAll();
        return (obligationId, payment.Id);
    }

    private async Task<long> ReopenOutboxMessageAsync(Guid paymentId)
    {
        await ExecuteSqlAsync(
            $"UPDATE dbo.OutboxMessages SET ProcessedAt = NULL, LockedUntil = NULL, ClaimToken = NULL, NextAttemptAt = SYSUTCDATETIME() WHERE PaymentId = {paymentId}"
        );
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db.OutboxMessages.Where(m => m.PaymentId == paymentId).Select(m => m.Id).SingleAsync(Ct);
    }

    private Task<ReconciliationOutcome> ReconcileAsync(Guid paymentId) => ReconcileInAsync(Factory, paymentId);

    private static async Task<ReconciliationOutcome> ReconcileInAsync(PaymentApiFactory factory, Guid paymentId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PaymentReconciliation>().ReconcileAsync(paymentId, Ct);
    }

    private async Task<PaymentStatus> StatusOfAsync(Guid paymentId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db.Payments.Where(p => p.Id == paymentId).Select(p => p.Status).SingleAsync(Ct);
    }

    private async Task<int> InboxCountAsync(Guid paymentId, string type)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db.InboxMessages.CountAsync(m => m.PaymentId == paymentId && m.Type == type, Ct);
    }

    private Task ExecuteSqlAsync(FormattableString sql) => ExecuteSqlInAsync(Factory, sql);

    private static async Task ExecuteSqlInAsync(PaymentApiFactory factory, FormattableString sql)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PaymentsDbContext>().Database.ExecuteSqlAsync(sql, Ct);
    }

    private static async Task<int> CreateObligationInAsync(PaymentApiFactory factory, decimal principal)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var obligation = new Payment.Domain.Obligations.Obligation(
            0,
            AcmePartnerId,
            AcmeCustomerId,
            "RQ-" + Guid.NewGuid().ToString("N")[..12],
            Money.FromDecimal(principal),
            DateTimeOffset.UtcNow
        );
        db.Obligations.Add(obligation);
        await db.SaveChangesAsync(Ct);
        return obligation.Id;
    }

    private static async Task<Guid> CreatePaymentInAsync(PaymentApiFactory factory, int obligationId)
    {
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Partner-Id", "acme");
        client.DefaultRequestHeaders.Add("X-Operator-Id", "alice");
        using var response = await PostPaymentAsync(client, obligationId, 300m);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db.Payments.Where(p => p.ObligationId == obligationId).Select(p => p.Id).SingleAsync(Ct);
    }
}
