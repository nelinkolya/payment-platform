namespace Payment.Domain.Obligations;

/// <summary>
/// A customer's debt, repaid by payments. Balance model: spec §3 and ADR 0002.
/// </summary>
/// <remarks>
/// These methods define the balance rules. Changing a loaded obligation and saving it is only safe
/// while the row is locked: a plain read → modify → SaveChanges loses concurrent updates
/// (docs/scenarios/lost-update.md). Production code goes through <c>IObligationBalances</c>
/// (ADR 0004): an atomic conditional UPDATE for reservations, an UPDLOCK for completions.
/// </remarks>
public sealed class Obligation
{
    private Obligation() { }

    public Obligation(
        int id,
        int partnerId,
        int customerId,
        string reference,
        Money principal,
        DateTimeOffset createdAt
    )
    {
        if (!principal.IsPositive)
        {
            throw new DomainException("invalid_amount", "Principal must be positive.");
        }

        Id = id;
        PartnerId = partnerId;
        CustomerId = customerId;
        Reference = reference;
        PrincipalAmount = principal;
        OutstandingAmount = principal;
        ReservedAmount = Money.Zero;
        Status = ObligationStatus.Active;
        CreatedAt = createdAt;
    }

    public int Id { get; private set; }

    public int PartnerId { get; private set; }

    public int CustomerId { get; private set; }

    /// <summary>Human-readable reference, e.g. a loan or invoice number.</summary>
    public string Reference { get; private set; } = null!;

    public Money PrincipalAmount { get; private set; }

    /// <summary>What the customer still owes; reduced only by a confirmed successful payment.</summary>
    public Money OutstandingAmount { get; private set; }

    /// <summary>Sum of payments in flight (created, no final result yet).</summary>
    public Money ReservedAmount { get; private set; }

    /// <summary>How much new payments may still cover: Outstanding − Reserved.</summary>
    public Money AvailableAmount => OutstandingAmount - ReservedAmount;

    public ObligationStatus Status { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>A new payment for <paramref name="amount"/> is created.</summary>
    public void Reserve(Money amount)
    {
        if (!amount.IsPositive)
        {
            throw new DomainException("invalid_amount", "Payment amount must be positive.");
        }

        if (Status != ObligationStatus.Active)
        {
            throw new DomainException("obligation_not_active", $"Obligation {Reference} is {Status}.");
        }

        if (amount > AvailableAmount)
        {
            throw new DomainException(
                "insufficient_available_amount",
                $"Payment of {amount} exceeds the available amount {AvailableAmount} of obligation {Reference}."
            );
        }

        ReservedAmount += amount;
    }

    /// <summary>A reserved payment succeeded: the debt is reduced and the reservation released.</summary>
    internal void SettleReserved(Money amount)
    {
        EnsureReserved(amount);
        ReservedAmount -= amount;
        OutstandingAmount -= amount;

        if (OutstandingAmount == Money.Zero && ReservedAmount == Money.Zero)
        {
            Status = ObligationStatus.PaidOff;
        }
    }

    /// <summary>
    /// A settled payment was refunded: the debt is back. The obligation is active again if it was paid off.
    /// Never above the principal: only money that was paid can come back.
    /// </summary>
    internal void Reinstate(Money amount)
    {
        if (!amount.IsPositive || OutstandingAmount + amount > PrincipalAmount)
        {
            throw new DomainException(
                "refund_exceeds_paid_amount",
                $"Cannot reinstate {amount}: obligation {Reference} has only {PrincipalAmount - OutstandingAmount} paid."
            );
        }

        OutstandingAmount += amount;
        if (Status == ObligationStatus.PaidOff)
        {
            Status = ObligationStatus.Active;
        }
    }

    /// <summary>A reserved payment was declined: only the reservation is released.</summary>
    internal void ReleaseReserved(Money amount)
    {
        EnsureReserved(amount);
        ReservedAmount -= amount;
    }

    private void EnsureReserved(Money amount)
    {
        if (amount > ReservedAmount)
        {
            throw new DomainException(
                "reservation_mismatch",
                $"Cannot release {amount}: only {ReservedAmount} is reserved on obligation {Reference}."
            );
        }
    }
}
