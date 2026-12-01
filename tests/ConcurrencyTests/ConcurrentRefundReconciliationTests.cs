using System.Data.Common;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Abstractions;
using Payment.Application.Messaging;
using Payment.Application.Payments;
using Payment.Application.Persistence;
using Payment.Application.Reconciliation;
using Payment.Domain.Refunds;
using Payment.TestInfrastructure;

namespace Payment.ConcurrencyTests;

/// <summary>
/// The refund counterpart of <see cref="ConcurrentReconciliationTests"/> (ADR 0007, 0009). "The provider has no
/// record → Failed" must never fail a refund the provider is accepting at that moment: a failed refund whose money
/// still goes back to the customer would never reinstate the debt (its late webhook is ignored as "already final").
/// Each test stops one side exactly between its two steps and runs the other side in the gap.
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class ConcurrentRefundReconciliationTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    // Zero thresholds and one outbox attempt: only the ordering protects the refund.
    protected override IReadOnlyDictionary<string, string?> Settings =>
        new Dictionary<string, string?>
        {
            ["Outbox:MaxAttempts"] = "1",
            ["Outbox:PollInterval"] = "01:00:00",
            ["Reconciliation:NotFoundFailAfter"] = "00:00:00",
        };

    [Fact]
    public async Task A_refund_accepted_between_reconciliations_two_reads_is_never_failed()
    {
        var (obligationId, refundId, messageId) = await CreateUnknownRefundAsync();
        await ReopenAsync(messageId); // a retry is due; the provider has no record

        await using var reconcileScope = Factory.Services.CreateAsyncScope();
        var hold = Factory.Commands.HoldBefore(
            reconcileScope.ServiceProvider.GetRequiredService<PaymentsDbContext>(),
            c =>
                c.Transaction is not null
                && (
                    c.CommandText.Contains("[OutboxMessages]", StringComparison.Ordinal)
                    || c.CommandText.Contains("[Refunds]", StringComparison.Ordinal)
                ),
            occurrence: 2
        );
        var reconcile = reconcileScope
            .ServiceProvider.GetRequiredService<RefundReconciliation>()
            .ReconcileAsync(refundId, Ct);
        await hold.Reached.Task.WaitAsync(Wait, Ct);

        // In the gap: the retry reaches the provider and is accepted; the refund moves, the message closes.
        await DispatchAsync(messageId);
        Assert.Equal(RefundStatus.Processing, await StatusOfAsync(refundId));

        hold.Release.SetResult();
        Assert.Equal(ReconciliationOutcome.Unchanged, await reconcile.WaitAsync(Wait, Ct));
        Assert.Equal(RefundStatus.Processing, await StatusOfAsync(refundId));
        Assert.Equal(700m, (await ReadBalanceAsync(obligationId)).Outstanding);
    }

    [Fact]
    public async Task Reconciliation_between_the_dispatchers_two_writes_never_fails_an_accepted_refund()
    {
        var (obligationId, refundId, messageId) = await CreateUnknownRefundAsync();
        await ReopenAsync(messageId);

        await using var dispatchScope = Factory.Services.CreateAsyncScope();
        var hold = Factory.Commands.HoldBefore(
            dispatchScope.ServiceProvider.GetRequiredService<PaymentsDbContext>(),
            c => c.CommandText.Contains("UPDATE [", StringComparison.Ordinal),
            // 1: "sent" recorded before the provider call (ADR 0016); 2: status; 3: closing the message.
            occurrence: 3
        );
        var dispatch = dispatchScope
            .ServiceProvider.GetRequiredService<OutboxDispatcher>()
            .DispatchAsync(messageId, Ct);
        await hold.Reached.Task.WaitAsync(Wait, Ct);

        // In the gap the provider "has no record" (dropped here to force that branch): the refund is already
        // Processing, so it is flagged for a human, never failed.
        Provider.Refunds.TryRemove(refundId, out _);
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            var outcome = await scope
                .ServiceProvider.GetRequiredService<RefundReconciliation>()
                .ReconcileAsync(refundId, Ct);
            Assert.Equal(ReconciliationOutcome.NeedsAttention, outcome);
        }

        hold.Release.SetResult();
        await dispatch.WaitAsync(Wait, Ct);
        Assert.Equal(RefundStatus.Processing, await StatusOfAsync(refundId));
        Assert.Equal(700m, (await ReadBalanceAsync(obligationId)).Outstanding);
    }

    [Fact]
    public async Task Two_success_events_with_different_ids_at_once_reinstate_the_debt_once()
    {
        for (var round = 0; round < 5; round++)
        {
            var obligationId = await CreateObligationAsync(1000m);
            var payment = await CreateSucceededPaymentAsync(obligationId, 300m);
            var refund = await RequestRefundAsync(payment.Id);

            // Different event ids: the inbox lets both through, so the obligation lock and the re-read under it
            // are what keep the second one from reinstating the debt again.
            var statuses = await Concurrently.RunAsync(2, async i =>
            {
                using var response = await SendRefundWebhookAsync(
                    refund.Id,
                    payment.Id,
                    eventId: $"event-{i}-{refund.Id:N}"
                );
                return response.StatusCode;
            });

            Assert.All(statuses, s => Assert.Equal(HttpStatusCode.NoContent, s));
            var balance = await ReadBalanceAsync(obligationId);
            Assert.True(balance.IsConsistent, $"Round {round}: {balance}");
            Assert.Equal(1, balance.LedgerCompensatedCount);
            Assert.Equal(1000m, balance.Outstanding);
        }
    }

    /// <summary>A refund whose submission got no answer: Unknown, its outbox message given up.</summary>
    private async Task<(int ObligationId, Guid RefundId, long MessageId)> CreateUnknownRefundAsync()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreateSucceededPaymentAsync(obligationId, 300m);
        Provider.RefundBehaviour = _ => throw new ProviderUnavailableException("Simulated timeout.");
        var refund = await RequestRefundAsync(payment.Id);
        Assert.Equal(RefundStatus.Unknown, refund.Status);
        Provider.RefundBehaviour = id => new ProviderSubmission.Accepted(FakePaymentProvider.ProviderRefundIdFor(id));

        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var messageId = await db.OutboxMessages.Where(m => m.RefundId == refund.Id).Select(m => m.Id).SingleAsync(Ct);
        return (obligationId, refund.Id, messageId);
    }

    private async Task ReopenAsync(long messageId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<PaymentsDbContext>()
            .Database.ExecuteSqlAsync(
                $"UPDATE dbo.OutboxMessages SET ProcessedAt = NULL, LockedUntil = NULL, ClaimToken = NULL, NextAttemptAt = SYSUTCDATETIME() WHERE Id = {messageId}",
                Ct
            );
    }

    private async Task DispatchAsync(long messageId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchAsync(messageId, Ct);
    }

    private async Task<RefundStatus> StatusOfAsync(Guid refundId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db.Refunds.Where(r => r.Id == refundId).Select(r => r.Status).SingleAsync(Ct);
    }

    private async Task<BalanceSnapshot> ReadBalanceAsync(int obligationId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await BalanceSnapshot.ReadAsync(
            scope.ServiceProvider.GetRequiredService<PaymentsDbContext>(),
            obligationId,
            Ct
        );
    }
}
