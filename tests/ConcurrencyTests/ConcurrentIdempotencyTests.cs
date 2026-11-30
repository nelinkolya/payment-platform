using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Payments;
using Payment.Infrastructure.Persistence;
using Payment.TestInfrastructure;

namespace Payment.ConcurrencyTests;

/// <summary>Identical requests at the same moment: the unique index, not a pre-check, decides.</summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class ConcurrentIdempotencyTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    private const int Rounds = 5;

    private sealed record Answer(HttpStatusCode Status, bool Replayed, Guid? PaymentId);

    [Fact]
    public async Task Ten_identical_concurrent_requests_create_exactly_one_payment()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var obligationId = await CreateObligationAsync(1000m);
            var key = Guid.NewGuid().ToString();

            var answers = await Concurrently.RunAsync(10, _ => PostAsync(key, obligationId, 300m));

            var balance = await ReadBalanceAsync(obligationId);
            Assert.True(balance.IsConsistent, $"Round {round}: {balance}");
            Assert.Equal(1, balance.PaymentCount);
            Assert.Equal(300m, balance.Reserved);
            Assert.All(answers, a =>
                Assert.Contains(a.Status, new[] { HttpStatusCode.Created, HttpStatusCode.Accepted })
            );
            Assert.Single(answers, a => !a.Replayed); // exactly one request actually created it
            Assert.Single(answers.Select(a => a.PaymentId).Distinct());
        }
    }

    [Fact]
    public async Task Identical_requests_for_the_whole_available_amount_replay_instead_of_refusing()
    {
        // If the reservation came before the key, losers would see the winner's reservation and answer 409.
        for (var round = 0; round < Rounds; round++)
        {
            var obligationId = await CreateObligationAsync(300m);
            var key = Guid.NewGuid().ToString();

            var answers = await Concurrently.RunAsync(10, _ => PostAsync(key, obligationId, 300m));

            Assert.DoesNotContain(answers, a => a.Status == HttpStatusCode.Conflict);
            Assert.Equal(1, (await ReadBalanceAsync(obligationId)).PaymentCount);
        }
    }

    [Fact]
    public async Task Concurrent_different_requests_with_one_key_create_one_payment_and_conflict_the_rest()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var obligationId = await CreateObligationAsync(1000m);
            var key = Guid.NewGuid().ToString();

            var answers = await Concurrently.RunAsync(10, i => PostAsync(key, obligationId, 10m + i));

            Assert.Equal(1, (await ReadBalanceAsync(obligationId)).PaymentCount);
            Assert.Single(answers, a => a.Status == HttpStatusCode.Created);
            Assert.Equal(9, answers.Count(a => a.Status == HttpStatusCode.Conflict));
        }
    }

    private async Task<Answer> PostAsync(string key, int obligationId, decimal amount)
    {
        using var client = ClientFor();
        using var response = await PostPaymentWithKeyAsync(client, key, obligationId, amount);
        var replayed = response.Headers.Contains("Idempotent-Replayed");
        Guid? id = response.IsSuccessStatusCode
            ? (await response.Content.ReadFromJsonAsync<PaymentDetails>(Json, Ct))!.Id
            : null;
        return new Answer(response.StatusCode, replayed, id);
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
