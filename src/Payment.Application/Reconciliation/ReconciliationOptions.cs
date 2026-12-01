namespace Payment.Application.Reconciliation;

public sealed class ReconciliationOptions
{
    public const string SectionName = "Reconciliation";

    /// <summary>Cron schedule of the reconciliation job (default: every minute).</summary>
    public string Schedule { get; set; } = "* * * * *";

    /// <summary>
    /// One run stops starting new checks after this long. A check already started can still take up to the
    /// provider pipeline's total timeout (20 s), so budget + that timeout stays inside the one-minute schedule.
    /// </summary>
    public TimeSpan RunBudget { get; set; } = TimeSpan.FromSeconds(35);

    /// <summary>An Unknown payment is checked once it has been Unknown this long (outbox retries come first).</summary>
    public TimeSpan UnknownAfter { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>A Processing payment with no outcome after this long probably lost its webhook.</summary>
    public TimeSpan ProcessingStaleAfter { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>A Reserved payment still not submitted after this long is checked too.</summary>
    public TimeSpan ReservedStaleAfter { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// "The provider has never heard of it" turns into Failed only after the last submission attempt ended at
    /// least this long ago and no submission is pending: a very late request must not land after we released
    /// the reservation.
    /// </summary>
    public TimeSpan NotFoundFailAfter { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>After an inconclusive check, the payment is checked again after this delay, doubling each time.</summary>
    public TimeSpan RecheckDelay { get; set; } = TimeSpan.FromMinutes(1);

    public TimeSpan MaxRecheckDelay { get; set; } = TimeSpan.FromHours(1);

    public int BatchSize { get; set; } = 50;
}

public enum ReconciliationOutcome
{
    /// <summary>The provider's state was applied (as a provider event).</summary>
    Applied,

    /// <summary>The provider had no record and nothing is pending: Failed, reservation released.</summary>
    FailedNotFound,

    /// <summary>Nothing to change yet (pending at the provider, submission still in progress, too recent).</summary>
    Unchanged,

    /// <summary>The provider's records are ambiguous (several charges): nothing changed, needs a human.</summary>
    NeedsAttention,

    /// <summary>The provider could not be asked; try again after the base delay (no growing backoff).</summary>
    ProviderUnavailable,

    /// <summary>The check itself failed unexpectedly (logged by the job); backs off like an inconclusive check.</summary>
    Error,
}
