using System.Collections.Concurrent;
using Payment.Application.Abstractions;
using Payment.Domain;

namespace Payment.IntegrationTests.Infrastructure;

/// <summary>
/// Stands in for MockPaymentProvider. Accepts every payment unless told otherwise;
/// webhooks are sent by the test itself, so the test controls their timing.
/// </summary>
public sealed class FakePaymentProvider : IPaymentProviderClient
{
    private Func<Guid, Money, ProviderSubmission> _behaviour = Accept;
    private HeldSubmission? _held;

    public ConcurrentQueue<(Guid PaymentId, Money Amount)> Submissions { get; } = new();

    public void AcceptAll() => _behaviour = Accept;

    public void RejectAll(string reason) => _behaviour = (_, _) => new ProviderSubmission.Rejected(reason);

    public void BeUnavailable() => _behaviour = (_, _) => throw new ProviderUnavailableException("Simulated timeout.");

    /// <summary>
    /// The next submission does not return until the test releases it, so the test can do things
    /// (e.g. deliver a webhook) while the API is waiting on the provider. Deterministic: no delays.
    /// </summary>
    public HeldSubmission HoldNextSubmission() => _held = new HeldSubmission();

    public async Task<ProviderSubmission> SubmitAsync(Guid paymentId, Money amount, CancellationToken cancellationToken)
    {
        Submissions.Enqueue((paymentId, amount));

        var held = Interlocked.Exchange(ref _held, null);
        if (held is null)
        {
            return _behaviour(paymentId, amount);
        }

        held.Arrived.TrySetResult(paymentId);
        return await held.Answer.Task;
    }

    public static string ProviderIdFor(Guid paymentId) => $"prov-{paymentId:N}";

    private static ProviderSubmission Accept(Guid paymentId, Money amount) =>
        new ProviderSubmission.Accepted(ProviderIdFor(paymentId));

    public sealed class HeldSubmission
    {
        /// <summary>Completes with the payment id once the API has called the provider.</summary>
        public TaskCompletionSource<Guid> Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Set to let the provider call return.</summary>
        public TaskCompletionSource<ProviderSubmission> Answer { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
