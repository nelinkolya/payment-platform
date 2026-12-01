using System.Net;
using System.Net.Http.Json;
using Payment.Application.Payments;
using Payment.TestInfrastructure;

namespace Payment.IntegrationTests.Payments;

/// <summary>GET /api/payments/stats: grouped totals for the dashboard (phase 5a). Its own database: exact sums.</summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class PaymentStatsTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    [Fact]
    public async Task Stats_add_up_collected_pending_and_failed_net_of_refunds()
    {
        var obligationId = await CreateObligationAsync(10_000m);
        await CreateSucceededPaymentAsync(obligationId, 300m);
        var refunded = await CreateSucceededPaymentAsync(obligationId, 100m);
        var declined = await CreatePaymentAsync(obligationId, 200m);
        using (var webhook = await SendWebhookAsync(declined.Id, "declined", "insufficient_funds"))
        {
            Assert.Equal(HttpStatusCode.NoContent, webhook.StatusCode);
        }

        await CreatePaymentAsync(obligationId, 50m); // still Processing
        var refund = await RequestRefundAsync(refunded.Id);

        var inFlight = await StatsAsync();
        Assert.Equal(new PaymentStats(400m, 2, 50m, 1, 200m, 1, 0m, 1), inFlight);

        using (var webhook = await SendRefundWebhookAsync(refund.Id, refunded.Id))
        {
            Assert.Equal(HttpStatusCode.NoContent, webhook.StatusCode);
        }

        Assert.Equal(new PaymentStats(300m, 2, 50m, 1, 200m, 1, 100m, 0), await StatsAsync());

        using var globex = ClientFor("globex", "carol");
        var foreign = await globex.GetFromJsonAsync<PaymentStats>("/api/payments/stats", Json, Ct);
        Assert.Equal(new PaymentStats(0m, 0, 0m, 0, 0m, 0, 0m, 0), foreign);
    }

    private async Task<PaymentStats> StatsAsync()
    {
        using var client = ClientFor();
        return (await client.GetFromJsonAsync<PaymentStats>("/api/payments/stats", Json, Ct))!;
    }
}
