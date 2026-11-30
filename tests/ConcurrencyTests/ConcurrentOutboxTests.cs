using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Abstractions;
using Payment.TestInfrastructure;

namespace Payment.ConcurrencyTests;

/// <summary>Several dispatchers sweeping the outbox at once never take the same message (ADR 0006).</summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class ConcurrentOutboxTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    // No inline dispatch and a background worker that effectively never wakes: the test does all claiming.
    protected override IReadOnlyDictionary<string, string?> Settings =>
        new Dictionary<string, string?> { ["Outbox:DispatchInline"] = "false", ["Outbox:PollInterval"] = "01:00:00" };

    [Fact]
    public async Task Concurrent_dispatchers_claim_every_due_message_exactly_once()
    {
        var obligationId = await CreateObligationAsync(10_000m);
        for (var i = 0; i < 20; i++)
        {
            await CreatePaymentAsync(obligationId, 1m);
        }

        // Five workers, each claiming until nothing is left.
        var claims = await Concurrently.RunAsync(5, async _ =>
        {
            var mine = new List<long>();
            while (true)
            {
                await using var scope = Factory.Services.CreateAsyncScope();
                var store = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
                if (await store.ClaimNextDueAsync(TimeSpan.FromMinutes(1), Ct) is not { } claim)
                {
                    return mine;
                }

                mine.Add(claim.Id);
            }
        });

        var all = claims.SelectMany(c => c).ToList();
        Assert.Equal(20, all.Count);
        Assert.Equal(all.Count, all.Distinct().Count()); // no message claimed twice
    }
}
