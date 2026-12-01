namespace Payment.Application.Reconciliation;

/// <summary>
/// When something was last reconciled and when to look again: inconclusive items back off instead of
/// occupying the head of every run (no starvation of the others). One table per subject (payment, refund),
/// each keyed by and cascading from its subject.
/// </summary>
public abstract class ReconciliationCheckBase
{
    public int Checks { get; private set; }

    public DateTimeOffset LastCheckedAt { get; private set; }

    public DateTimeOffset NextCheckAt { get; private set; }

    public string LastOutcome { get; private set; } = null!;

    /// <summary>
    /// Backoff grows only while the same inconclusive outcome repeats; a different outcome starts over. An
    /// unreachable provider is retried after the base delay every time, so the subject converges within a
    /// run or two once the provider answers again (ADR 0007).
    /// </summary>
    public void Record(ReconciliationOutcome outcome, DateTimeOffset now, TimeSpan baseDelay, TimeSpan maxDelay)
    {
        var name = outcome.ToString();
        Checks = name == LastOutcome ? Checks + 1 : 1;
        LastCheckedAt = now;
        LastOutcome = name;
        NextCheckAt = now + Backoff(outcome, Checks, baseDelay, maxDelay);
    }

    /// <summary>The delay before the next check.</summary>
    public static TimeSpan Backoff(ReconciliationOutcome outcome, int checks, TimeSpan baseDelay, TimeSpan maxDelay)
    {
        // In double: base × 2^n would overflow long for a large base delay.
        var growth = outcome == ReconciliationOutcome.ProviderUnavailable ? 1d : Math.Pow(2, Math.Min(checks - 1, 30));
        return TimeSpan.FromTicks((long)Math.Min(baseDelay.Ticks * growth, maxDelay.Ticks));
    }
}

public sealed class ReconciliationCheck : ReconciliationCheckBase
{
    private ReconciliationCheck() { }

    public ReconciliationCheck(Guid paymentId) => PaymentId = paymentId;

    public Guid PaymentId { get; private set; }
}

/// <summary>The same as <see cref="ReconciliationCheck"/>, for a refund (ADR 0009).</summary>
public sealed class RefundReconciliationCheck : ReconciliationCheckBase
{
    private RefundReconciliationCheck() { }

    public RefundReconciliationCheck(Guid refundId) => RefundId = refundId;

    public Guid RefundId { get; private set; }
}
