using System.Data.Common;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Abstractions;
using Payment.Application.Messaging;
using Payment.Application.Payments;
using Payment.Application.Persistence;
using Payment.Application.Reconciliation;
using Payment.Domain;
using Payment.Domain.Payments;
using Payment.TestInfrastructure;

namespace Payment.ConcurrencyTests;

/// <summary>
/// Reconciliation's "not found → Failed" path releases a reservation, so it races with the outbox dispatcher
/// and with webhooks (ADR 0007 §4). The rule that keeps it safe: the dispatcher moves the payment
/// <em>before</em> it marks the message processed, and reconciliation reads the outbox <em>before</em> the
/// payment. Each test stops one side exactly in the gap between its two steps and runs the other side there;
/// swapping either pair of steps fails a payment the provider has accepted.
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class ConcurrentReconciliationTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    // Zero thresholds: "not found" fails a payment as soon as nothing is pending, so only the ordering
    // protects it. The outbox gives up after one attempt, so a payment created while the provider is down
    // ends Unknown with its message processed.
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
    public async Task A_submission_accepted_between_reconciliations_two_reads_is_never_failed()
    {
        var (obligationId, payment) = await CreateUnknownPaymentAsync(300m);
        var messageId = await ReopenOutboxMessageAsync(payment); // a retry is due; the provider has no record

        // Reconciliation: the lookup says "not found"; stop it between its outbox read and its payment read.
        await using var reconcileScope = Factory.Services.CreateAsyncScope();
        var hold = Factory.Commands.HoldBefore(
            reconcileScope.ServiceProvider.GetRequiredService<PaymentsDbContext>(),
            command => command.Transaction is not null && ReadsOutboxOrPayment(command),
            occurrence: 2
        );
        var reconcile = reconcileScope
            .ServiceProvider.GetRequiredService<PaymentReconciliation>()
            .ReconcileAsync(payment, Ct);
        await hold.Reached.Task.WaitAsync(Wait, Ct);

        // In the gap: the retry reaches the provider, is accepted, the payment moves and the message closes.
        await DispatchAsync(messageId);
        Assert.Equal(PaymentStatus.Processing, await StatusOfAsync(payment));

        hold.Release.SetResult();
        Assert.Equal(ReconciliationOutcome.Unchanged, await reconcile.WaitAsync(Wait, Ct));

        Assert.Equal(PaymentStatus.Processing, await StatusOfAsync(payment));
        Assert.Equal(Money.FromDecimal(300m), (await ReadObligationAsync(obligationId)).ReservedAmount);
    }

    [Fact]
    public async Task Reconciliation_between_the_dispatchers_two_writes_never_fails_an_accepted_payment()
    {
        var (obligationId, payment) = await CreateUnknownPaymentAsync(300m);
        var messageId = await ReopenOutboxMessageAsync(payment);

        // Dispatcher: accepted by the provider; stop it between its two writes (payment status, message).
        await using var dispatchScope = Factory.Services.CreateAsyncScope();
        var hold = Factory.Commands.HoldBefore(
            dispatchScope.ServiceProvider.GetRequiredService<PaymentsDbContext>(),
            command => command.CommandText.Contains("UPDATE [", StringComparison.Ordinal),
            // 1: "sent" recorded before the provider call (ADR 0016); 2: status; 3: closing the message.
            occurrence: 3
        );
        var dispatch = dispatchScope
            .ServiceProvider.GetRequiredService<OutboxDispatcher>()
            .DispatchAsync(messageId, Ct);
        await hold.Reached.Task.WaitAsync(Wait, Ct);

        // In the gap the provider says "not found" (its record is dropped here to force that branch). The
        // payment is already Processing, so it is flagged for a human; had the dispatcher closed the message
        // first, reconciliation would see Unknown + nothing pending and fail an accepted payment.
        Provider.Charges.TryRemove(payment, out _);
        Assert.Equal(ReconciliationOutcome.NeedsAttention, await ReconcileAsync(payment));

        hold.Release.SetResult();
        await dispatch.WaitAsync(Wait, Ct);

        Assert.Equal(PaymentStatus.Processing, await StatusOfAsync(payment));
        Assert.Equal(Money.FromDecimal(300m), (await ReadObligationAsync(obligationId)).ReservedAmount);
    }

    [Theory]
    [InlineData(ProviderChargeState.Succeeded, "succeeded")]
    [InlineData(ProviderChargeState.Declined, "declined")]
    public async Task Reconciliation_and_the_providers_webhook_at_the_same_moment_apply_the_outcome_once(
        ProviderChargeState state,
        string webhook
    )
    {
        for (var round = 0; round < 5; round++)
        {
            var (obligationId, payment) = await CreateUnknownPaymentAsync(300m);
            Provider.SetCharge(payment, state, state == ProviderChargeState.Declined ? "insufficient_funds" : null);

            var results = await Concurrently.RunAsync(2, async i =>
            {
                if (i == 0)
                {
                    return (object)await ReconcileAsync(payment);
                }

                using var response = await SendWebhookAsync(
                    payment,
                    webhook,
                    state == ProviderChargeState.Declined ? "insufficient_funds" : null
                );
                return response.StatusCode;
            });

            Assert.Contains(
                results[0],
                new object[] { ReconciliationOutcome.Applied, ReconciliationOutcome.Unchanged }
            );
            Assert.Equal(HttpStatusCode.NoContent, (HttpStatusCode)results[1]);

            // One event, one effect: the same event id from both sides, recorded once.
            Assert.Equal(1, await InboxCountAsync(payment, "payment." + webhook));
            var obligation = await ReadObligationAsync(obligationId);
            Assert.Equal(Money.Zero, obligation.ReservedAmount);
            if (state == ProviderChargeState.Succeeded)
            {
                Assert.Equal(PaymentStatus.Succeeded, await StatusOfAsync(payment));
                Assert.Equal(Money.FromDecimal(700m), obligation.OutstandingAmount);
            }
            else
            {
                Assert.Equal(PaymentStatus.Failed, await StatusOfAsync(payment));
                Assert.Equal(Money.FromDecimal(1000m), obligation.OutstandingAmount);
            }
        }
    }

    private static bool ReadsOutboxOrPayment(DbCommand command) =>
        command.CommandText.Contains("[OutboxMessages]", StringComparison.Ordinal)
        || command.CommandText.Contains("[Payments]", StringComparison.Ordinal);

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
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE dbo.OutboxMessages SET ProcessedAt = NULL, LockedUntil = NULL, ClaimToken = NULL, NextAttemptAt = SYSUTCDATETIME() WHERE PaymentId = {paymentId}",
            Ct
        );
        return await db.OutboxMessages.Where(m => m.PaymentId == paymentId).Select(m => m.Id).SingleAsync(Ct);
    }

    private async Task DispatchAsync(long messageId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchAsync(messageId, Ct);
    }

    private async Task<ReconciliationOutcome> ReconcileAsync(Guid paymentId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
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
}
