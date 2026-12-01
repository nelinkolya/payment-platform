using System.Diagnostics;

namespace Payment.Application.Common;

/// <summary>
/// Traces of work that runs outside the request that caused it (ADR 0010). The correlation id is the W3C trace
/// id: the request that creates a payment or a refund stores its <c>traceparent</c> with the outbox message, and
/// whatever later works on that message (the dispatcher, the provider call, reconciliation in Hangfire)
/// continues the same trace. The provider continues it too and sends it back on its webhook.
/// </summary>
public static class PaymentTelemetry
{
    public const string SourceName = "Payment.Application";

    public static readonly ActivitySource Source = new(SourceName);

    /// <summary>
    /// Starts <paramref name="name"/> as a child of the stored <paramref name="traceParent"/> (the original
    /// request), or of the current activity if none was stored. The current activity, if it is a different trace
    /// (a Hangfire run, a worker sweep), is kept as a link: the work belongs to the payment's story and to the run.
    /// Returns null when nobody listens.
    /// </summary>
    public static Activity? StartContinuation(string name, string? traceParent)
    {
        var current = Activity.Current;
        if (!ActivityContext.TryParse(traceParent, null, isRemote: true, out var parent))
        {
            return Source.StartActivity(name, ActivityKind.Internal);
        }

        ActivityLink[]? links =
            current is not null && current.TraceId != parent.TraceId ? [new(current.Context)] : null;
        return Source.StartActivity(name, ActivityKind.Internal, parent, links: links);
    }
}
