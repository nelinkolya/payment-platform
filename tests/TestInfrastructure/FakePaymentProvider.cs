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

    /// <summary>
    /// The trace each call to the provider ran in (call, our payment or refund id, trace id): what a real
    /// provider would receive as the traceparent header of that request (ADR 0010).
    /// </summary>
    public ConcurrentQueue<(string Call, Guid Id, string? TraceId)> Traces { get; } = new();

    private void Trace(string call, Guid id) =>
        Traces.Enqueue((call, id, System.Diagnostics.Activity.Current?.TraceId.ToHexString()));

    /// <summary>Every refund submission received (refund id, provider payment id, amount).</summary>
    public ConcurrentQueue<(Guid RefundId, string ProviderPaymentId, Money Amount)> RefundSubmissions { get; } = new();

    /// <summary>What the provider "knows" about our refunds, as refund reconciliation will see it.</summary>
    public ConcurrentDictionary<Guid, ProviderCharge[]> Refunds { get; } = new();

    /// <summary>How the next refund submissions are answered (default: accepted).</summary>
    public Func<Guid, ProviderSubmission> RefundBehaviour { get; set; } =
        refundId => new ProviderSubmission.Accepted(ProviderRefundIdFor(refundId));

    public Task<ProviderSubmission> RefundAsync(
        Guid refundId,
        string providerPaymentId,
        Money amount,
        CancellationToken cancellationToken
    )
    {
        RefundSubmissions.Enqueue((refundId, providerPaymentId, amount));
        Trace("refund", refundId);
        var result = RefundBehaviour(refundId);
        if (result is ProviderSubmission.Accepted accepted)
        {
            Refunds.TryAdd(
                refundId,
                [
                    new ProviderCharge(
                        accepted.ProviderPaymentId,
                        ProviderChargeState.Pending,
                        null,
                        DateTimeOffset.UtcNow
                    ),
                ]
            );
        }

        return Task.FromResult(result);
    }

    public Task<IReadOnlyList<ProviderCharge>> LookupRefundsAsync(Guid refundId, CancellationToken cancellationToken)
    {
        Trace("lookup-refund", refundId);
        return LookupUnavailable
            ? throw new ProviderUnavailableException("Simulated lookup failure.")
            : Task.FromResult<IReadOnlyList<ProviderCharge>>(Refunds.TryGetValue(refundId, out var r) ? r : []);
    }

    /// <summary>Every mandate registration received (our mandate id, account digits).</summary>
    public ConcurrentQueue<(Guid MandateId, string AccountLast4)> MandateRegistrations { get; } = new();

    /// <summary>Every revocation received (the provider's mandate id).</summary>
    public ConcurrentQueue<string> MandateRevocations { get; } = new();

    /// <summary>How mandate registrations are answered (default: accepted, provider id derived from ours).</summary>
    public Func<Guid, ProviderSubmission> MandateBehaviour { get; set; } =
        mandateId => new ProviderSubmission.Accepted(ProviderMandateIdFor(mandateId));

    /// <summary>What a mandate lookup finds per mandate (provider ids); empty by default.</summary>
    public ConcurrentDictionary<Guid, string[]> MandateRecords { get; } = new();

    public Task<IReadOnlyList<string>> LookupMandatesAsync(Guid mandateId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>(MandateRecords.TryGetValue(mandateId, out var ids) ? ids : []);

    /// <summary>When set, revocations answer "no such mandate" (404 at the provider).</summary>
    public bool RevocationNotFound { get; set; }

    /// <summary>When set, revocations get no answer (provider down).</summary>
    public bool RevocationUnavailable { get; set; }

    public Task<ProviderSubmission> RegisterMandateAsync(
        Guid mandateId,
        string accountLast4,
        CancellationToken cancellationToken
    )
    {
        MandateRegistrations.Enqueue((mandateId, accountLast4));
        Trace("register-mandate", mandateId);
        return Task.FromResult(MandateBehaviour(mandateId));
    }

    public Task<ProviderSubmission> RevokeMandateAsync(string providerMandateId, CancellationToken cancellationToken)
    {
        if (RevocationUnavailable)
        {
            throw new ProviderUnavailableException("Simulated timeout.");
        }

        MandateRevocations.Enqueue(providerMandateId);
        return Task.FromResult<ProviderSubmission>(
            RevocationNotFound
                ? new ProviderSubmission.Rejected("mandate_not_found")
                : new ProviderSubmission.Accepted(providerMandateId)
        );
    }

    public static string ProviderMandateIdFor(Guid mandateId) => ProviderIdFor(mandateId);

    /// <summary>A deterministic provider refund id (a GUID, "D" format, like the real provider's).</summary>
    public static string ProviderRefundIdFor(Guid refundId) => ProviderIdFor(refundId);

    /// <summary>The provider's refund event id: "{provider refund id:N}:refund.succeeded".</summary>
    public static string RefundEventIdFor(Guid refundId) =>
        $"{Guid.Parse(ProviderRefundIdFor(refundId)):N}:refund.succeeded";

    /// <summary>Records what the provider "knows" about a payment, as reconciliation will see it.</summary>
    public void SetCharge(Guid paymentId, ProviderChargeState state, string? declineReason = null) =>
        Charges[paymentId] = [
            new ProviderCharge(ProviderIdFor(paymentId), state, declineReason, DateTimeOffset.UtcNow),
        ];

    /// <summary>An anomaly: the provider holds several charges for one payment.</summary>
    public void SetCharges(Guid paymentId, params ProviderCharge[] charges) => Charges[paymentId] = charges;

    public Task<IReadOnlyList<ProviderCharge>> LookupAsync(Guid paymentId, CancellationToken cancellationToken)
    {
        Trace("lookup", paymentId);
        return LookupUnavailable
            ? throw new ProviderUnavailableException("Simulated lookup failure.")
            : Task.FromResult<IReadOnlyList<ProviderCharge>>(
                Charges.TryGetValue(paymentId, out var charges) ? charges : []
            );
    }

    public void AcceptAll() => _behaviour = Accept;

    public void RejectAll(string reason) => _behaviour = (_, _) => new ProviderSubmission.Rejected(reason);

    public void BeUnavailable() => _behaviour = (_, _) => throw new ProviderUnavailableException("Simulated timeout.");

    /// <summary>
    /// The next submission does not return until the test releases it, so the test can do things
    /// (e.g. deliver a webhook) while the API is waiting on the provider. Deterministic: no delays.
    /// </summary>
    public HeldSubmission HoldNextSubmission() => _held = new HeldSubmission();

    /// <summary>How each submission travelled (mandate, faster route), by our payment id.</summary>
    public ConcurrentDictionary<Guid, PaymentRouting> Routings { get; } = new();

    public async Task<ProviderSubmission> SubmitAsync(
        Guid paymentId,
        Money amount,
        PaymentRouting routing,
        CancellationToken cancellationToken
    )
    {
        Routings[paymentId] = routing;
        Submissions.Enqueue((paymentId, amount));
        Trace("submit", paymentId);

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
