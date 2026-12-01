namespace MockPaymentProvider.Mandates;

public enum ProviderMandateStatus
{
    Active,
    Revoked,
}

/// <summary>
/// A customer's authorisation for the merchant to debit their account automatically (a direct-debit mandate).
/// Registered synchronously: the answer to <c>POST /mandates</c> is final, no webhook.
/// </summary>
public sealed class ProviderMandate
{
    /// <summary>An account ending in these digits is refused (as amounts ending in .13 are declined).</summary>
    public const string RejectedAccountLast4 = "0013";

    private ProviderMandate() { }

    public ProviderMandate(
        Guid id,
        string merchantReference,
        string accountLast4,
        string? idempotencyKey,
        DateTimeOffset createdAt
    )
    {
        Id = id;
        MerchantReference = merchantReference;
        AccountLast4 = accountLast4;
        IdempotencyKey = idempotencyKey;
        Status = ProviderMandateStatus.Active;
        CreatedAt = createdAt;
    }

    public Guid Id { get; private set; }

    /// <summary>The merchant's own id for the mandate.</summary>
    public string MerchantReference { get; private set; } = null!;

    public string AccountLast4 { get; private set; } = null!;

    public string? IdempotencyKey { get; private set; }

    public ProviderMandateStatus Status { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset? RevokedAt { get; private set; }

    /// <summary>Idempotent: revoking a revoked mandate changes nothing.</summary>
    public void Revoke(DateTimeOffset now)
    {
        if (Status == ProviderMandateStatus.Revoked)
        {
            return;
        }

        Status = ProviderMandateStatus.Revoked;
        RevokedAt = now;
    }
}
