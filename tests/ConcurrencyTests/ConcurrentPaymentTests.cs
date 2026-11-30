using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Abstractions;
using Payment.Application.Payments;
using Payment.Infrastructure.Persistence;
using Payment.TestInfrastructure;

namespace Payment.ConcurrencyTests;

/// <summary>
/// Phase 2 regression tests: the balance invariants of spec §3 under concurrent HTTP requests.
/// Each scenario runs several rounds, each on a fresh obligation, because one round of a race
/// can pass by luck; the fix must make every round correct.
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class ConcurrentPaymentTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    private const int Rounds = 5;

    [Fact]
    public async Task Ten_concurrent_payments_of_300_against_1000_accept_exactly_three()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var obligationId = await CreateObligationAsync(1000m);

            var statuses = await Concurrently.RunAsync(10, async _ =>
            {
                using var client = ClientFor();
                using var response = await PostPaymentAsync(client, obligationId, 300m);
                return response.StatusCode;
            });

            var balance = await ReadBalanceAsync(obligationId);
            Assert.True(balance.IsConsistent, $"Round {round}: {Describe(statuses)}; {balance}");
            Assert.Equal(3, statuses.Count(s => s == HttpStatusCode.Created));
            Assert.Equal(7, statuses.Count(s => s == HttpStatusCode.Conflict));
            Assert.Equal(900m, balance.Reserved);
            Assert.Equal(3, balance.PaymentCount);
        }
    }

    [Fact]
    public async Task Concurrent_webhooks_for_different_payments_of_one_obligation_all_settle()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var obligationId = await CreateObligationAsync(1000m);
            var payments = new List<PaymentDetails>();
            for (var i = 0; i < 5; i++)
            {
                payments.Add(await CreatePaymentAsync(obligationId, 100m));
            }

            var statuses = await Concurrently.RunAsync(payments.Count, async i =>
            {
                using var response = await SendWebhookAsync(payments[i].Id, "succeeded");
                return response.StatusCode;
            });

            var balance = await ReadBalanceAsync(obligationId);
            Assert.True(balance.IsConsistent, $"Round {round}: {Describe(statuses)}; {balance}");
            Assert.All(statuses, s => Assert.Equal(HttpStatusCode.NoContent, s));
            Assert.Equal(500m, balance.Outstanding);
            Assert.Equal(0m, balance.Reserved);
        }
    }

    [Fact]
    public async Task Concurrent_duplicate_webhooks_settle_a_payment_once()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var obligationId = await CreateObligationAsync(1000m);
            var payment = await CreatePaymentAsync(obligationId, 300m);

            var statuses = await Concurrently.RunAsync(10, async _ =>
            {
                using var response = await SendWebhookAsync(payment.Id, "succeeded");
                return response.StatusCode;
            });

            var balance = await ReadBalanceAsync(obligationId);
            Assert.True(balance.IsConsistent, $"Round {round}: {Describe(statuses)}; {balance}");
            Assert.All(statuses, s => Assert.Equal(HttpStatusCode.NoContent, s));
            Assert.Equal(700m, balance.Outstanding);
            Assert.Equal(0m, balance.Reserved);
        }
    }

    [Fact]
    public async Task Webhook_and_new_payment_on_the_same_obligation_do_not_overwrite_each_other()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var obligationId = await CreateObligationAsync(1000m);
            var settling = await CreatePaymentAsync(obligationId, 300m);

            var statuses = await Concurrently.RunAsync(2, async i =>
            {
                if (i == 0)
                {
                    using var webhook = await SendWebhookAsync(settling.Id, "succeeded");
                    return webhook.StatusCode;
                }

                using var client = ClientFor();
                using var post = await PostPaymentAsync(client, obligationId, 200m);
                return post.StatusCode;
            });

            var balance = await ReadBalanceAsync(obligationId);
            Assert.True(balance.IsConsistent, $"Round {round}: {Describe(statuses)}; {balance}");
            Assert.Equal([HttpStatusCode.NoContent, HttpStatusCode.Created], statuses);
            Assert.Equal(700m, balance.Outstanding);
            Assert.Equal(200m, balance.Reserved);
        }
    }

    [Fact]
    public async Task Paying_off_concurrently_with_two_payments_for_the_full_amount_accepts_one()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var obligationId = await CreateObligationAsync(250.50m);

            var created = await Concurrently.RunAsync(2, async _ =>
            {
                using var client = ClientFor();
                using var response = await PostPaymentAsync(client, obligationId, 250.50m);
                return response.StatusCode == HttpStatusCode.Created
                    ? await response.Content.ReadFromJsonAsync<PaymentDetails>(Json, Ct)
                    : null;
            });

            var accepted = Assert.Single(created, p => p is not null)!;
            using (var webhook = await SendWebhookAsync(accepted.Id, "succeeded"))
            {
                Assert.Equal(HttpStatusCode.NoContent, webhook.StatusCode);
            }

            var balance = await ReadBalanceAsync(obligationId);
            Assert.True(balance.IsConsistent, $"Round {round}: {balance}");
            Assert.Equal(0m, balance.Outstanding);
        }
    }

    [Fact]
    public async Task Concurrent_completions_of_one_payment_apply_it_exactly_once()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var obligationId = await CreateObligationAsync(1000m);
            var payment = await CreatePaymentAsync(obligationId, 300m);

            // Below HTTP: each call in its own scope, as concurrent webhook requests would be. Identical
            // final balances could hide a double application; the return value cannot.
            var applied = await Concurrently.RunAsync(10, async _ =>
            {
                await using var scope = Factory.Services.CreateAsyncScope();
                var completion = scope.ServiceProvider.GetRequiredService<PaymentCompletion>();
                return await completion.CompleteAsync(payment.Id, true, "prov-x", null, Ct);
            });

            Assert.Equal(1, applied.Count(a => a));
            var balance = await ReadBalanceAsync(obligationId);
            Assert.True(balance.IsConsistent, $"Round {round}: {balance}");
            Assert.Equal(700m, balance.Outstanding);
        }
    }

    [Fact]
    public async Task Provider_rejection_and_another_payments_webhook_on_the_same_obligation_both_apply()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var obligationId = await CreateObligationAsync(1000m);
            var settling = await CreatePaymentAsync(obligationId, 300m);
            var held = Provider.HoldNextSubmission();
            using var client = ClientFor();
            var rejectedPost = PostPaymentAsync(client, obligationId, 200m);
            await held.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

            await Concurrently.RunAsync(2, async i =>
            {
                if (i == 0)
                {
                    held.Answer.SetResult(new ProviderSubmission.Rejected("provider_rejected_400"));
                    using var post = await rejectedPost;
                    return post.StatusCode;
                }

                using var webhook = await SendWebhookAsync(settling.Id, "succeeded");
                return webhook.StatusCode;
            });

            var balance = await ReadBalanceAsync(obligationId);
            Assert.True(balance.IsConsistent, $"Round {round}: {balance}");
            Assert.Equal(700m, balance.Outstanding);
            Assert.Equal(0m, balance.Reserved);
        }
    }

    [Fact]
    public async Task Completion_ignores_stale_entities_the_caller_already_tracked()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var first = await CreatePaymentAsync(obligationId, 300m);
        var second = await CreatePaymentAsync(obligationId, 200m);

        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        // Track both rows now, then let another request change them.
        await db.Obligations.SingleAsync(o => o.Id == obligationId, Ct);
        await db.Payments.SingleAsync(p => p.Id == first.Id, Ct);
        using (var webhook = await SendWebhookAsync(first.Id, "succeeded"))
        {
            Assert.Equal(HttpStatusCode.NoContent, webhook.StatusCode);
        }

        var completion = scope.ServiceProvider.GetRequiredService<PaymentCompletion>();
        var appliedFirstAgain = await completion.CompleteAsync(first.Id, true, "prov-x", null, Ct);
        var appliedSecond = await completion.CompleteAsync(second.Id, true, "prov-y", null, Ct);

        Assert.False(appliedFirstAgain);
        Assert.True(appliedSecond);
        var balance = await ReadBalanceAsync(obligationId);
        Assert.True(balance.IsConsistent, balance.ToString());
        Assert.Equal(500m, balance.Outstanding);
        Assert.Equal(0m, balance.Reserved);
    }

    private async Task<BalanceSnapshot> ReadBalanceAsync(int obligationId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await BalanceSnapshot.ReadAsync(db, obligationId, Ct);
    }

    private static string Describe(IEnumerable<HttpStatusCode> statuses) =>
        string.Join(", ", statuses.GroupBy(s => s).Select(g => $"{(int)g.Key}×{g.Count()}"));
}
