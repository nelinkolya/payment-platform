using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Payments;
using Payment.Application.Persistence;
using Payment.Domain.Payments;
using Payment.TestInfrastructure;

namespace Payment.ConcurrencyTests.Extended;

/// <summary>
/// The extended pipeline's concurrency run (phase 8, docs/adr/0019-test-pipelines.md): the PR pipeline's races
/// with a thousand requests instead of ten. Explicit, so the PR pipeline skips it; the nightly workflow runs
/// <c>-- --explicit only --filter-trait "Category=Extended"</c>.
/// </summary>
[Collection(SqlServerTestGroup.Name)]
[Trait("Category", "Extended")]
public sealed class ThousandRequestTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    private const int Requests = 1000;

    [Fact(Explicit = true)]
    public async Task A_thousand_payments_of_1_against_300_accept_exactly_300()
    {
        var obligationId = await CreateObligationAsync(300m);

        var statuses = await Concurrently.RunAsync(Requests, async _ =>
        {
            using var client = ClientFor();
            using var response = await PostPaymentAsync(client, obligationId, 1m);
            return response.StatusCode;
        });

        Assert.Equal(300, statuses.Count(s => s == HttpStatusCode.Created));
        Assert.Equal(Requests - 300, statuses.Count(s => s == HttpStatusCode.Conflict));
        var obligation = await ReadObligationAsync(obligationId);
        Assert.Equal(300m, obligation.ReservedAmount.Amount);
        Assert.Equal(0m, obligation.AvailableAmount.Amount);
        Assert.Equal(300, await PaymentCountAsync(obligationId));
    }

    [Fact(Explicit = true)]
    public async Task A_thousand_identical_requests_under_one_key_create_one_payment()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var key = Guid.NewGuid().ToString();

        var ids = await Concurrently.RunAsync(Requests, async _ =>
        {
            using var client = ClientFor();
            using var response = await PostPaymentWithKeyAsync(client, key, obligationId, 25m);
            Assert.True(
                response.StatusCode is HttpStatusCode.Created or HttpStatusCode.Accepted,
                $"Unexpected {(int)response.StatusCode}"
            );
            return (await response.Content.ReadFromJsonAsync<PaymentDetails>(Json, Ct))!.Id;
        });

        Assert.Single(ids.Distinct());
        // Every payment ever made for this fresh obligation, failed ones too: one.
        Assert.Equal(1, await PaymentCountAsync(obligationId, includeFailed: true));
        Assert.Equal(25m, (await ReadObligationAsync(obligationId)).ReservedAmount.Amount);
    }

    private async Task<int> PaymentCountAsync(int obligationId, bool includeFailed = false)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db.Payments.CountAsync(
            p => p.ObligationId == obligationId && (includeFailed || p.Status != PaymentStatus.Failed),
            Ct
        );
    }
}
