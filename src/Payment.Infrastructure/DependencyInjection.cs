using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using Payment.Application.Abstractions;
using Payment.Infrastructure.Persistence;
using Payment.Infrastructure.Provider;
using Polly;

namespace Payment.Infrastructure;

public static class DependencyInjection
{
    public const string PaymentsConnectionStringName = "Payments";
    public const string ProviderPipelineName = "provider";

    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString(PaymentsConnectionStringName)
            ?? throw new InvalidOperationException(
                $"Connection string '{PaymentsConnectionStringName}' is not configured."
            );

        // No EnableRetryOnFailure on purpose: the execution strategy re-runs whole operations,
        // which would hide concurrency failures (docs/scenarios/lost-update.md). Retries stay explicit.
        services.AddDbContext<PaymentsDbContext>(options => options.UseSqlServer(connectionString));
        services.AddScoped<IApplicationDbContext>(sp => sp.GetRequiredService<PaymentsDbContext>());
        services.AddScoped<IObligationBalances, ObligationBalances>();
        services.AddSingleton<IDatabaseErrors, SqlServerDatabaseErrors>();
        services.AddScoped<IOutboxStore, OutboxStore>();
        services.AddScoped<IPaymentStatistics, PaymentStatistics>();

        services.AddSingleton(TimeProvider.System);

        services.Configure<ProviderOptions>(configuration.GetSection(ProviderOptions.SectionName));
        services
            .AddHttpClient<IPaymentProviderClient, MockProviderClient>(
                (sp, http) =>
                {
                    http.BaseAddress = sp.GetRequiredService<IOptions<ProviderOptions>>().Value.BaseUrl;
                    http.Timeout = Timeout.InfiniteTimeSpan; // the resilience pipeline owns timeouts
                }
            )
            .AddResilienceHandler(ProviderPipelineName, ConfigureProviderPipeline);

        return services;
    }

    /// <summary>The Retry-After delay, clamped to <paramref name="maxDelay"/>; null means "use the backoff".</summary>
    private static TimeSpan? RetryAfter(HttpResponseMessage? response, TimeSpan maxDelay)
    {
        var header = response?.Headers.RetryAfter;
        var delay = header?.Delta ?? (header?.Date - DateTimeOffset.UtcNow);
        if (delay is null)
        {
            return null;
        }

        return delay < TimeSpan.Zero ? TimeSpan.Zero
            : delay > maxDelay ? maxDelay
            : delay;
    }

    /// <summary>
    /// Outermost to innermost: total timeout, retry, circuit breaker, per-attempt timeout (ADR 0005).
    /// </summary>
    /// <remarks>
    /// The default retry predicate covers network errors, attempt timeouts, 408, 429 and 5xx; Retry-After is
    /// honoured up to MaxDelay; business answers (other 4xx) are not retried. POST is retried on purpose: each attempt
    /// carries the same Idempotency-Key, so the provider cannot charge twice.
    /// </remarks>
    private static void ConfigureProviderPipeline(
        ResiliencePipelineBuilder<HttpResponseMessage> pipeline,
        ResilienceHandlerContext context
    )
    {
        var options = context.ServiceProvider.GetRequiredService<IOptions<ProviderOptions>>().Value.Resilience;
        pipeline
            .AddTimeout(options.TotalTimeout)
            .AddRetry(
                new HttpRetryStrategyOptions
                {
                    MaxRetryAttempts = options.MaxRetryAttempts,
                    BackoffType = DelayBackoffType.Exponential,
                    UseJitter = true,
                    Delay = options.BaseDelay,
                    MaxDelay = options.MaxDelay,
                    // Polly's MaxDelay does not cap a delay taken from Retry-After, so we read the header
                    // ourselves and clamp it: a provider asking for an hour must not hold the request for the
                    // whole total timeout.
                    ShouldRetryAfterHeader = false,
                    DelayGenerator = args => ValueTask.FromResult(RetryAfter(args.Outcome.Result, options.MaxDelay)),
                    OnRetry = args =>
                    {
                        // Every retried outcome is a "maybe": the provider may have acted on that attempt.
                        args.Context.Properties.Set(MockProviderClient.HadAmbiguousAttempt, true);
                        return default;
                    },
                }
            )
            .AddCircuitBreaker(
                new HttpCircuitBreakerStrategyOptions
                {
                    FailureRatio = options.FailureRatio,
                    MinimumThroughput = options.MinimumThroughput,
                    SamplingDuration = options.SamplingDuration,
                    BreakDuration = options.BreakDuration,
                }
            )
            .AddTimeout(options.AttemptTimeout);
    }
}
