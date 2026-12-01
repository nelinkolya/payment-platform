using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Mandates;
using Payment.Application.Messaging;
using Payment.Application.Persistence;
using Payment.TestInfrastructure;

namespace Payment.ConcurrencyTests;

/// <summary>Mandates under concurrency (ADR 0015): one live mandate per obligation, one revocation.</summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class ConcurrentMandateTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    private const int Rounds = 5;

    [Fact]
    public async Task Ten_mandate_requests_under_different_keys_create_one_mandate()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var obligationId = await CreateObligationAsync(1000m);

            var responses = await Concurrently.RunAsync(10, async i =>
            {
                using var response = await PostMandateAsync(obligationId, "6789");
                return (
                    response.StatusCode,
                    Code: response.IsSuccessStatusCode ? null : await ProblemCodeAsync(response)
                );
            });

            Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
            Assert.All(responses.Where(r => r.StatusCode != HttpStatusCode.Created), r =>
                Assert.Equal((HttpStatusCode.Conflict, "mandate_already_exists"), r)
            );
            Assert.Equal(1, await CountAsync(db => db.Mandates.CountAsync(m => m.ObligationId == obligationId, Ct)));
        }
    }

    [Fact]
    public async Task Ten_revocations_at_once_revoke_once_and_tell_the_provider_once()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var obligationId = await CreateObligationAsync(1000m);
            Guid mandateId;
            using (var created = await PostMandateAsync(obligationId, "6789"))
            {
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                mandateId = (await created.Content.ReadFromJsonAsync<MandateDetails>(Json, Ct))!.Id;
            }

            var statuses = await Concurrently.RunAsync(10, async _ =>
            {
                using var response = await RevokeAsync(obligationId, mandateId: mandateId);
                return response.StatusCode;
            });

            Assert.All(statuses, s => Assert.Equal(HttpStatusCode.OK, s));
            var messages = await CountAsync(db =>
                db.OutboxMessages.Where(m => m.Type == OutboxMessage.RevokeMandate)
                    .Join(
                        db.Mandates.Where(x => x.ObligationId == obligationId),
                        m => m.MandateId,
                        x => x.Id,
                        (m, _) => m
                    )
                    .CountAsync(Ct)
            );
            Assert.Equal(1, messages);
            // Dispatched inline by the one request that revoked: the provider hears it once.
            Assert.Single(Provider.MandateRevocations, id => id == FakePaymentProvider.ProviderMandateIdFor(mandateId));
        }
    }

    private async Task<int> CountAsync(Func<PaymentsDbContext, Task<int>> query)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<PaymentsDbContext>());
    }
}
