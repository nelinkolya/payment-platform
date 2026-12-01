namespace Payment.Domain.Mandates;

public enum MandateStatus
{
    /// <summary>Created; its registration with the provider is queued (outbox) or in flight.</summary>
    Pending,

    /// <summary>The provider registered it: automatic debits for the obligation may use it.</summary>
    Active,

    /// <summary>The provider refused it (e.g. the bank rejected the account). Final.</summary>
    Failed,

    /// <summary>Revoked by an operator. Final. Effective at once; the provider is told through the outbox.</summary>
    Revoked,
}

/// <summary>
/// The customer's authorisation to debit their account automatically for one obligation (spec §4.2,
/// ADR 0015). At most one live (pending or active) mandate per obligation.
/// </summary>
public sealed class Mandate
{
    public const int MaxFailureReasonLength = 200;

    private Mandate() { }

    private Mandate(int partnerId, int obligationId, string accountLast4, int operatorId, DateTimeOffset now)
    {
        Id = Guid.CreateVersion7();
        PartnerId = partnerId;
        ObligationId = obligationId;
        AccountLast4 = accountLast4;
        Status = MandateStatus.Pending;
        CreatedByOperatorId = operatorId;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public Guid Id { get; private set; }

    public int PartnerId { get; private set; }

    public int ObligationId { get; private set; }

    /// <summary>The last four digits of the customer's bank account (the only part we keep).</summary>
    public string AccountLast4 { get; private set; } = null!;

    public MandateStatus Status { get; private set; }

    /// <summary>The provider's id, once it registered the mandate.</summary>
    public string? ProviderMandateId { get; private set; }

    public string? FailureReason { get; private set; }

    public int CreatedByOperatorId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public int? RevokedByOperatorId { get; private set; }

    public DateTimeOffset? RevokedAt { get; private set; }

    /// <summary>When the provider confirmed the revocation (null until the outbox message got through).</summary>
    public DateTimeOffset? ProviderRevokedAt { get; private set; }

    public bool IsLive => Status is MandateStatus.Pending or MandateStatus.Active;

    public static Mandate Create(
        int partnerId,
        int obligationId,
        string accountLast4,
        int operatorId,
        DateTimeOffset now
    )
    {
        if (accountLast4 is not { Length: 4 } || !accountLast4.All(char.IsAsciiDigit))
        {
            throw new DomainException("invalid_account", "Give the last 4 digits of the bank account.");
        }

        return new Mandate(partnerId, obligationId, accountLast4, operatorId, now);
    }

    // Pending → Active | Failed is decided by the provider's answer and applied by the outbox dispatcher as a
    // conditional UPDATE (MandateStatusChanges), so a dispatcher that lost its lease can never write over a
    // later revocation.

    /// <summary>
    /// Stops automatic debits at once. Only an active mandate: a pending one has no provider id yet, and
    /// revoking it would race its own registration.
    /// </summary>
    /// <returns>False if it was already revoked (a repeated revoke is not an error).</returns>
    public bool Revoke(int operatorId, DateTimeOffset now)
    {
        switch (Status)
        {
            case MandateStatus.Revoked:
                return false;
            case MandateStatus.Pending:
                throw new DomainException(
                    "mandate_pending",
                    "The mandate is still being registered with the provider; revoke it once it is active."
                );
            case MandateStatus.Failed:
                throw new DomainException("mandate_not_active", "The mandate failed; there is nothing to revoke.");
        }

        Status = MandateStatus.Revoked;
        RevokedByOperatorId = operatorId;
        RevokedAt = now;
        UpdatedAt = now;
        return true;
    }
}
