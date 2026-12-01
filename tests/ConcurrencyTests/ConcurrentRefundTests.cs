using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Abstractions;
using Payment.Application.Reconciliation;
using Payment.Application.Refunds;
using Payment.Domain.Ledger;
using Payment.Infrastructure.Persistence;
using Payment.TestInfrastructure;

namespace Payment.ConcurrencyTests;

/// <summary>
/// Refunds under concurrency (ADR 0009): a refund puts money back on the debt, so it is a balance-changing path
/// and races with everything else that changes the obligation. Several rounds each; every round must be right.
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class ConcurrentRefundTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    private const int Rounds = 5;

    [Fact]
    public async Task Ten_refund_requests_under_different_keys_accept_exactly_one()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var obligationId = await CreateObligationAsync(1000m);
            var payment = await CreateSucceededPaymentAsync(obligationId, 300m);

            var responses = await Concurrently.RunAsync(10, async _ =>
            {
                using var response = await PostRefundAsync(payment.Id);
                return (response.StatusCode, Code: await CodeOrNullAsync(response));
            });

            Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
            Assert.All(responses.Where(r => r.StatusCode != HttpStatusCode.Created), r =>
                Assert.Equal((HttpStatusCode.Conflict, "refund_already_requested"), r)
            );
            Assert.Equal(1, await RefundCountAsync(payment.Id));
            Assert.Single(Provider.RefundSubmissions, s =>
                s.ProviderPaymentId == FakePaymentProvider.ProviderIdFor(payment.Id)
            );
        }
    }

    [Fact]
    public async Task Ten_identical_refund_requests_create_one_refund()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var obligationId = await CreateObligationAsync(1000m);
            var payment = await CreateSucceededPaymentAsync(obligationId, 300m);
            var key = Guid.NewGuid().ToString();

            var ids = await Concurrently.RunAsync(10, async _ =>
            {
                using var response = await PostRefundAsync(payment.Id, key);
                Assert.True(
                    response.StatusCode is HttpStatusCode.Created or HttpStatusCode.Accepted,
                    $"Round {round}: {response.StatusCode}"
                );
                return (await response.Content.ReadFromJsonAsync<RefundDetails>(Json, Ct))!.Id;
            });

            Assert.Single(ids.Distinct());
            Assert.Equal(1, await RefundCountAsync(payment.Id));
        }
    }

    [Fact]
    public async Task Refund_webhook_and_reconciliation_at_the_same_moment_compensate_once()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var obligationId = await CreateObligationAsync(1000m);
            var payment = await CreateSucceededPaymentAsync(obligationId, 300m);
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

            await Concurrently.RunAsync(2, async i =>
            {
                if (i == 0)
                {
                    await using var scope = Factory.Services.CreateAsyncScope();
                    return (object)
                        await scope
                            .ServiceProvider.GetRequiredService<RefundReconciliation>()
                            .ReconcileAsync(refund.Id, Ct);
                }

                using var webhook = await SendRefundWebhookAsync(refund.Id, payment.Id);
                Assert.Equal(HttpStatusCode.NoContent, webhook.StatusCode);
                return webhook.StatusCode;
            });

            var balance = await ReadBalanceAsync(obligationId);
            Assert.True(balance.IsConsistent, $"Round {round}: {balance}");
            Assert.Equal(1, balance.LedgerCompensatedCount);
            Assert.Equal(1000m, balance.Outstanding);
        }
    }

    [Fact]
    public async Task A_refund_and_another_payments_settlement_on_one_obligation_both_apply()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var obligationId = await CreateObligationAsync(1000m);
            var refunded = await CreateSucceededPaymentAsync(obligationId, 300m);
            var settling = await CreatePaymentAsync(obligationId, 200m);
            var refund = await RequestRefundAsync(refunded.Id);

            // Both change the same obligation row: the refund adds 300 back, the payment takes 200 off.
            await Concurrently.RunAsync(2, async i =>
            {
                using var response =
                    i == 0
                        ? await SendRefundWebhookAsync(refund.Id, refunded.Id)
                        : await SendWebhookAsync(settling.Id, "succeeded");
                return response.StatusCode;
            });

            var balance = await ReadBalanceAsync(obligationId);
            Assert.True(balance.IsConsistent, $"Round {round}: {balance}");
            Assert.Equal(800m, balance.Outstanding); // 1000 − 300 − 200 + 300
            Assert.Equal(0m, balance.Reserved);
        }
    }

    private static async Task<string?> CodeOrNullAsync(HttpResponseMessage response) =>
        response.IsSuccessStatusCode ? null : await ProblemCodeAsync(response);

    private async Task<int> RefundCountAsync(Guid paymentId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
        return await db.Refunds.CountAsync(r => r.PaymentId == paymentId, Ct);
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
