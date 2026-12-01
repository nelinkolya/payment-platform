using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Abstractions;
using Payment.Application.Messaging;
using Payment.Application.Payments;
using Payment.Application.Persistence;
using Payment.Application.Reconciliation;
using Payment.Application.Refunds;
using Payment.Domain;
using Payment.Domain.Ledger;
using Payment.Domain.Obligations;
using Payment.Domain.Refunds;
using Payment.TestInfrastructure;

namespace Payment.IntegrationTests.Payments;

/// <summary>Full refunds of succeeded payments (ADR 0009): request, provider, webhook, ledger, reconciliation.</summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class RefundTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    protected override IReadOnlyDictionary<string, string?> Settings =>
        new Dictionary<string, string?>
        {
            ["Outbox:MaxAttempts"] = "1",
            ["Outbox:PollInterval"] = "01:00:00",
            ["Reconciliation:NotFoundFailAfter"] = "00:00:00",
            ["Reconciliation:UnknownAfter"] = "00:00:00",
        };

    [Fact]
    public async Task A_refund_puts_the_debt_back_and_records_a_compensating_entry()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreateSucceededPaymentAsync(obligationId, 1000m);
        Assert.Equal(ObligationStatus.PaidOff, (await ReadObligationAsync(obligationId)).Status);

        var refund = await RequestRefundAsync(payment.Id);
        Assert.Equal(RefundStatus.Processing, refund.Status); // accepted by the provider
        Assert.Equal(1000m, refund.Amount);
        Assert.Equal("alice", refund.CreatedBy);
        // This refund's submission only: the database is shared, so a host's outbox worker may also submit a
        // message another test deliberately left due.
        var submitted = Assert.Single(Provider.RefundSubmissions, s => s.RefundId == refund.Id);
        Assert.Equal(FakePaymentProvider.ProviderIdFor(payment.Id), submitted.ProviderPaymentId);

        using (var webhook = await SendRefundWebhookAsync(refund.Id, payment.Id))
        {
            Assert.Equal(HttpStatusCode.NoContent, webhook.StatusCode);
        }

        Assert.Equal(RefundStatus.Succeeded, await RefundStatusAsync(refund.Id));
        var obligation = await ReadObligationAsync(obligationId);
        Assert.Equal(Money.FromDecimal(1000m), obligation.OutstandingAmount);
        Assert.Equal(ObligationStatus.Active, obligation.Status); // paid off → active again
        var entries = await LedgerOfAsync(obligationId);
        Assert.Equal(
            [LedgerEntryType.PaymentSettled, LedgerEntryType.RefundCompensation],
            entries.Select(e => e.Type).Order()
        );
        Assert.Equal(refund.Id, entries.Single(e => e.Type == LedgerEntryType.RefundCompensation).RefundId);
        await AssertConsistentAsync(obligationId);

        // The payment shows its refund.
        using var client = ClientFor();
        var details = await client.GetFromJsonAsync<PaymentDetails>($"/api/payments/{payment.Id}", Json, Ct);
        Assert.Equal(new RefundSummary(refund.Id, RefundStatus.Succeeded, null), details!.Refund);
    }

    [Fact]
    public async Task A_duplicate_or_late_refund_event_compensates_once()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreateSucceededPaymentAsync(obligationId, 300m);
        var refund = await RequestRefundAsync(payment.Id);

        using (var first = await SendRefundWebhookAsync(refund.Id, payment.Id))
        using (var duplicate = await SendRefundWebhookAsync(refund.Id, payment.Id))
        using (var other = await SendRefundWebhookAsync(refund.Id, payment.Id, eventId: "another-refund-event"))
        {
            Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, duplicate.StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, other.StatusCode);
        }

        Assert.Single(await LedgerOfAsync(obligationId), e => e.Type == LedgerEntryType.RefundCompensation);
        Assert.Equal(Money.FromDecimal(1000m), (await ReadObligationAsync(obligationId)).OutstandingAmount);
        await AssertConsistentAsync(obligationId);
    }

    [Fact]
    public async Task Only_a_succeeded_payment_can_be_refunded_and_the_refusal_does_not_consume_the_key()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var processing = await CreatePaymentAsync(obligationId, 300m); // accepted, not yet succeeded
        var key = Guid.NewGuid().ToString();

        using (var refused = await PostRefundAsync(processing.Id, key))
        {
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Equal("payment_not_refundable", await ProblemCodeAsync(refused));
        }

        using (var webhook = await SendWebhookAsync(processing.Id, "succeeded"))
        {
            Assert.Equal(HttpStatusCode.NoContent, webhook.StatusCode);
        }

        using var accepted = await PostRefundAsync(processing.Id, key); // the same key, now valid
        Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
    }

    [Fact]
    public async Task The_same_key_replays_and_another_key_is_refused_while_a_refund_is_active()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreateSucceededPaymentAsync(obligationId, 300m);
        var key = Guid.NewGuid().ToString();

        using var first = await PostRefundAsync(payment.Id, key);
        using var replay = await PostRefundAsync(payment.Id, key);
        using var second = await PostRefundAsync(payment.Id, Guid.NewGuid().ToString());

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal("true", replay.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(
            (await first.Content.ReadFromJsonAsync<RefundDetails>(Json, Ct))!.Id,
            (await replay.Content.ReadFromJsonAsync<RefundDetails>(Json, Ct))!.Id
        );
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("refund_already_requested", await ProblemCodeAsync(second));
        Assert.Single(Provider.RefundSubmissions); // one refund reached the provider
    }

    [Fact]
    public async Task A_refund_needs_an_idempotency_key_and_an_operator()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreateSucceededPaymentAsync(obligationId, 300m);

        using var noKey = await PostRefundAsync(payment.Id, sendKey: false);
        Assert.Equal(HttpStatusCode.BadRequest, noKey.StatusCode);
        Assert.Equal("idempotency_key_required", await ProblemCodeAsync(noKey));

        using var partnerOnly = ClientFor(@operator: null);
        using var noOperator = await PostRefundAsync(payment.Id, client: partnerOnly);
        Assert.Equal(HttpStatusCode.Unauthorized, noOperator.StatusCode);

        using var otherPartner = ClientFor("globex", "carol");
        using var foreign = await PostRefundAsync(payment.Id, client: otherPartner);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
    }

    [Fact]
    public async Task An_outright_refusal_fails_the_refund_and_a_new_refund_may_follow()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreateSucceededPaymentAsync(obligationId, 300m);
        Provider.RefundBehaviour = _ => new ProviderSubmission.Rejected("provider_rejected_400");

        var refused = await RequestRefundAsync(payment.Id);
        Assert.Equal(RefundStatus.Failed, refused.Status);
        Assert.Equal("provider_rejected_400", refused.FailureReason);
        Assert.Equal(Money.FromDecimal(700m), (await ReadObligationAsync(obligationId)).OutstandingAmount);

        Provider.RefundBehaviour = id => new ProviderSubmission.Accepted(FakePaymentProvider.ProviderRefundIdFor(id));
        var retry = await RequestRefundAsync(payment.Id); // a failed refund does not block the next one
        Assert.Equal(RefundStatus.Processing, retry.Status);
        await AssertConsistentAsync(obligationId);
    }

    [Fact]
    public async Task No_answer_is_Unknown_and_reconciliation_settles_it_through_the_inbox()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreateSucceededPaymentAsync(obligationId, 300m);
        Provider.RefundBehaviour = _ => throw new ProviderUnavailableException("Simulated timeout.");

        var refund = await RequestRefundAsync(payment.Id);
        Assert.Equal(RefundStatus.Unknown, refund.Status); // not Failed: the money may be on its way back
        Assert.Equal(Money.FromDecimal(700m), (await ReadObligationAsync(obligationId)).OutstandingAmount);

        // The provider did take it and has refunded by now.
        var providerRefundId = FakePaymentProvider.ProviderRefundIdFor(refund.Id);
        Provider.Refunds[refund.Id] =
        [
            new ProviderCharge(providerRefundId, ProviderChargeState.Succeeded, null, DateTimeOffset.UtcNow),
        ];
        Assert.Equal(ReconciliationOutcome.Applied, await ReconcileRefundAsync(refund.Id));

        Assert.Equal(RefundStatus.Succeeded, await RefundStatusAsync(refund.Id));
        Assert.Equal(Money.FromDecimal(1000m), (await ReadObligationAsync(obligationId)).OutstandingAmount);

        // The provider's own webhook arrives later: same event id, a duplicate.
        using (var late = await SendRefundWebhookAsync(refund.Id, payment.Id))
        {
            Assert.Equal(HttpStatusCode.NoContent, late.StatusCode);
        }

        Assert.Single(await LedgerOfAsync(obligationId), e => e.Type == LedgerEntryType.RefundCompensation);
        await AssertConsistentAsync(obligationId);
    }

    [Fact]
    public async Task A_refusal_after_an_ambiguous_attempt_leaves_the_refund_Unknown()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreateSucceededPaymentAsync(obligationId, 300m);
        Provider.RefundBehaviour = _ => throw new ProviderUnavailableException("Simulated timeout.");
        var refund = await RequestRefundAsync(payment.Id); // first attempt: no answer, the money may be moving
        var messageId = await ReopenRefundMessageAsync(refund.Id);

        // The retry is refused outright. After an ambiguous attempt that proves nothing: still Unknown.
        Provider.RefundBehaviour = _ => new ProviderSubmission.Rejected("provider_rejected_400");
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchAsync(messageId, Ct);
        }

        Assert.Equal(RefundStatus.Unknown, await RefundStatusAsync(refund.Id));
        Assert.Equal(Money.FromDecimal(700m), (await ReadObligationAsync(obligationId)).OutstandingAmount);
    }

    [Fact]
    public async Task A_refund_not_found_while_its_submission_is_still_pending_is_left_alone()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreateSucceededPaymentAsync(obligationId, 300m);
        Provider.RefundBehaviour = _ => throw new ProviderUnavailableException("Simulated timeout.");
        var refund = await RequestRefundAsync(payment.Id);
        await ReopenRefundMessageAsync(refund.Id); // a retry is still due

        Assert.Equal(ReconciliationOutcome.Unchanged, await ReconcileRefundAsync(refund.Id));
        Assert.Equal(RefundStatus.Unknown, await RefundStatusAsync(refund.Id));
    }

    [Fact]
    public async Task A_Processing_refund_the_provider_lost_is_flagged_not_failed()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreateSucceededPaymentAsync(obligationId, 300m);
        var refund = await RequestRefundAsync(payment.Id); // accepted: Processing
        Provider.Refunds.TryRemove(refund.Id, out _); // …and then "unknown" to the provider

        Assert.Equal(ReconciliationOutcome.NeedsAttention, await ReconcileRefundAsync(refund.Id));
        Assert.Equal(RefundStatus.Processing, await RefundStatusAsync(refund.Id));
    }

    [Fact]
    public async Task A_refund_the_provider_never_received_is_failed_once_nothing_is_pending()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreateSucceededPaymentAsync(obligationId, 300m);
        Provider.RefundBehaviour = _ => throw new ProviderUnavailableException("Simulated timeout.");
        var refund = await RequestRefundAsync(payment.Id); // Unknown; the outbox gave up after one attempt

        Assert.Equal(ReconciliationOutcome.FailedNotFound, await ReconcileRefundAsync(refund.Id));

        Assert.Equal(RefundStatus.Failed, await RefundStatusAsync(refund.Id));
        Assert.Equal(Money.FromDecimal(700m), (await ReadObligationAsync(obligationId)).OutstandingAmount);
        await AssertConsistentAsync(obligationId);
    }

    [Fact]
    public async Task The_scheduled_job_reconciles_refunds_too()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreateSucceededPaymentAsync(obligationId, 300m);
        Provider.RefundBehaviour = _ => throw new ProviderUnavailableException("Simulated timeout.");
        var refund = await RequestRefundAsync(payment.Id);
        Provider.Refunds[refund.Id] =
        [
            new ProviderCharge(
                FakePaymentProvider.ProviderRefundIdFor(refund.Id),
                ProviderChargeState.Succeeded,
                null,
                DateTimeOffset.UtcNow
            ),
        ];

        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<Payment.Api.Background.ReconciliationJob>().RunAsync(Ct);

        Assert.Equal(RefundStatus.Succeeded, await RefundStatusAsync(refund.Id));
    }

    private async Task<long> ReopenRefundMessageAsync(Guid refundId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE dbo.OutboxMessages SET ProcessedAt = NULL, LockedUntil = NULL, ClaimToken = NULL, NextAttemptAt = SYSUTCDATETIME() WHERE RefundId = {refundId}",
            Ct
        );
        return await db.OutboxMessages.Where(m => m.RefundId == refundId).Select(m => m.Id).SingleAsync(Ct);
    }

    private async Task<ReconciliationOutcome> ReconcileRefundAsync(Guid refundId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<RefundReconciliation>().ReconcileAsync(refundId, Ct);
    }

    private async Task<RefundStatus> RefundStatusAsync(Guid refundId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db.Refunds.Where(r => r.Id == refundId).Select(r => r.Status).SingleAsync(Ct);
    }

    private async Task<List<LedgerEntry>> LedgerOfAsync(int obligationId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db.LedgerEntries.AsNoTracking().Where(e => e.ObligationId == obligationId).ToListAsync(Ct);
    }

    private async Task AssertConsistentAsync(int obligationId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var balance = await BalanceSnapshot.ReadAsync(
            scope.ServiceProvider.GetRequiredService<PaymentsDbContext>(),
            obligationId,
            Ct
        );
        Assert.True(balance.IsConsistent, balance.ToString());
    }
}
