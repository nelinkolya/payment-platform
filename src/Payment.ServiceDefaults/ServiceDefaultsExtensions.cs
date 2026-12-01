using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Payment.ServiceDefaults;

/// <summary>
/// Cross-cutting setup shared by every service: OpenTelemetry, health checks, ProblemDetails.
/// </summary>
public static class ServiceDefaultsExtensions
{
    /// <summary>Health checks with this tag run only on the readiness endpoint.</summary>
    public const string ReadyTag = "ready";

    /// <summary>Our own activity sources (ADR 0010): work continued outside the request that caused it.</summary>
    public static readonly string[] ActivitySources = ["Payment.Application", "MockPaymentProvider.Processing"];

    public static TBuilder AddServiceDefaults<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        builder.Services.AddProblemDetails();
        builder.Services.AddHealthChecks();
        builder.AddOpenTelemetry();
        return builder;
    }

    public static WebApplication MapDefaultEndpoints(this WebApplication app)
    {
        // Liveness: the process is up. No dependencies are checked.
        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });

        // Readiness: the service can do useful work (database reachable, etc.).
        app.MapHealthChecks(
            "/health/ready",
            new HealthCheckOptions { Predicate = check => check.Tags.Contains(ReadyTag) }
        );

        return app;
    }

    private static void AddOpenTelemetry<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
        });

        builder
            .Services.AddOpenTelemetry()
            .WithMetrics(metrics => metrics.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation())
            .WithTracing(tracing =>
                tracing
                    .AddSource(builder.Environment.ApplicationName)
                    .AddSource(ActivitySources)
                    .AddAspNetCoreInstrumentation(options =>
                        // Health probes are noise in traces.
                        options.Filter = context => !context.Request.Path.StartsWithSegments("/health")
                    )
                    .AddHttpClientInstrumentation()
            );

        // Export only when an OTLP endpoint is configured (e.g. the Aspire Dashboard from docker-compose).
        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            builder.Services.AddOpenTelemetry().UseOtlpExporter();
        }
    }
}
