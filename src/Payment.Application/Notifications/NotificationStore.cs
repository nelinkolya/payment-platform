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

/// <summary>An unpublished notification, as the publisher reads it.</summary>
public sealed record PendingNotification(long Id, int PartnerId, ChangeKinds Kinds);

/// <summary>Claims and marks notifications for the publisher.</summary>
public sealed class NotificationStore(PaymentsDbContext db, TimeProvider time)
{
    /// <summary>SQL comments on the publisher's two statements: they find them in the plan cache.</summary>
    public const string PendingTag = "NotificationStore.Pending";

    public const string MarkPublishedTag = "NotificationStore.MarkPublished";

    /// <summary>
    /// The publisher's poll, run every <see cref="NotificationOptions.PollInterval"/>: the oldest unpublished
    /// notifications. Served by the covering filtered index IX_Notifications_Pending alone (ADR 0018).
    /// </summary>
    public static IQueryable<PendingNotification> Pending(PaymentsDbContext db, int batchSize) =>
        db
            .Notifications.AsNoTracking()
            .TagWith(PendingTag)
            .Where(n => n.PublishedAt == null)
            .OrderBy(n => n.Id)
            .Take(batchSize)
            .Select(n => new PendingNotification(n.Id, n.PartnerId, n.Kinds));

    /// <summary>
    /// Publishes the oldest unpublished notifications with <paramref name="publish"/> (per partner, kinds merged),
    /// then marks them. No transaction is held while publishing (that is network I/O): the rows are read without
    /// locks and marked afterwards only if still unpublished. Two publishers may then both send a row; a hint is
    /// harmless twice. If publishing throws, nothing is marked and the rows are retried.
    /// </summary>
    /// <returns>How many rows were published.</returns>
    public async Task<int> PublishPendingAsync(
        int batchSize,
        Func<int, ChangeKinds, Task> publish,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(publish);
        var rows = await Pending(db, batchSize).ToListAsync(cancellationToken);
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
            .Notifications.TagWith(MarkPublishedTag)
            .Where(n => ids.Contains(n.Id) && n.PublishedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.PublishedAt, now), CancellationToken.None);
        return rows.Count;
    }
}
