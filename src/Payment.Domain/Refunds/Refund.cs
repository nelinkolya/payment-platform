using Payment.Domain.Ledger;
using Payment.Domain.Obligations;
using Payment.Domain.Payments;

namespace Payment.Domain.Refunds;

/// <summary>Refund lifecycle: the same shape as a payment's (spec §4), with Requested in place of Reserved.</summary>
public enum RefundStatus
{
    /// <summary>Created; queued for submission to the provider (outbox).</summary>
    Requested,

    /// <summary>The provider accepted the refund; waiting for its outcome.</summary>
    Processing,

    /// <summary>A submission attempt ended without a definite answer: the money may already be on its way back.</summary>
    Unknown,

    Succeeded,

    Failed,
}

public static class RefundStatusExtensions
{
    public static bool IsFinal(this RefundStatus status) => status is RefundStatus.Succeeded or RefundStatus.Failed;

    /// <summary>The allowed transitions; anything else (a second outcome, back to Unknown) is refused.</summary>
    public static bool CanMoveTo(this RefundStatus from, RefundStatus to) =>
        (from, to) switch
        {
            (RefundStatus.Requested, RefundStatus.Processing or RefundStatus.Unknown) => true,
            (RefundStatus.Requested or RefundStatus.Processing or RefundStatus.Unknown, RefundStatus.Succeeded) => true,
            (RefundStatus.Requested or RefundStatus.Processing or RefundStatus.Unknown, RefundStatus.Failed) => true,
            (RefundStatus.Unknown, RefundStatus.Processing) => true,
            _ => false,
        };

    public static RefundStatus[] AllowedSources(this RefundStatus to) =>
        Enum.GetValues<RefundStatus>().Where(from => from.CanMoveTo(to)).ToArray();
}

/// <summary>What completing a refund did.</summary>
/// <param name="Changed">False if the refund was already final: nothing changed.</param>
/// <param name="LedgerEntry">The compensating entry, saved together with the balance change.</param>
public readonly record struct RefundCompletionResult(bool Changed, LedgerEntry? LedgerEntry);

/// <summary>
/// Giving the money of a succeeded payment back to the customer (spec §3, ADR 0009). Full refunds only, at
/// most one active refund per payment. A succeeded refund puts the amount back on the debt and records a
/// compensating ledger entry: the original settlement is never edited.
/// </summary>
public sealed class Refund
{
    public const int MaxFailureReasonLength = 200;

    private Refund() { }

    private Refund(CustomerPayment payment, int operatorId, DateTimeOffset now)
    {
        Id = Guid.CreateVersion7(now);
        PartnerId = payment.PartnerId;
        ObligationId = payment.ObligationId;
        PaymentId = payment.Id;
        CreatedByOperatorId = operatorId;
        Amount = payment.Amount;
        Currency = payment.Currency;
        Status = RefundStatus.Requested;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public Guid Id { get; private set; }

    public int PartnerId { get; private set; }

    public int ObligationId { get; private set; }

    public Guid PaymentId { get; private set; }

    public int CreatedByOperatorId { get; private set; }

    public Money Amount { get; private set; }

    public string Currency { get; private set; } = null!;

    public RefundStatus Status { get; private set; }

    public string? ProviderRefundId { get; private set; }

    public string? FailureReason { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>A full refund of <paramref name="payment"/>; only a succeeded payment can be refunded.</summary>
    public static Refund Request(CustomerPayment payment, int operatorId, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(payment);
        return payment.Status == PaymentStatus.Succeeded
            ? new Refund(payment, operatorId, now)
            : throw new DomainException(
                "payment_not_refundable",
                $"Payment {payment.Id} is {payment.Status}; only a succeeded payment can be refunded."
            );
    }

    /// <summary>
    /// Applies the provider's final result. A success reinstates the debt and returns the compensating ledger
    /// entry; a failure changes no money. Nothing changes if the refund is already final.
    /// </summary>
    public RefundCompletionResult Complete(
        Obligation obligation,
        bool succeeded,
        string? providerRefundId,
        string? failureReason,
        DateTimeOffset now
    )
    {
        ArgumentNullException.ThrowIfNull(obligation);
        if (obligation.Id != ObligationId)
        {
            throw new ArgumentException("The obligation does not belong to this refund.", nameof(obligation));
        }

        if (!Status.CanMoveTo(succeeded ? RefundStatus.Succeeded : RefundStatus.Failed))
        {
            return new RefundCompletionResult(false, null);
        }

        LedgerEntry? entry = null;
        if (succeeded)
        {
            obligation.Reinstate(Amount);
            Status = RefundStatus.Succeeded;
            entry = LedgerEntry.Compensation(this, now);
        }
        else
        {
            Status = RefundStatus.Failed;
            FailureReason = failureReason is { Length: > MaxFailureReasonLength }
                ? failureReason[..MaxFailureReasonLength]
                : failureReason;
        }

        ProviderRefundId ??= providerRefundId;
        UpdatedAt = now;
        return new RefundCompletionResult(true, entry);
    }
}
