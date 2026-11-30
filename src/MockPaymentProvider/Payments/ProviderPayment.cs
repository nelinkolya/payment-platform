namespace MockPaymentProvider.Payments;

public enum ProviderPaymentStatus
{
    Pending,
    Succeeded,
    Declined,
}

/// <summary>A payment as the provider sees it, stored in ProviderDb.</summary>
public sealed class ProviderPayment
{
    private ProviderPayment() { }

    public ProviderPayment(Guid id, string merchantReference, decimal amount, string currency, DateTimeOffset createdAt)
    {
        Id = id;
        MerchantReference = merchantReference;
        Amount = amount;
        Currency = currency;
        Status = ProviderPaymentStatus.Pending;
        CreatedAt = createdAt;
    }

    public Guid Id { get; private set; }

    /// <summary>The merchant's own id for the payment (our payment id).</summary>
    public string MerchantReference { get; private set; } = null!;

    public decimal Amount { get; private set; }

    public string Currency { get; private set; } = null!;

    public ProviderPaymentStatus Status { get; private set; }

    public string? DeclineReason { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset? CompletedAt { get; private set; }

    public DateTimeOffset? WebhookDeliveredAt { get; private set; }

    public void Complete(bool succeeded, string? declineReason, DateTimeOffset now)
    {
        if (Status != ProviderPaymentStatus.Pending)
        {
            return;
        }

        Status = succeeded ? ProviderPaymentStatus.Succeeded : ProviderPaymentStatus.Declined;
        DeclineReason = succeeded ? null : declineReason;
        CompletedAt = now;
    }

    public void MarkWebhookDelivered(DateTimeOffset now) => WebhookDeliveredAt = now;
}
