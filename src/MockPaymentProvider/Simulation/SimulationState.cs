using Microsoft.Extensions.Options;
using MockPaymentProvider.Payments;

namespace MockPaymentProvider.Simulation;

public enum TimeoutMode
{
    /// <summary>Hang before doing anything: no payment exists, the response never comes.</summary>
    BeforeProcessing,

    /// <summary>Create (charge) the payment, then hang: the money moved but the response is lost.</summary>
    AfterCharge,
}

/// <summary>
/// Runtime-adjustable provider behaviour (<c>PUT /simulation/settings</c>). Deterministic counters
/// ("fail the next N requests") come first, so tests can script exact scenarios; the random rate is
/// for manual chaos from the dashboard.
/// </summary>
public sealed record SimulationSettings
{
    /// <summary>Extra delay before every <c>POST /payments</c> is handled.</summary>
    public int LatencyMs { get; init; }

    /// <summary>The next N payment requests answer <see cref="FailureStatusCode"/> without doing anything.</summary>
    public int FailNextRequests { get; init; }

    /// <summary>Probability (0..1) that any other payment request fails the same way.</summary>
    public double FailureRate { get; init; }

    /// <summary>400, 429, 500, 502 or 503.</summary>
    public int FailureStatusCode { get; init; } = StatusCodes.Status503ServiceUnavailable;

    /// <summary>Sent as <c>Retry-After</c> with 429 and 503 failures, if set.</summary>
    public int? RetryAfterSeconds { get; init; }

    /// <summary>The next N payment requests hang (see <see cref="TimeoutMode"/>).</summary>
    public int TimeoutNextRequests { get; init; }

    public TimeoutMode TimeoutMode { get; init; } = TimeoutMode.AfterCharge;

    /// <summary>How long a hanging request hangs before answering 504.</summary>
    public int HangMs { get; init; } = 10_000;

    /// <summary>Time between accepting a payment and deciding it (then the webhook).</summary>
    public int ProcessingDelayMs { get; init; } = 1_000;

    /// <summary>Amounts whose cents equal this value are declined with <c>insufficient_funds</c>.</summary>
    public int DeclineCents { get; init; } = 13;

    /// <summary>Every webhook event is delivered this many extra times (same event id).</summary>
    public int DuplicateWebhooks { get; init; }

    /// <summary>Deliver the final event before <c>payment.processing</c>, so the earlier event arrives late.</summary>
    public bool OutOfOrderWebhooks { get; init; }

    public static readonly int[] AllowedFailureStatusCodes = [400, 429, 500, 502, 503];

    public Dictionary<string, string[]> Validate()
    {
        var errors = new Dictionary<string, string[]>();
        if (LatencyMs is < 0 or > 60_000)
        {
            errors[nameof(LatencyMs)] = ["0..60000"];
        }

        if (FailNextRequests is < 0 or > 1_000)
        {
            errors[nameof(FailNextRequests)] = ["0..1000"];
        }

        if (FailureRate is < 0 or > 1 || double.IsNaN(FailureRate))
        {
            errors[nameof(FailureRate)] = ["0..1"];
        }

        if (!AllowedFailureStatusCodes.Contains(FailureStatusCode))
        {
            errors[nameof(FailureStatusCode)] = [string.Join(", ", AllowedFailureStatusCodes)];
        }

        if (RetryAfterSeconds is < 0 or > 3_600)
        {
            errors[nameof(RetryAfterSeconds)] = ["0..3600"];
        }

        if (TimeoutNextRequests is < 0 or > 1_000)
        {
            errors[nameof(TimeoutNextRequests)] = ["0..1000"];
        }

        if (HangMs is < 0 or > 120_000)
        {
            errors[nameof(HangMs)] = ["0..120000"];
        }

        if (ProcessingDelayMs is < 0 or > 600_000)
        {
            errors[nameof(ProcessingDelayMs)] = ["0..600000"];
        }

        if (DeclineCents is < 0 or > 99)
        {
            errors[nameof(DeclineCents)] = ["0..99"];
        }

        if (DuplicateWebhooks is < 0 or > 10)
        {
            errors[nameof(DuplicateWebhooks)] = ["0..10"];
        }

        return errors;
    }

    public bool ShouldDecline(decimal amount) => (int)(decimal.Truncate(amount * 100m) % 100m) == DeclineCents;
}

/// <summary>What happens to one incoming payment request before it is processed.</summary>
public sealed record RequestPlan(int LatencyMs, int? FailWithStatus, int? RetryAfterSeconds);

/// <summary>A hang for a request that is going to be processed (not a replay).</summary>
public sealed record TimeoutPlan(TimeoutMode Mode, int HangMs);

public sealed record SimulationStats(long PaymentRequests, long Failed, long TimedOut, long Replayed);

/// <summary>In-memory simulation settings and counters; one per provider process.</summary>
public sealed class SimulationState
{
    private readonly Lock _lock = new();
    private SimulationSettings _settings;
    private long _requests;
    private long _failed;
    private long _timedOut;
    private long _replayed;

    public SimulationState(IOptions<SimulationOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Defaults = new SimulationSettings
        {
            ProcessingDelayMs = (int)options.Value.ProcessingDelay.TotalMilliseconds,
            DeclineCents = options.Value.DeclineCents,
        };
        _settings = Defaults;
    }

    public SimulationSettings Defaults { get; }

    public SimulationSettings Settings
    {
        get
        {
            lock (_lock)
            {
                return _settings;
            }
        }
    }

    public SimulationStats Stats
    {
        get
        {
            lock (_lock)
            {
                return new SimulationStats(_requests, _failed, _timedOut, _replayed);
            }
        }
    }

    public void Update(SimulationSettings settings)
    {
        lock (_lock)
        {
            _settings = settings;
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _settings = Defaults;
            _requests = _failed = _timedOut = _replayed = 0;
        }
    }

    public void CountReplay() => Interlocked.Increment(ref _replayed);

    /// <summary>
    /// Decides whether the next payment request fails outright, consuming the "fail next N" counter.
    /// </summary>
    public RequestPlan NextRequest()
    {
        lock (_lock)
        {
            _requests++;
            var s = _settings;
            int? fail = null;

            if (s.FailNextRequests > 0)
            {
                _settings = s with { FailNextRequests = s.FailNextRequests - 1 };
                fail = s.FailureStatusCode;
            }
#pragma warning disable CA5394 // Not security-sensitive: random chaos for a simulator.
            else if (s.TimeoutNextRequests == 0 && s.FailureRate > 0 && Random.Shared.NextDouble() < s.FailureRate)
#pragma warning restore CA5394
            {
                fail = s.FailureStatusCode;
            }

            if (fail is not null)
            {
                _failed++;
            }

            var retryAfter = fail is 429 or 503 ? s.RetryAfterSeconds : null;
            return new RequestPlan(s.LatencyMs, fail, retryAfter);
        }
    }

    /// <summary>
    /// For a request that will really be processed (not a replay of an existing key): whether it hangs,
    /// consuming the "time out next N" counter. Replays never consume it.
    /// </summary>
    public TimeoutPlan? NextTimeout()
    {
        lock (_lock)
        {
            var s = _settings;
            if (s.TimeoutNextRequests == 0)
            {
                return null;
            }

            _settings = s with { TimeoutNextRequests = s.TimeoutNextRequests - 1 };
            _timedOut++;
            return new TimeoutPlan(s.TimeoutMode, s.HangMs);
        }
    }
}
