using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Payment.Application.Notifications;
using Payment.Application.Persistence;
using Payment.Domain.Payments;

namespace Payment.Application.Payments;

/// <summary>Conditional status changes that respect the allowed transitions (spec §4).</summary>
public static class PaymentStatusChanges
{
    /// <summary>
    /// Moves the payment to <paramref name="to"/> only from a status that allows it; one statement, so a
    /// concurrent change (a webhook) is never overwritten by a stale decision. Returns rows changed (0 or 1).
    /// </summary>
    /// <remarks>With its dashboard notification, in one transaction (ADR 0018).</remarks>
    public static Task<int> MoveAsync(
        PaymentsDbContext db,
        Guid paymentId,
        PaymentStatus to,
        DateTimeOffset now,
        string? providerPaymentId = null
    )
    {
        ArgumentNullException.ThrowIfNull(db);
        var sources = to.AllowedSources();
        return Notifications.Notifications.WithNotificationAsync(
            db,
            () =>
                db
                    .Payments.Where(p => p.Id == paymentId && sources.Contains(p.Status))
                    .ExecuteUpdateAsync(s =>
                        s.SetProperty(p => p.Status, to)
                            .SetProperty(p => p.ProviderPaymentId, p => providerPaymentId ?? p.ProviderPaymentId)
                            .SetProperty(p => p.UpdatedAt, now)
                    ),
            () =>
                Notifications.Notifications.AddForPaymentAsync(
                    db,
                    paymentId,
                    ChangeKinds.Payments,
                    now,
                    CancellationToken.None
                )
        );
    }

    public static string Describe(PaymentStatus from, PaymentStatus to) =>
        string.Create(CultureInfo.InvariantCulture, $"{from} → {to}");
}
