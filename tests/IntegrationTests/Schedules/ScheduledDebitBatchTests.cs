using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Payment.Application.Schedules;
using Payment.TestInfrastructure;

namespace Payment.IntegrationTests.Schedules;

/// <summary>The job's batch: an instalment that cannot be debited now must not starve the ones behind it.</summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class ScheduledDebitBatchTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.Zero));

    protected override TimeProvider Time => _clock;

    protected override IReadOnlyDictionary<string, string?> Settings =>
        new Dictionary<string, string?> { ["Collection:BatchSize"] = "1", ["Outbox:PollInterval"] = "01:00:00" };

    [Fact]
    public async Task A_blocked_instalment_due_first_does_not_take_the_whole_batch()
    {
        // Due first, but blocked: a payment in flight leaves less available than the instalment.
        var blocked = await ScheduleWithMandateAsync(new DateOnly(2027, 1, 15));
        await CreatePaymentAsync(blocked, 900m);
        // Due later and fully funded.
        var funded = await ScheduleWithMandateAsync(new DateOnly(2027, 1, 20));
        _clock.SetUtcNow(new DateTimeOffset(2027, 1, 20, 15, 0, 0, TimeSpan.Zero));

        await using var scope = Factory.Services.CreateAsyncScope();
        var due = await scope.ServiceProvider.GetRequiredService<ScheduledDebits>().FindDueAsync(Ct);

        Assert.Equal(funded, Assert.Single(due).ObligationId);
    }

    private async Task<int> ScheduleWithMandateAsync(DateOnly firstDate)
    {
        var obligationId = await CreateObligationAsync(1000m);
        await CreateScheduleAsync(obligationId, 4, firstDate);
        using var created = await PostMandateAsync(obligationId, "6789");
        Assert.True(created.IsSuccessStatusCode);
        return obligationId;
    }
}
