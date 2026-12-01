using System.Diagnostics;
using System.Net.Http.Json;
using MockPaymentProvider.Payments;
using MockPaymentProvider.Simulation;
using Payment.Application.Abstractions;
using Payment.Domain;
using Payment.TestInfrastructure;

namespace Payment.ProviderTests;

/// <summary>
/// The Payment API's provider client (retry, timeouts, circuit breaker) against the real mock provider
/// with simulated failures. The question each test answers: how many charges, and what does the API learn?
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class ResilientClientTests(SqlServerFixture sqlServer) : IAsyncLifetime
{
    private static readonly Money Amount = Money.FromDecimal(42.50m);
    private ProviderHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        _host = new ProviderHost(sqlServer.GetConnectionString(nameof(ResilientClientTests)));
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.DisposeAsync();
        }
    }

    [Fact]
    public async Task Transient_5xx_answers_are_retried_until_the_provider_accepts()
    {
        await _host.SimulateAsync(new SimulationSettings { FailNextRequests = 2, FailureStatusCode = 503 });
        var paymentId = Guid.NewGuid();

        var result = await _host.CreatePaymentApiClient().SubmitAsync(paymentId, Amount, PaymentRouting.Standard, Ct);

        var accepted = Assert.IsType<ProviderSubmission.Accepted>(result);
        Assert.Equal(3, (await _host.ReadSimulationAsync()).Stats.PaymentRequests);
        var charges = Assert.Single(await LookupAsync(paymentId));
        Assert.Equal(accepted.ProviderPaymentId, charges.Id);
    }

    [Fact]
    public async Task Retry_After_is_honoured()
    {
        await _host.SimulateAsync(
            new SimulationSettings
            {
                FailNextRequests = 1,
                FailureStatusCode = 429,
                RetryAfterSeconds = 1,
            }
        );
        var watch = Stopwatch.StartNew();

        var result = await _host
            .CreatePaymentApiClient()
            .SubmitAsync(Guid.NewGuid(), Amount, PaymentRouting.Standard, Ct);

        Assert.IsType<ProviderSubmission.Accepted>(result);
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(900), $"Retried after {watch.Elapsed}");
    }

    [Fact]
    public async Task Timeout_after_the_charge_is_retried_without_charging_twice()
    {
        // The provider stores (charges) the payment, then the response is lost: the client times out.
        await _host.SimulateAsync(
            new SimulationSettings
            {
                TimeoutNextRequests = 1,
                TimeoutMode = TimeoutMode.AfterCharge,
                HangMs = 5_000,
            }
        );
        var paymentId = Guid.NewGuid();

        var result = await _host.CreatePaymentApiClient().SubmitAsync(paymentId, Amount, PaymentRouting.Standard, Ct);

        var accepted = Assert.IsType<ProviderSubmission.Accepted>(result);
        var charge = Assert.Single(await LookupAsync(paymentId)); // one charge, not two
        Assert.Equal(charge.Id, accepted.ProviderPaymentId);
        var stats = (await _host.ReadSimulationAsync()).Stats;
        Assert.Equal(2, stats.PaymentRequests);
        Assert.Equal(1, stats.Replayed); // the retry found the charge made by the timed-out attempt
    }

    [Fact]
    public async Task Timeout_before_processing_is_retried_and_charges_once()
    {
        await _host.SimulateAsync(
            new SimulationSettings
            {
                TimeoutNextRequests = 1,
                TimeoutMode = TimeoutMode.BeforeProcessing,
                HangMs = 5_000,
            }
        );
        var paymentId = Guid.NewGuid();

        var result = await _host.CreatePaymentApiClient().SubmitAsync(paymentId, Amount, PaymentRouting.Standard, Ct);

        Assert.IsType<ProviderSubmission.Accepted>(result);
        Assert.Single(await LookupAsync(paymentId));
        Assert.Equal(0, (await _host.ReadSimulationAsync()).Stats.Replayed);
    }

    [Fact]
    public async Task Retry_After_beyond_the_maximum_delay_is_capped()
    {
        await _host.SimulateAsync(
            new SimulationSettings
            {
                FailNextRequests = 1,
                FailureStatusCode = 503,
                RetryAfterSeconds = 3600,
            }
        );
        var watch = Stopwatch.StartNew();

        var result = await _host
            .CreatePaymentApiClient()
            .SubmitAsync(Guid.NewGuid(), Amount, PaymentRouting.Standard, Ct);

        Assert.IsType<ProviderSubmission.Accepted>(result);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"Waited {watch.Elapsed} for a 3600 s Retry-After");
    }

    [Fact]
    public async Task A_refusal_after_an_ambiguous_attempt_is_not_trusted()
    {
        // Attempt 1 charges and hangs; attempt 2 is refused with 400. The charge from attempt 1 still exists,
        // so the outcome is unknown, not a refusal that would release the reservation.
        await _host.SimulateAsync(
            new SimulationSettings
            {
                TimeoutNextRequests = 1,
                TimeoutMode = TimeoutMode.AfterCharge,
                HangMs = 5_000,
                FailureRate = 1,
                FailureStatusCode = 400,
            }
        );
        var paymentId = Guid.NewGuid();

        await Assert.ThrowsAsync<ProviderUnavailableException>(() =>
            _host.CreatePaymentApiClient().SubmitAsync(paymentId, Amount, PaymentRouting.Standard, Ct)
        );

        Assert.Single(await LookupAsync(paymentId)); // the charge that a "Rejected" would have hidden
    }

    [Fact]
    public async Task Lookup_reports_what_the_provider_has_for_a_payment()
    {
        var client = _host.CreatePaymentApiClient();
        var paymentId = Guid.NewGuid();
        Assert.Empty(await client.LookupAsync(paymentId, Ct));

        var accepted = Assert.IsType<ProviderSubmission.Accepted>(
            await client.SubmitAsync(paymentId, Amount, PaymentRouting.Standard, Ct)
        );

        var charge = Assert.Single(await client.LookupAsync(paymentId, Ct));
        Assert.Equal(accepted.ProviderPaymentId, charge.ProviderPaymentId);
        Assert.Equal(ProviderChargeState.Pending, charge.State);
    }

    [Fact]
    public async Task A_business_refusal_is_not_retried()
    {
        await _host.SimulateAsync(new SimulationSettings { FailNextRequests = 5, FailureStatusCode = 400 });

        var result = await _host
            .CreatePaymentApiClient()
            .SubmitAsync(Guid.NewGuid(), Amount, PaymentRouting.Standard, Ct);

        Assert.IsType<ProviderSubmission.Rejected>(result);
        Assert.Equal(1, (await _host.ReadSimulationAsync()).Stats.PaymentRequests);
    }

    [Fact]
    public async Task When_retries_are_exhausted_the_outcome_is_unknown()
    {
        await _host.SimulateAsync(new SimulationSettings { FailNextRequests = 100, FailureStatusCode = 502 });

        await Assert.ThrowsAsync<ProviderUnavailableException>(() =>
            _host.CreatePaymentApiClient().SubmitAsync(Guid.NewGuid(), Amount, PaymentRouting.Standard, Ct)
        );

        Assert.Equal(4, (await _host.ReadSimulationAsync()).Stats.PaymentRequests); // 1 + 3 retries
    }

    [Fact]
    public async Task The_circuit_opens_after_repeated_failures_and_stops_calling_the_provider()
    {
        await _host.SimulateAsync(new SimulationSettings { FailNextRequests = 100, FailureStatusCode = 503 });
        var client = _host.CreatePaymentApiClient(
            new Dictionary<string, string?>
            {
                ["Provider:Resilience:MaxRetryAttempts"] = "1",
                ["Provider:Resilience:MinimumThroughput"] = "4",
                ["Provider:Resilience:FailureRatio"] = "0.5",
                ["Provider:Resilience:BreakDuration"] = "00:01:00",
            }
        );

        // Two calls x two attempts: four failures, enough to open the circuit.
        for (var i = 0; i < 2; i++)
        {
            await Assert.ThrowsAsync<ProviderUnavailableException>(() =>
                client.SubmitAsync(Guid.NewGuid(), Amount, PaymentRouting.Standard, Ct)
            );
        }
        var open = await Assert.ThrowsAsync<ProviderUnavailableException>(() =>
            client.SubmitAsync(Guid.NewGuid(), Amount, PaymentRouting.Standard, Ct)
        );

        Assert.Contains("circuit", open.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(4, (await _host.ReadSimulationAsync()).Stats.PaymentRequests); // the third call never left
    }

    private async Task<List<ProviderPaymentResponse>> LookupAsync(Guid paymentId)
    {
        using var client = _host.CreateClient();
        return (
            await client.GetFromJsonAsync<List<ProviderPaymentResponse>>(
                $"/payments?merchantReference={paymentId}",
                ProviderHost.Json,
                Ct
            )
        )!;
    }
}
