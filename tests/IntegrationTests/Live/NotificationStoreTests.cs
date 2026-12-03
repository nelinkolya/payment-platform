using System.Xml.Linq;
using Microsoft.Data.SqlClient;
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

    [Fact]
    public async Task The_poll_compiled_on_a_small_table_reads_only_the_pending_index()
    {
        // Regression (ADR 0018): compiled while the table was small, the poll's plan scanned the clustered index
        // and stayed cached as the table grew (an idle poll read 75 pages at 10 000 published rows, 735 at
        // 100 000). The covering filtered index is the plan at any size; this table is small, the risky case.
        await AddAsync(1, ChangeKinds.Payments);
        await PublishAsync((_, _) => Task.CompletedTask);
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        // The publisher's own command (its SQL and its typed @p, sent as sp_executesql like the API sends it) with
        // its actual plan, on a connection of its own (not pooled: STATISTICS XML stays on for the connection's life).
        await using var poll = NotificationStore.Pending(db, 200).CreateDbCommand();
        var unpooled = new SqlConnectionStringBuilder(db.Database.GetConnectionString()) { Pooling = false };
        await using var connection = new SqlConnection(unpooled.ConnectionString);
        await connection.OpenAsync(Ct);
        await using (var on = new SqlCommand("SET STATISTICS XML ON", connection))
        {
            await on.ExecuteNonQueryAsync(Ct);
        }

        var plans = new List<XDocument>();
        await using (var command = new SqlCommand(poll.CommandText, connection))
        {
            foreach (SqlParameter parameter in poll.Parameters)
            {
                command.Parameters.Add(((ICloneable)parameter).Clone());
            }

            await using var reader = await command.ExecuteReaderAsync(Ct);
            do
            {
                // The query's rows first, then its plan as a result set of its own.
                var isPlan = reader.FieldCount == 1 && reader.GetName(0).Contains("Showplan", StringComparison.Ordinal);
                while (await reader.ReadAsync(Ct))
                {
                    if (isPlan)
                    {
                        plans.Add(XDocument.Parse(reader.GetString(0)));
                    }
                }
            } while (await reader.NextResultAsync(Ct));
        }

        Assert.Single(plans);
        var indexes = plans
            .SelectMany(plan => plan.Descendants().Where(e => e.Name.LocalName == "Object"))
            .Where(o => (string?)o.Attribute("Table") == "[Notifications]")
            .Select(o => (string?)o.Attribute("Index"))
            .Distinct()
            .ToList();
        Assert.Equal(["[IX_Notifications_Pending]"], indexes);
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
