using Payment.Domain.Ledger;

namespace Payment.Domain.Payments;

/// <summary>What completing a payment did.</summary>
/// <param name="Changed">False if the payment was already final: nothing changed.</param>
/// <param name="LedgerEntry">The money movement to record, saved together with the balance change.</param>
public readonly record struct PaymentCompletionResult(bool Changed, LedgerEntry? LedgerEntry);

/// <summary>An intent to repay part or all of an obligation (spec §4).</summary>
/// <remarks>
/// Not called <c>Payment</c>: that name is the root namespace of the solution and would make
/// every <c>Payment.*</c> reference ambiguous.
/// </remarks>
public sealed class CustomerPayment
{
    public const int MaxFailureReasonLength = 200;

    private CustomerPayment() { }

    private CustomerPayment(
        Guid id,
        int partnerId,
        int obligationId,
        int createdByOperatorId,
        Money amount,
        DateTimeOffset createdAt
    )
    {
        Id = id;
        PartnerId = partnerId;
        ObligationId = obligationId;
        CreatedByOperatorId = createdByOperatorId;
        Amount = amount;
        Currency = Money.Currency;
        Status = PaymentStatus.Reserved;
        CreatedAt = createdAt;
        UpdatedAt = createdAt;
    }

    public Guid Id { get; private set; }

    public int PartnerId { get; private set; }

    public int ObligationId { get; private set; }

    public int CreatedByOperatorId { get; private set; }

    public Money Amount { get; private set; }

    public string Currency { get; private set; } = null!;

    public PaymentStatus Status { get; private set; }

    /// <summary>The provider's identifier, known once the provider has accepted the payment.</summary>
    public string? ProviderPaymentId { get; private set; }

    public string? FailureReason { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Set for a scheduled debit (phase 6c): the instalment it collects.</summary>
    public Guid? InstalmentId { get; private set; }

    /// <summary>Set for a scheduled debit: the mandate that authorises it.</summary>
    public Guid? MandateId { get; private set; }

    /// <summary>Sent on the provider's faster route (decided without the processing delay).</summary>
    public bool Faster { get; private set; }

    /// <summary>
    /// A scheduled debit of <paramref name="instalmentId"/> under <paramref name="mandateId"/>, whose amount the
    /// caller has already reserved on the obligation (ADR 0004, ADR 0016). Saved in the same transaction.
    /// </summary>
    public static CustomerPayment CreateScheduled(
        int partnerId,
        int obligationId,
        int systemOperatorId,
        Money amount,
        Guid instalmentId,
        Guid mandateId,
        DateTimeOffset now
    )
    {
        var payment = CreateReserved(partnerId, obligationId, systemOperatorId, amount, now);
        payment.InstalmentId = instalmentId;
        payment.MandateId = mandateId;
        return payment;
    }

    /// <summary>
    /// Creates a payment and reserves its amount on the obligation. Both must be saved together.
    /// </summary>
    public static CustomerPayment Create(
        Obligations.Obligation obligation,
        int operatorId,
        Money amount,
        DateTimeOffset now
    )
    {
        ArgumentNullException.ThrowIfNull(obligation);
        obligation.Reserve(amount);
        return new CustomerPayment(
            Guid.CreateVersion7(now),
            obligation.PartnerId,
            obligation.Id,
            operatorId,
            amount,
            now
        );
    }

    /// <summary>
    /// Creates a payment whose amount the caller has already reserved on the obligation atomically in the
    /// database (ADR 0004). Must be saved in the same transaction as that reservation.
    /// </summary>
    public static CustomerPayment CreateReserved(
        int partnerId,
        int obligationId,
        int operatorId,
        Money amount,
        DateTimeOffset now,
        bool faster = false
    ) =>
        amount.IsPositive
            ? new CustomerPayment(Guid.CreateVersion7(now), partnerId, obligationId, operatorId, amount, now)
            {
                Faster = faster,
            }
            : throw new DomainException("invalid_amount", "Payment amount must be positive.");

    /// <summary>
    /// Applies the provider's final result. Nothing changes if the payment is already final (a duplicate or
    /// late webhook). A success also returns its ledger entry, which must be saved with the balance change.
    /// </summary>
    /// <remarks>
    /// Accepted from any non-final state: a fast webhook can arrive before the Processing status
    /// is saved, and Unknown payments are completed by a late webhook. Ordering is explored in phase 4.
    /// </remarks>
    public PaymentCompletionResult Complete(
        Obligations.Obligation obligation,
        bool succeeded,
        string? providerPaymentId,
        string? failureReason,
        DateTimeOffset now
    )
    {
        ArgumentNullException.ThrowIfNull(obligation);
        if (obligation.Id != ObligationId)
        {
            throw new ArgumentException("The obligation does not belong to this payment.", nameof(obligation));
        }

        if (!Status.CanMoveTo(succeeded ? PaymentStatus.Succeeded : PaymentStatus.Failed))
        {
            return new PaymentCompletionResult(false, null);
        }

        LedgerEntry? entry = null;
        if (succeeded)
        {
            obligation.SettleReserved(Amount);
            Status = PaymentStatus.Succeeded;
            entry = LedgerEntry.Settlement(this, now);
        }
        else
        {
            obligation.ReleaseReserved(Amount);
            Status = PaymentStatus.Failed;
            FailureReason = failureReason is { Length: > MaxFailureReasonLength }
                ? failureReason[..MaxFailureReasonLength]
                : failureReason;
        }

        ProviderPaymentId ??= providerPaymentId;
        UpdatedAt = now;
        return new PaymentCompletionResult(true, entry);
    }
}
