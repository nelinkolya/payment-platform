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
    Task<ProviderSubmission> SubmitAsync(Guid paymentId, Money amount, CancellationToken cancellationToken);
}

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
