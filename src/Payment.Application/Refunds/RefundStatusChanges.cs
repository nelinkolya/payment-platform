using Microsoft.EntityFrameworkCore;
using Payment.Application.Notifications;
using Payment.Application.Persistence;
using Payment.Domain.Refunds;

namespace Payment.Application.Refunds;

/// <summary>Conditional refund status changes that respect the allowed transitions.</summary>
public static class RefundStatusChanges
{
    /// <summary>One conditional UPDATE: a concurrent outcome is never overwritten. Returns rows changed.</summary>
    public static Task<int> MoveAsync(
        PaymentsDbContext db,
        Guid refundId,
        RefundStatus to,
        DateTimeOffset now,
        string? providerRefundId = null
    )
    {
        ArgumentNullException.ThrowIfNull(db);
        var sources = to.AllowedSources();
        var kinds = (int)ChangeKinds.Payments;
        // With its dashboard notification, in one transaction (ADR 0018).
        return Notifications.Notifications.WithNotificationAsync(
            db,
            () =>
                db
                    .Refunds.Where(r => r.Id == refundId && sources.Contains(r.Status))
                    .ExecuteUpdateAsync(s =>
                        s.SetProperty(r => r.Status, to)
                            .SetProperty(r => r.ProviderRefundId, r => providerRefundId ?? r.ProviderRefundId)
                            .SetProperty(r => r.UpdatedAt, now)
                    ),
            () =>
                db.Database.ExecuteSqlAsync(
                    $"""
                    INSERT INTO dbo.Notifications (PartnerId, Kinds, CreatedAt)
                    SELECT PartnerId, {kinds}, {now} FROM dbo.Refunds WHERE Id = {refundId}
                    """
                )
        );
    }
}
