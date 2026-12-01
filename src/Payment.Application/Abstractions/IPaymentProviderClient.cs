using Payment.Domain;

namespace Payment.Application.Abstractions;

/// <summary>The external payment provider (MockPaymentProvider).</summary>
public interface IPaymentProviderClient
{
    /// <summary>
    /// Submits a payment. Returns the provider's definite answer; throws
    /// <see cref="ProviderUnavailableException"/> when there is none (timeout, 5xx, network error),
    /// because then the provider may or may not have taken the money.
    /// </summary>
    Task<ProviderSubmission> SubmitAsync(Guid paymentId, Money amount, CancellationToken cancellationToken) =>
        SubmitAsync(paymentId, amount, PaymentRouting.Standard, cancellationToken);

    /// <summary>
    /// The same, with how the payment travels: under a mandate (a scheduled debit, which the provider refuses
    /// if the mandate was revoked) and/or on the faster route.
    /// </summary>
    Task<ProviderSubmission> SubmitAsync(
        Guid paymentId,
        Money amount,
        PaymentRouting routing,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// What the provider knows about our payment (by merchant reference = payment id): its charges, oldest
    /// first; empty if it never received it. Throws <see cref="ProviderUnavailableException"/> on no answer.
    /// </summary>
    Task<IReadOnlyList<ProviderCharge>> LookupAsync(Guid paymentId, CancellationToken cancellationToken);

    /// <summary>
    /// Asks for a full refund of the provider's payment <paramref name="providerPaymentId"/>, under
    /// Idempotency-Key = <paramref name="refundId"/>. Accepted carries the provider's refund id. Same rules as
    /// <see cref="SubmitAsync"/>: no definite answer throws <see cref="ProviderUnavailableException"/>.
    /// </summary>
    Task<ProviderSubmission> RefundAsync(
        Guid refundId,
        string providerPaymentId,
        Money amount,
        CancellationToken cancellationToken
    );

    /// <summary>The provider's refunds for our refund id (merchant reference), oldest first; empty if none.</summary>
    Task<IReadOnlyList<ProviderCharge>> LookupRefundsAsync(Guid refundId, CancellationToken cancellationToken);

    /// <summary>
    /// Registers a direct-debit mandate under Idempotency-Key = <paramref name="mandateId"/> (ADR 0015).
    /// Accepted carries the provider's mandate id; Rejected is a definite refusal (e.g. the account was
    /// rejected); no definite answer throws <see cref="ProviderUnavailableException"/>.
    /// </summary>
    Task<ProviderSubmission> RegisterMandateAsync(
        Guid mandateId,
        string accountLast4,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Revokes the provider's mandate. Idempotent at the provider. Accepted: revoked (now or before);
    /// Rejected: the provider has no such mandate (nothing to revoke); no answer throws
    /// <see cref="ProviderUnavailableException"/>.
    /// </summary>
    Task<ProviderSubmission> RevokeMandateAsync(string providerMandateId, CancellationToken cancellationToken);

    /// <summary>
    /// The provider's mandates for our mandate id (merchant reference): their provider ids, oldest first; empty
    /// if it never registered one. Throws <see cref="ProviderUnavailableException"/> on no answer.
    /// </summary>
    Task<IReadOnlyList<string>> LookupMandatesAsync(Guid mandateId, CancellationToken cancellationToken);
}

/// <param name="ProviderMandateId">For a scheduled debit: the provider's id of the mandate behind it.</param>
/// <param name="Faster">The provider's faster route (phase 6c, simulated).</param>
public sealed record PaymentRouting(string? ProviderMandateId, bool Faster)
{
    public static readonly PaymentRouting Standard = new(null, false);
}

public enum ProviderChargeState
{
    Pending,
    Succeeded,
    Declined,
}

/// <summary>A payment (or a refund) as the provider records it; the id is the provider's own.</summary>
public sealed record ProviderCharge(
    string ProviderPaymentId,
    ProviderChargeState State,
    string? DeclineReason,
    DateTimeOffset CreatedAt
);

/// <summary>The provider's definite answer to a submission.</summary>
public abstract record ProviderSubmission
{
    /// <summary>Accepted for processing; the final result arrives by webhook.</summary>
    public sealed record Accepted(string ProviderPaymentId) : ProviderSubmission;

    /// <summary>Rejected outright (4xx); no money moved.</summary>
    public sealed record Rejected(string Reason) : ProviderSubmission;
}

public sealed class ProviderUnavailableException : Exception
{
    public ProviderUnavailableException() { }

    public ProviderUnavailableException(string message)
        : base(message) { }

    public ProviderUnavailableException(string message, Exception innerException)
        : base(message, innerException) { }
}
