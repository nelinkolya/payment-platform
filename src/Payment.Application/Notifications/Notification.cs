using Microsoft.EntityFrameworkCore;
using Payment.Application.Persistence;

namespace Payment.Application.Notifications;

/// <summary>What changed, as the dashboard caches it (ADR 0018): a hint to refetch, never the data itself.</summary>
[Flags]
public enum ChangeKinds
{
    None = 0,

    /// <summary>Payments and refunds: the lists, details, stats.</summary>
    Payments = 1,

    /// <summary>Obligations and what hangs off them: balances, schedules, mandates.</summary>
    Obligations = 2,
}

/// <summary>
/// "Something of this partner changed": written in the same transaction as the change (transactional outbox,
/// ADR 0006/0018), published to the partner's dashboards over SignalR after the commit by
/// <c>NotificationPublisher</c>. A hint only: duplicates and order do not matter, and a client that missed some
/// (disconnected) refetches everything when it reconnects.
/// </summary>
public sealed class Notification
{
    private Notification() { }

    public Notification(int partnerId, ChangeKinds kinds, DateTimeOffset createdAt)
    {
        PartnerId = partnerId;
        Kinds = kinds;
        CreatedAt = createdAt;
    }

    public long Id { get; private set; }

    public int PartnerId { get; private set; }

    public ChangeKinds Kinds { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset? PublishedAt { get; private set; }
}

/// <summary>Writing notifications next to the changes they describe.</summary>
public static class Notifications
{
    /// <summary>Adds one to the context: saved by the caller's SaveChanges, in the caller's transaction.</summary>
    public static void Add(PaymentsDbContext db, int partnerId, ChangeKinds kinds, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(db);
        db.Notifications.Add(new Notification(partnerId, kinds, now));
    }

    /// <summary>
    /// For changes made by a single UPDATE statement (ExecuteUpdate): one INSERT taking the partner from the
    /// payment, to run in the same transaction as that UPDATE.
    /// </summary>
    public static Task<int> AddForPaymentAsync(
        PaymentsDbContext db,
        Guid paymentId,
        ChangeKinds kinds,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(db);
        var value = (int)kinds;
        return db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO dbo.Notifications (PartnerId, Kinds, CreatedAt)
            SELECT PartnerId, {value}, {now} FROM dbo.Payments WHERE Id = {paymentId}
            """,
            cancellationToken
        );
    }

    /// <summary>The same, taking the partner from a refund.</summary>
    public static Task<int> AddForRefundAsync(
        PaymentsDbContext db,
        Guid refundId,
        ChangeKinds kinds,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(db);
        var value = (int)kinds;
        return db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO dbo.Notifications (PartnerId, Kinds, CreatedAt)
            SELECT PartnerId, {value}, {now} FROM dbo.Refunds WHERE Id = {refundId}
            """,
            cancellationToken
        );
    }

    /// <summary>The same, taking the partner from a mandate.</summary>
    public static Task<int> AddForMandateAsync(
        PaymentsDbContext db,
        Guid mandateId,
        ChangeKinds kinds,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(db);
        var value = (int)kinds;
        return db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO dbo.Notifications (PartnerId, Kinds, CreatedAt)
            SELECT PartnerId, {value}, {now} FROM dbo.Mandates WHERE Id = {mandateId}
            """,
            cancellationToken
        );
    }

    /// <summary>
    /// Runs <paramref name="change"/> (a single-statement change) and, if it changed a row, the INSERT of its
    /// notification, in one transaction (the caller's, or its own).
    /// </summary>
    public static async Task<int> WithNotificationAsync(
        PaymentsDbContext db,
        Func<Task<int>> change,
        Func<Task<int>> notify
    )
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(notify);
        var own = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync() : null;
        await using var _ = own;
        var rows = await change();
        if (rows > 0)
        {
            await notify();
        }

        if (own is not null)
        {
            await own.CommitAsync(CancellationToken.None);
        }

        return rows;
    }
}
