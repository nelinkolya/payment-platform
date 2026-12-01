namespace MockPaymentProvider.Payments;

public enum ProviderRefundStatus
{
    Pending,
    Succeeded,
}

/// <summary>
/// A refund of a succeeded payment, as the provider sees it. Full refunds only: at most one per payment
/// (unique index), which is also what a merchant retrying under a different key runs into.
/// </summary>
public sealed class ProviderRefund
{
    private ProviderRefund() { }

    public ProviderRefund(
        Guid id,
        Guid paymentId,
        string merchantReference,
        decimal amount,
        string currency,
        string? idempotencyKey,
        DateTimeOffset createdAt
    )
    {
        Id = id;
        PaymentId = paymentId;
        MerchantReference = merchantReference;
        Amount = amount;
        Currency = currency;
        IdempotencyKey = idempotencyKey;
        Status = ProviderRefundStatus.Pending;
        CreatedAt = createdAt;
        // The merchant's trace (W3C traceparent of the request): processing and the webhook continue it.
        TraceParent = System.Diagnostics.Activity.Current?.Id;
    }

    public Guid Id { get; private set; }

    public Guid PaymentId { get; private set; }

    /// <summary>The merchant's own id for the refund (our refund id).</summary>
    public string MerchantReference { get; private set; } = null!;

    public decimal Amount { get; private set; }

    public string Currency { get; private set; } = null!;

    public string? IdempotencyKey { get; private set; }

    public ProviderRefundStatus Status { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset? CompletedAt { get; private set; }

    public DateTimeOffset? WebhookDeliveredAt { get; private set; }

    /// <summary>W3C traceparent of the request that created it (null outside a trace).</summary>
    public string? TraceParent { get; private set; }

    /// <summary>The money goes back to the customer. A refund of a captured payment does not fail here.</summary>
    public void Complete(DateTimeOffset now)
    {
        if (Status != ProviderRefundStatus.Pending)
        {
            return;
        }

        Status = ProviderRefundStatus.Succeeded;
        CompletedAt = now;
    }

    public void MarkWebhookDelivered(DateTimeOffset now) => WebhookDeliveredAt = now;
}
