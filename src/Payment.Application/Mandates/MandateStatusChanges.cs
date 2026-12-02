using Microsoft.EntityFrameworkCore;
using Payment.Application.Notifications;
using Payment.Application.Persistence;
using Payment.Domain.Mandates;

namespace Payment.Application.Mandates;

/// <summary>
/// The provider's answer to a registration, applied as conditional UPDATEs (ADR 0015): only a mandate that is
/// still Pending changes. A dispatcher that lost its lease and answers late therefore cannot turn a mandate
/// that was meanwhile activated and revoked back into Active.
/// </summary>
public static class MandateStatusChanges
{
    public static Task<int> ActivateAsync(
        PaymentsDbContext db,
        Guid mandateId,
        string providerMandateId,
        DateTimeOffset now
    ) =>
        Notified(db, mandateId, now, () =>
            db
                .Mandates.Where(m => m.Id == mandateId && m.Status == MandateStatus.Pending)
                .ExecuteUpdateAsync(s =>
                    s.SetProperty(m => m.Status, MandateStatus.Active)
                        .SetProperty(m => m.ProviderMandateId, providerMandateId)
                        .SetProperty(m => m.UpdatedAt, now)
                )
        );

    public static Task<int> FailAsync(PaymentsDbContext db, Guid mandateId, string reason, DateTimeOffset now)
    {
        var trimmed =
            reason.Length > Mandate.MaxFailureReasonLength ? reason[..Mandate.MaxFailureReasonLength] : reason;
        return Notified(db, mandateId, now, () =>
            db
                .Mandates.Where(m => m.Id == mandateId && m.Status == MandateStatus.Pending)
                .ExecuteUpdateAsync(s =>
                    s.SetProperty(m => m.Status, MandateStatus.Failed)
                        .SetProperty(m => m.FailureReason, trimmed)
                        .SetProperty(m => m.UpdatedAt, now)
                )
        );
    }

    public static Task<int> ConfirmRevokedAsync(PaymentsDbContext db, Guid mandateId, DateTimeOffset now) =>
        Notified(db, mandateId, now, () =>
            db
                .Mandates.Where(m =>
                    m.Id == mandateId && m.Status == MandateStatus.Revoked && m.ProviderRevokedAt == null
                )
                .ExecuteUpdateAsync(s =>
                    s.SetProperty(m => m.ProviderRevokedAt, now).SetProperty(m => m.UpdatedAt, now)
                )
        );

    /// <summary>The change and its dashboard notification, in one transaction (ADR 0018).</summary>
    private static Task<int> Notified(
        PaymentsDbContext db,
        Guid mandateId,
        DateTimeOffset now,
        Func<Task<int>> change
    ) =>
        Notifications.Notifications.WithNotificationAsync(db, change, () =>
            Notifications.Notifications.AddForMandateAsync(
                db,
                mandateId,
                ChangeKinds.Obligations,
                now,
                CancellationToken.None
            )
        );
}
