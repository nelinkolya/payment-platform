namespace MockPaymentProvider.Payments;

/// <summary>
/// Startup configuration of the mock provider. Processing delay and decline cents are the defaults of the
/// runtime-adjustable <see cref="Simulation.SimulationSettings"/> (PUT /simulation/settings).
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
}
