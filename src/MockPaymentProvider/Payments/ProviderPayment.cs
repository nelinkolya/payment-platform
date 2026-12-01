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
    public const int MaxIdempotencyKeyLength = 100;
    public const string FasterRoute = "faster";

    private ProviderPayment() { }

    public ProviderPayment(
        Guid id,
        string merchantReference,
        decimal amount,
        string currency,
        string? idempotencyKey,
        DateTimeOffset createdAt,
        Guid? mandateId = null,
        bool faster = false
    )
    {
        MandateId = mandateId;
        Faster = faster;
        Id = id;
        MerchantReference = merchantReference;
        Amount = amount;
        Currency = currency;
        IdempotencyKey = idempotencyKey;
        Status = ProviderPaymentStatus.Pending;
        CreatedAt = createdAt;
        // The merchant's trace (W3C traceparent of the request): processing and the webhook continue it.
        TraceParent = System.Diagnostics.Activity.Current?.Id;
    }

    public Guid Id { get; private set; }

    /// <summary>The merchant's own id for the payment (our payment id).</summary>
    public string MerchantReference { get; private set; } = null!;

    public decimal Amount { get; private set; }

    /// <summary>The merchant's Idempotency-Key: a repeat with it returns this payment instead of a new one.</summary>
    public string? IdempotencyKey { get; private set; }

    public string Currency { get; private set; } = null!;

    public ProviderPaymentStatus Status { get; private set; }

    public string? DeclineReason { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset? CompletedAt { get; private set; }

    public DateTimeOffset? WebhookDeliveredAt { get; private set; }

    /// <summary>A direct debit under this mandate (phase 6c), checked when the payment was accepted.</summary>
    public Guid? MandateId { get; private set; }

    /// <summary>The faster route: decided without the processing delay (the simulation's faster payments).</summary>
    public bool Faster { get; private set; }

    /// <summary>W3C traceparent of the request that created it (null outside a trace).</summary>
    public string? TraceParent { get; private set; }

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
