using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Payment.Application.Idempotency;
using Payment.Application.Persistence;
using Payment.Domain.Payments;
using Payment.Domain.Refunds;

namespace Payment.Application.Reconciliation;

public sealed class CleanupOptions
{
    public const string SectionName = "Cleanup";

    public string Schedule { get; set; } = "30 3 * * *"; // daily, 03:30 UTC

    /// <summary>Processed outbox messages are kept this long for investigations.</summary>
    public TimeSpan OutboxRetention { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    /// Inbox rows are the duplicate filter for provider events: keep them longer than the provider could
    /// plausibly redeliver an event.
    /// </summary>
    public TimeSpan InboxRetention { get; set; } = TimeSpan.FromDays(30);
}

public sealed record CleanupResult(
    int IdempotencyRecords,
    int OutboxMessages,
    int InboxMessages,
    int ReconciliationChecks,
    int RefundReconciliationChecks,
    int Notifications = 0
);

/// <summary>Deletes what has outlived its purpose (ADR 0007). Never touches anything still in progress.</summary>
public sealed class MaintenanceCleanup(
    PaymentsDbContext db,
    IOptions<CleanupOptions> options,
    IOptions<Notifications.NotificationOptions> notificationOptions,
    TimeProvider time
)
{
    /// <summary>Small batches: short transactions, no lock escalation that would block the hot tables.</summary>
    private const int BatchSize = 1000;

    private static async Task<int> DeleteInBatchesAsync<T>(IQueryable<T> rows, CancellationToken cancellationToken)
    {
        var total = 0;
        int deleted;
        do
        {
            deleted = await rows.Take(BatchSize).ExecuteDeleteAsync(cancellationToken);
            total += deleted;
        } while (deleted == BatchSize);

        return total;
    }

    public async Task<CleanupResult> RunAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var outboxBefore = now - options.Value.OutboxRetention;
        var inboxBefore = now - options.Value.InboxRetention;

        // Only completed keys expire; an in-progress key must keep blocking duplicates (phase 3).
        var keys = await DeleteInBatchesAsync(
            db.IdempotencyRecords.Where(r => r.Status == IdempotencyStatus.Completed && r.ExpiresAt <= now),
            cancellationToken
        );
        var outbox = await DeleteInBatchesAsync(
            db.OutboxMessages.Where(m => m.ProcessedAt != null && m.ProcessedAt <= outboxBefore),
            cancellationToken
        );
        var inbox = await DeleteInBatchesAsync(
            db.InboxMessages.Where(m => m.ReceivedAt <= inboxBefore),
            cancellationToken
        );
        // A final payment is never a reconciliation candidate again: its check row has no further use.
        var checks = await DeleteInBatchesAsync(
            db.ReconciliationChecks.Where(c =>
                db.Payments.Any(p =>
                    p.Id == c.PaymentId && (p.Status == PaymentStatus.Succeeded || p.Status == PaymentStatus.Failed)
                )
            ),
            cancellationToken
        );
        var refundChecks = await DeleteInBatchesAsync(
            db.RefundReconciliationChecks.Where(c =>
                db.Refunds.Any(r =>
                    r.Id == c.RefundId && (r.Status == RefundStatus.Succeeded || r.Status == RefundStatus.Failed)
                )
            ),
            cancellationToken
        );
        // Published dashboard hints have no further use (ADR 0018).
        var notificationsBefore = now - notificationOptions.Value.Retention;
        var notifications = await DeleteInBatchesAsync(
            db.Notifications.Where(n => n.PublishedAt != null && n.PublishedAt <= notificationsBefore),
            cancellationToken
        );
        return new CleanupResult(keys, outbox, inbox, checks, refundChecks, notifications);
    }
}
