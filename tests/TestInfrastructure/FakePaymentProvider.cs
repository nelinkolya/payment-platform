using System.Collections.Concurrent;
using Payment.Application.Abstractions;
using Payment.Domain;

namespace Payment.TestInfrastructure;

/// <summary>
/// Stands in for MockPaymentProvider. Accepts every payment unless told otherwise;
/// webhooks are sent by the test itself, so the test controls their timing.
/// </summary>
public sealed class FakePaymentProvider : IPaymentProviderClient
{
    private Func<Guid, Money, ProviderSubmission> _behaviour = Accept;
    private HeldSubmission? _held;

    public ConcurrentQueue<(Guid PaymentId, Money Amount)> Submissions { get; } = new();

    /// <summary>What <see cref="LookupAsync"/> reports per payment; accepted submissions appear as Pending.</summary>
    public ConcurrentDictionary<Guid, ProviderCharge[]> Charges { get; } = new();

    public bool LookupUnavailable { get; set; }

    /// <summary>Records what the provider "knows" about a payment, as reconciliation will see it.</summary>
    public void SetCharge(Guid paymentId, ProviderChargeState state, string? declineReason = null) =>
        Charges[paymentId] = [
            new ProviderCharge(ProviderIdFor(paymentId), state, declineReason, DateTimeOffset.UtcNow),
        ];

    /// <summary>An anomaly: the provider holds several charges for one payment.</summary>
    public void SetCharges(Guid paymentId, params ProviderCharge[] charges) => Charges[paymentId] = charges;

    public Task<IReadOnlyList<ProviderCharge>> LookupAsync(Guid paymentId, CancellationToken cancellationToken) =>
        LookupUnavailable
            ? throw new ProviderUnavailableException("Simulated lookup failure.")
            : Task.FromResult<IReadOnlyList<ProviderCharge>>(
                Charges.TryGetValue(paymentId, out var charges) ? charges : []
            );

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
            var result = _behaviour(paymentId, amount);
            if (result is ProviderSubmission.Accepted)
            {
                Charges.TryAdd(
                    paymentId,
                    [
                        new ProviderCharge(
                            ProviderIdFor(paymentId),
                            ProviderChargeState.Pending,
                            null,
                            DateTimeOffset.UtcNow
                        ),
                    ]
                );
            }

            return result;
        }

        held.Arrived.TrySetResult(paymentId);
        return await held.Answer.Task;
    }

    /// <summary>A deterministic provider id in the real provider's format (a GUID, "D" format).</summary>
    public static string ProviderIdFor(Guid paymentId)
    {
        var bytes = paymentId.ToByteArray();
        Array.Reverse(bytes);
        return new Guid(bytes).ToString("D");
    }

    /// <summary>The provider's event id for a payment event: "{provider id:N}:{type}".</summary>
    public static string EventIdFor(Guid paymentId, string type) => $"{Guid.Parse(ProviderIdFor(paymentId)):N}:{type}";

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
