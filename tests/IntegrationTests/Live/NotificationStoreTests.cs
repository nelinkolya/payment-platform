using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Notifications;
using Payment.Application.Persistence;
using Payment.Application.Reconciliation;
using Payment.TestInfrastructure;

namespace Payment.IntegrationTests.Live;

/// <summary>The notifications relay on its own (ADR 0018); the host's publisher is idle in this class.</summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class NotificationStoreTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    protected override IReadOnlyDictionary<string, string?> Settings =>
        new Dictionary<string, string?>
        {
            ["Notifications:PollInterval"] = "01:00:00",
            ["Notifications:Retention"] = "00:00:00",
        };

    [Fact]
    public async Task A_failed_send_leaves_the_rows_unpublished_and_a_later_one_publishes_them_merged_per_partner()
    {
        await AddAsync(1, ChangeKinds.Payments);
        await AddAsync(1, ChangeKinds.Obligations);
        await AddAsync(2, ChangeKinds.Payments);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PublishAsync((_, _) => throw new InvalidOperationException("the hub is down"))
        );
        Assert.Equal(3, await PendingAsync());

        var sent = new List<(int, ChangeKinds)>();
        var published = await PublishAsync(
            (partner, kinds) =>
            {
                sent.Add((partner, kinds));
                return Task.CompletedTask;
            }
        );

        Assert.Equal(3, published);
        Assert.Equal([(1, ChangeKinds.Payments | ChangeKinds.Obligations), (2, ChangeKinds.Payments)], sent.Order());
        Assert.Equal(0, await PendingAsync());
    }

    [Fact]
    public async Task Cleanup_deletes_published_notifications_after_the_configured_retention()
    {
        await AddAsync(1, ChangeKinds.Payments);
        await PublishAsync((_, _) => Task.CompletedTask);
        await AddAsync(1, ChangeKinds.Payments); // not published yet: kept

        await using var scope = Factory.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<MaintenanceCleanup>().RunAsync(Ct);

        Assert.True(result.Notifications >= 1);
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        Assert.False(await db.Notifications.AnyAsync(n => n.PublishedAt != null, Ct));
        Assert.True(await db.Notifications.AnyAsync(n => n.PublishedAt == null, Ct));
    }

    private async Task AddAsync(int partnerId, ChangeKinds kinds)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        Notifications.Add(db, partnerId, kinds, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync(Ct);
    }

    private async Task<int> PublishAsync(Func<int, ChangeKinds, Task> publish)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await scope
            .ServiceProvider.GetRequiredService<NotificationStore>()
            .PublishPendingAsync(100, publish, Ct);
    }

    private async Task<int> PendingAsync()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await scope
            .ServiceProvider.GetRequiredService<PaymentsDbContext>()
            .Notifications.CountAsync(n => n.PublishedAt == null, Ct);
    }
}
