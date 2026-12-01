using System.Net;
using Microsoft.Extensions.Time.Testing;
using Payment.TestInfrastructure;

namespace Payment.ConcurrencyTests;

/// <summary>
/// Two operators save the same instalment at the same moment, both from the same version (ADR 0017): exactly
/// one wins, the other gets 412, and the stored row is the winner's, whole.
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class ConcurrentEditTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    private const int Rounds = 5;

    protected override TimeProvider Time { get; } =
        new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task Two_operators_saving_from_the_same_version_at_once_one_wins_one_gets_412()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var obligationId = await CreateObligationAsync(1000m);
            var instalment = (await CreateScheduleAsync(obligationId, 4, new DateOnly(2027, 1, 15))).Instalments[1];
            using var alice = ClientFor(@operator: "alice");
            using var bob = ClientFor(@operator: "bob");
            decimal[] amounts = [200m, 150m]; // both within what is owed: only the version decides

            var statuses = await Concurrently.RunAsync(2, async i =>
            {
                using var response = await PutInstalmentAsync(
                    obligationId,
                    instalment.Id,
                    instalment.DueDate,
                    amounts[i],
                    i == 0 ? alice : bob,
                    instalment.Version
                );
                return response.StatusCode;
            });

            Assert.Equal(1, statuses.Count(s => s == HttpStatusCode.OK));
            Assert.Equal(1, statuses.Count(s => s == HttpStatusCode.PreconditionFailed));
            var winner = Array.IndexOf(statuses, HttpStatusCode.OK);
            var stored = (await ReadScheduleAsync(obligationId)).Instalments.Single(x => x.Id == instalment.Id);
            Assert.Equal((amounts[winner], winner + 1), (stored.Amount.Amount, stored.UpdatedByOperatorId));
        }
    }
}
