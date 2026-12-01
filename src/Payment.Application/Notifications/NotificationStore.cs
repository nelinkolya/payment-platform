using Microsoft.EntityFrameworkCore;
using Payment.Application.Persistence;

namespace Payment.Application.Notifications;

public sealed class NotificationOptions
{
    public const string SectionName = "Notifications";

    /// <summary>How often the publisher looks for new notifications (the delay a dashboard sees, at most).</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(250);

    public int BatchSize { get; set; } = 200;

    /// <summary>Published rows are kept this long (for investigations), then cleanup deletes them.</summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(1);
}

/// <summary>Claims and marks notifications for the publisher.</summary>
public sealed class NotificationStore(PaymentsDbContext db, TimeProvider time)
{
    /// <summary>
    /// Publishes the oldest unpublished notifications with <paramref name="publish"/> (per partner, kinds merged)
    /// and marks them published, in one transaction. Rows locked by another publisher are skipped (READPAST), so
    /// two instances never publish the same row; if publishing throws, nothing is marked and they are retried.
    /// </summary>
    /// <returns>How many rows were published.</returns>
    public async Task<int> PublishPendingAsync(
        int batchSize,
        Func<int, ChangeKinds, Task> publish,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(publish);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var rows = await db
            .Notifications.FromSql(
                $"""
                SELECT TOP ({batchSize}) * FROM dbo.Notifications WITH (UPDLOCK, READPAST, ROWLOCK)
                WHERE PublishedAt IS NULL ORDER BY Id
                """
            )
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        if (rows.Count == 0)
        {
            return 0;
        }

        foreach (var partner in rows.GroupBy(r => r.PartnerId))
        {
            await publish(partner.Key, partner.Aggregate(ChangeKinds.None, (kinds, r) => kinds | r.Kinds));
        }

        var ids = rows.Select(r => r.Id).ToList();
        var now = time.GetUtcNow();
        await db
            .Notifications.Where(n => ids.Contains(n.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.PublishedAt, now), cancellationToken);
        await transaction.CommitAsync(CancellationToken.None);
        return rows.Count;
    }
}
