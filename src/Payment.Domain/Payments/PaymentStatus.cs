namespace Payment.Domain.Payments;

/// <summary>Payment lifecycle, spec §4. Reconciliation arrives in phase 4.</summary>
public enum PaymentStatus
{
    /// <summary>Created and its amount reserved on the obligation; the provider has not been called yet.</summary>
    Reserved,

    /// <summary>The provider accepted the payment; waiting for its webhook.</summary>
    Processing,

    /// <summary>The provider call failed without a definite answer. Not a failure: the money may have moved.</summary>
    Unknown,

    Succeeded,

    Failed,
}

public static class PaymentStatusExtensions
{
    public static bool IsFinal(this PaymentStatus status) => status is PaymentStatus.Succeeded or PaymentStatus.Failed;
}
