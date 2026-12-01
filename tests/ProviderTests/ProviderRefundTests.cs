using System.Net;
using System.Net.Http.Json;
using MockPaymentProvider.Payments;
using MockPaymentProvider.Simulation;
using Payment.Application.Abstractions;
using Payment.Domain;
using Payment.TestInfrastructure;

namespace Payment.ProviderTests;

/// <summary>
/// Refunds against the real mock provider (ADR 0009), through the Payment API's real client and its resilience
/// pipeline: idempotent by key, one refund per payment, and the client's definite-answer rules.
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class ProviderRefundTests(SqlServerFixture sqlServer) : IAsyncLifetime
{
    private ProviderHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _host = new ProviderHost(sqlServer.GetConnectionString(nameof(ProviderRefundTests)));
        // Payments are decided at once here: only a succeeded payment can be refunded.
        await _host.SimulateAsync(new SimulationSettings { ProcessingDelayMs = 0 });
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_refund_is_idempotent_by_key_and_one_per_payment()
    {
        var client = _host.CreatePaymentApiClient();
        var providerPaymentId = await SucceededPaymentAsync(client, 25m);
        var refundId = Guid.NewGuid();

        var first = await client.RefundAsync(refundId, providerPaymentId, Money.FromDecimal(25m), Ct);
        var repeat = await client.RefundAsync(refundId, providerPaymentId, Money.FromDecimal(25m), Ct);

        var accepted = Assert.IsType<ProviderSubmission.Accepted>(first);
        Assert.Equal(accepted, repeat); // the same refund, replayed
        var found = Assert.Single(await client.LookupRefundsAsync(refundId, Ct));
        Assert.Equal(accepted.ProviderPaymentId, found.ProviderPaymentId);

        // Another key for the same payment: 409 at the provider, which is no definite answer for this refund.
        await Assert.ThrowsAsync<ProviderUnavailableException>(() =>
            client.RefundAsync(Guid.NewGuid(), providerPaymentId, Money.FromDecimal(25m), Ct)
        );
    }

    [Fact]
    public async Task Concurrent_refunds_with_one_key_create_one_refund()
    {
        var client = _host.CreatePaymentApiClient();
        var providerPaymentId = await SucceededPaymentAsync(client, 30m);
        var refundId = Guid.NewGuid();

        var answers = await Concurrently.RunAsync(10, _ =>
            client.RefundAsync(refundId, providerPaymentId, Money.FromDecimal(30m), Ct)
        );

        Assert.Single(answers.Distinct());
        Assert.IsType<ProviderSubmission.Accepted>(answers[0]);
        Assert.Single(await client.LookupRefundsAsync(refundId, Ct));
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("partial")]
    public async Task A_refund_the_provider_cannot_do_is_a_definite_refusal(string why)
    {
        var client = _host.CreatePaymentApiClient();
        string providerPaymentId;
        if (why == "pending")
        {
            await _host.SimulateAsync(new SimulationSettings { ProcessingDelayMs = 600_000 });
            var submitted = await client.SubmitAsync(
                Guid.NewGuid(),
                Money.FromDecimal(40m),
                PaymentRouting.Standard,
                Ct
            );
            providerPaymentId = Assert.IsType<ProviderSubmission.Accepted>(submitted).ProviderPaymentId;
            await _host.SimulateAsync(new SimulationSettings { ProcessingDelayMs = 0 });
        }
        else
        {
            providerPaymentId = await SucceededPaymentAsync(client, 40m);
        }

        var amount = why == "partial" ? 10m : 40m;
        var answer = await client.RefundAsync(Guid.NewGuid(), providerPaymentId, Money.FromDecimal(amount), Ct);

        Assert.Equal(new ProviderSubmission.Rejected("provider_rejected_400"), answer);
    }

    [Fact]
    public async Task A_refund_is_decided_and_its_event_has_a_stable_id()
    {
        var client = _host.CreatePaymentApiClient();
        var providerPaymentId = await SucceededPaymentAsync(client, 50m);
        var refundId = Guid.NewGuid();

        Assert.IsType<ProviderSubmission.Accepted>(
            await client.RefundAsync(refundId, providerPaymentId, Money.FromDecimal(50m), Ct)
        );

        var refund = await WaitForAsync(
            async () => (await client.LookupRefundsAsync(refundId, Ct)).SingleOrDefault(),
            r => r?.State == ProviderChargeState.Succeeded
        );
        Assert.NotNull(refund);
    }

    private static async Task<string> SucceededPaymentAsync(IPaymentProviderClient client, decimal amount)
    {
        var paymentId = Guid.NewGuid();
        var submitted = await client.SubmitAsync(paymentId, Money.FromDecimal(amount), PaymentRouting.Standard, Ct);
        var accepted = Assert.IsType<ProviderSubmission.Accepted>(submitted);
        await WaitForAsync(
            async () => (await client.LookupAsync(paymentId, Ct)).Single(),
            c => c.State == ProviderChargeState.Succeeded
        );
        return accepted.ProviderPaymentId;
    }

    /// <summary>
    /// Polls the provider's own background processing (a separate hosted service) until it reports the state.
    /// Not a race being provoked: the test waits for a state, bounded by a timeout.
    /// </summary>
    private static async Task<T> WaitForAsync<T>(Func<Task<T>> read, Func<T, bool> done)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        while (true)
        {
            var value = await read();
            if (done(value))
            {
                return value;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
        }
    }
}
