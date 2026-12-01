using Payment.Domain.Payments;

namespace Payment.Domain.Ledger;

/// <summary>What a ledger entry records (spec §3, "Ledger" column).</summary>
public enum LedgerEntryType
{
    /// <summary>A payment succeeded: the obligation's debt went down by the payment amount.</summary>
    PaymentSettled,
}

/// <summary>
/// An immutable record of one money movement on an obligation (ADR 0008). Created only by the domain, together
/// with the balance change it records; never updated or deleted (the database refuses both). A correction is a
/// new, compensating entry, never an edit.
/// </summary>
/// <remarks>
/// At most one entry of a type per payment (unique index): finalising a payment twice cannot write a second
/// entry even if every check above it failed.
/// </remarks>
public sealed class LedgerEntry
{
    private LedgerEntry() { }

    private LedgerEntry(CustomerPayment payment, LedgerEntryType type, DateTimeOffset createdAt)
    {
        PartnerId = payment.PartnerId;
        ObligationId = payment.ObligationId;
        PaymentId = payment.Id;
        Type = type;
        Amount = payment.Amount;
        Currency = payment.Currency;
        CreatedAt = createdAt;
    }

    public long Id { get; private set; }

    public int PartnerId { get; private set; }

    public int ObligationId { get; private set; }

    public Guid PaymentId { get; private set; }

    public LedgerEntryType Type { get; private set; }

    /// <summary>Always positive; the type says in which direction the debt moved.</summary>
    public Money Amount { get; private set; }

    public string Currency { get; private set; } = null!;

    public DateTimeOffset CreatedAt { get; private set; }

    internal static LedgerEntry Settlement(CustomerPayment payment, DateTimeOffset now) =>
        new(payment, LedgerEntryType.PaymentSettled, now);
}
