namespace Payment.Domain.Payments;

/// <summary>Payment lifecycle, spec §4.</summary>
public enum PaymentStatus
{
    /// <summary>Created and its amount reserved; queued for submission to the provider (outbox).</summary>
    Reserved,

    /// <summary>The provider accepted the payment; waiting for its outcome.</summary>
    Processing,

    /// <summary>A submission attempt ended without a definite answer. Not a failure: the money may have moved.</summary>
    Unknown,

    Succeeded,

    Failed,
}

public static class PaymentStatusExtensions
{
    public static bool IsFinal(this PaymentStatus status) => status is PaymentStatus.Succeeded or PaymentStatus.Failed;

    /// <summary>
    /// The allowed transitions (spec §4). Anything else — a late "processing" after the outcome, a second
    /// outcome, a move back from Processing to Unknown — is refused, which is what makes duplicate and
    /// out-of-order provider events harmless.
    /// </summary>
    public static bool CanMoveTo(this PaymentStatus from, PaymentStatus to) =>
        (from, to) switch
        {
            (PaymentStatus.Reserved, PaymentStatus.Processing or PaymentStatus.Unknown) => true,
            (PaymentStatus.Reserved or PaymentStatus.Processing or PaymentStatus.Unknown, PaymentStatus.Succeeded) =>
                true,
            (PaymentStatus.Reserved or PaymentStatus.Processing or PaymentStatus.Unknown, PaymentStatus.Failed) => true,
            (PaymentStatus.Unknown, PaymentStatus.Processing) => true,
            _ => false,
        };

    /// <summary>The statuses from which <paramref name="to"/> may be reached.</summary>
    public static PaymentStatus[] AllowedSources(this PaymentStatus to) =>
        Enum.GetValues<PaymentStatus>().Where(from => from.CanMoveTo(to)).ToArray();
}
