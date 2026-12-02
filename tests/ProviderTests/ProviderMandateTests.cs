using MockPaymentProvider.Simulation;
using Payment.Application.Abstractions;
using Payment.TestInfrastructure;

namespace Payment.ProviderTests;

/// <summary>Mandates against the real mock provider, through the Payment API's real client (ADR 0015).</summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class ProviderMandateTests(SqlServerFixture sqlServer) : IAsyncLifetime
{
    private ProviderHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        _host = new ProviderHost(sqlServer.GetConnectionString(nameof(ProviderMandateTests)));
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
    public async Task A_registration_is_idempotent_by_key()
    {
        var client = _host.CreatePaymentApiClient();
        var mandateId = Guid.NewGuid();

        var first = await client.RegisterMandateAsync(mandateId, "6789", Ct);
        var repeat = await client.RegisterMandateAsync(mandateId, "6789", Ct);

        var accepted = Assert.IsType<ProviderSubmission.Accepted>(first);
        Assert.Equal(accepted, repeat); // the same provider mandate, replayed
    }

    [Fact]
    public async Task A_lost_answer_is_retried_with_the_same_key_and_finds_the_registration()
    {
        // The provider registers the mandate but the answer is lost: the client's retry gets the same one back.
        await _host.SimulateAsync(
            new SimulationSettings
            {
                TimeoutNextRequests = 1,
                TimeoutMode = TimeoutMode.AfterCharge,
                HangMs = 10_000,
            }
        );
        var client = _host.CreatePaymentApiClient();
        var mandateId = Guid.NewGuid();

        var result = await client.RegisterMandateAsync(mandateId, "6789", Ct);
        var again = await client.RegisterMandateAsync(mandateId, "6789", Ct);

        var accepted = Assert.IsType<ProviderSubmission.Accepted>(result);
        Assert.Equal(accepted, again);
        // The lookup the dispatcher uses to settle a refusal finds exactly that one.
        Assert.Equal([accepted.ProviderPaymentId], await client.LookupMandatesAsync(mandateId, Ct));
        Assert.Empty(await client.LookupMandatesAsync(Guid.NewGuid(), Ct));
    }

    [Fact]
    public async Task A_rejected_account_is_a_definite_refusal()
    {
        var client = _host.CreatePaymentApiClient();

        var result = await client.RegisterMandateAsync(Guid.NewGuid(), "0013", Ct);

        // The provider's own code, not just the status: the operator sees why.
        Assert.Equal(new ProviderSubmission.Rejected("account_rejected"), result);
    }

    [Fact]
    public async Task Revoking_is_idempotent_and_an_unknown_mandate_is_a_definite_answer()
    {
        var client = _host.CreatePaymentApiClient();
        var accepted = Assert.IsType<ProviderSubmission.Accepted>(
            await client.RegisterMandateAsync(Guid.NewGuid(), "6789", Ct)
        );

        Assert.IsType<ProviderSubmission.Accepted>(await client.RevokeMandateAsync(accepted.ProviderPaymentId, Ct));
        Assert.IsType<ProviderSubmission.Accepted>(await client.RevokeMandateAsync(accepted.ProviderPaymentId, Ct));
        Assert.IsType<ProviderSubmission.Rejected>(await client.RevokeMandateAsync(Guid.NewGuid().ToString(), Ct));
    }

    [Fact]
    public async Task A_debit_under_a_revoked_mandate_is_refused_with_the_reason()
    {
        var client = _host.CreatePaymentApiClient();
        var mandate = Assert.IsType<ProviderSubmission.Accepted>(
            await client.RegisterMandateAsync(Guid.NewGuid(), "6789", Ct)
        );
        var routing = new PaymentRouting(mandate.ProviderPaymentId, Faster: false);

        var whileActive = await client.SubmitAsync(Guid.NewGuid(), Payment.Domain.Money.FromDecimal(25m), routing, Ct);
        await client.RevokeMandateAsync(mandate.ProviderPaymentId, Ct);
        var afterRevoke = await client.SubmitAsync(Guid.NewGuid(), Payment.Domain.Money.FromDecimal(25m), routing, Ct);

        Assert.IsType<ProviderSubmission.Accepted>(whileActive);
        Assert.Equal(new ProviderSubmission.Rejected("mandate_revoked"), afterRevoke);
    }

    [Fact]
    public async Task A_faster_payment_is_decided_without_the_processing_delay()
    {
        // The host's processing delay is an hour: only the faster route can be decided within this test.
        var client = _host.CreatePaymentApiClient();
        var paymentId = Guid.NewGuid();

        Assert.IsType<ProviderSubmission.Accepted>(
            await client.SubmitAsync(
                paymentId,
                Payment.Domain.Money.FromDecimal(25m),
                new PaymentRouting(null, Faster: true),
                Ct
            )
        );

        ProviderCharge? charge = null;
        for (var attempt = 0; attempt < 100 && charge?.State != ProviderChargeState.Succeeded; attempt++)
        {
            charge = (await client.LookupAsync(paymentId, Ct)).SingleOrDefault();
            if (charge?.State != ProviderChargeState.Succeeded)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), Ct); // waiting for the provider's background queue
            }
        }

        Assert.Equal(ProviderChargeState.Succeeded, charge?.State);
    }
}
