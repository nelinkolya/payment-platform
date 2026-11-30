namespace MockPaymentProvider.Payments;

/// <summary>
/// How the mock provider behaves. Phase 1 has fixed rules; runtime-adjustable simulations
/// (latency, 429/5xx, timeouts, duplicate webhooks) arrive in phase 4.
/// </summary>
public sealed class SimulationOptions
{
    public const string SectionName = "Simulation";

    /// <summary>Time between accepting a payment and sending its webhook.</summary>
    public TimeSpan ProcessingDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Where webhooks are delivered (the Payment API).</summary>
    public Uri WebhookUrl { get; set; } = new("http://localhost:5080/api/webhooks/provider");

    /// <summary>Amounts whose cents equal this value are declined with <c>insufficient_funds</c>.</summary>
    public int DeclineCents { get; set; } = 13;

    public bool ShouldDecline(decimal amount) => (int)(decimal.Truncate(amount * 100m) % 100m) == DeclineCents;
}
