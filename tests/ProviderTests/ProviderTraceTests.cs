using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MockPaymentProvider.Simulation;
using Payment.Application.Abstractions;
using Payment.Domain;
using Payment.TestInfrastructure;

namespace Payment.ProviderTests;

/// <summary>
/// Correlation across the service boundary (ADR 0010), on real sockets: our provider call carries the trace,
/// the provider keeps it, and the webhook it sends later (from a background worker, long after the request)
/// carries the same trace back to us.
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class ProviderTraceTests(SqlServerFixture sqlServer) : IAsyncLifetime
{
    private readonly TaskCompletionSource<string?> _webhookTraceParent = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private WebApplication _receiver = null!;
    private ProviderHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        // A stand-in for the Payment API's webhook endpoint that records the traceparent it receives.
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        _receiver = builder.Build();
        _receiver.MapPost("/webhook", (HttpRequest request) =>
        {
            _webhookTraceParent.TrySetResult(request.Headers["traceparent"].FirstOrDefault());
            return Results.NoContent();
        });
        await _receiver.StartAsync(Ct);
        var address = _receiver
            .Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.First();

        _host = new ProviderHost(
            sqlServer.GetConnectionString(nameof(ProviderTraceTests)),
            new Uri(address + "/webhook")
        );
        await _host.SimulateAsync(new SimulationSettings { ProcessingDelayMs = 0 });
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.DisposeAsync();
        }

        if (_receiver is not null)
        {
            await _receiver.DisposeAsync();
        }
    }

    [Fact]
    public async Task The_webhook_comes_back_in_the_trace_of_the_submission()
    {
        var client = _host.CreatePaymentApiClient();
        using var source = new ActivitySource("ProviderTraceTests");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == source.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);

        ActivityTraceId traceId;
        using (var submission = source.StartActivity("submit")!)
        {
            traceId = submission.TraceId;
            Assert.IsType<ProviderSubmission.Accepted>(
                await client.SubmitAsync(Guid.NewGuid(), Money.FromDecimal(12m), PaymentRouting.Standard, Ct)
            );
        }

        var traceParent = await _webhookTraceParent.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.True(ActivityContext.TryParse(traceParent, null, out var received), $"traceparent: {traceParent}");
        Assert.Equal(traceId, received.TraceId);
    }
}
