using System.Net;
using System.Net.Http.Json;
using Payment.Application.Abstractions;
using Payment.Application.Payments;
using Payment.Domain;
using Payment.Domain.Obligations;
using Payment.Domain.Payments;
using Payment.IntegrationTests.Infrastructure;

namespace Payment.IntegrationTests.Payments;

/// <summary>Spec §3 transitions, end to end through HTTP and SQL Server.</summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class PaymentLifecycleTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    [Fact]
    public async Task Creating_a_payment_reserves_its_amount_and_submits_it_to_the_provider()
    {
        var obligationId = await CreateObligationAsync(1000m);

        var payment = await CreatePaymentAsync(obligationId, 300m);

        Assert.Equal(PaymentStatus.Processing, payment.Status);
        Assert.Equal(300.00m, payment.Amount);
        Assert.Equal("USD", payment.Currency);
        Assert.Equal("alice", payment.CreatedBy);
        Assert.Equal(FakePaymentProvider.ProviderIdFor(payment.Id), payment.ProviderPaymentId);
        Assert.Contains(Provider.Submissions, s => s.PaymentId == payment.Id && s.Amount == Money.FromDecimal(300m));

        var obligation = await ReadObligationAsync(obligationId);
        Assert.Equal(Money.FromDecimal(1000m), obligation.OutstandingAmount);
        Assert.Equal(Money.FromDecimal(300m), obligation.ReservedAmount);
        Assert.Equal(Money.FromDecimal(700m), obligation.AvailableAmount);
    }

    [Fact]
    public async Task Succeeded_webhook_reduces_outstanding_and_releases_the_reservation()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreatePaymentAsync(obligationId, 300m);

        using var webhook = await SendWebhookAsync(payment.Id, "succeeded");

        Assert.Equal(HttpStatusCode.NoContent, webhook.StatusCode);
        var obligation = await ReadObligationAsync(obligationId);
        Assert.Equal(Money.FromDecimal(700m), obligation.OutstandingAmount);
        Assert.Equal(Money.Zero, obligation.ReservedAmount);
        Assert.Equal(PaymentStatus.Succeeded, (await GetPaymentAsync(payment.Id)).Status);
    }

    [Fact]
    public async Task Duplicate_succeeded_webhook_does_not_settle_twice()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreatePaymentAsync(obligationId, 300m);

        using var first = await SendWebhookAsync(payment.Id, "succeeded");
        using var second = await SendWebhookAsync(payment.Id, "succeeded");
        using var conflicting = await SendWebhookAsync(payment.Id, "declined", "insufficient_funds");

        Assert.Equal(HttpStatusCode.NoContent, second.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, conflicting.StatusCode);
        var obligation = await ReadObligationAsync(obligationId);
        Assert.Equal(Money.FromDecimal(700m), obligation.OutstandingAmount);
        Assert.Equal(Money.Zero, obligation.ReservedAmount);
        Assert.Equal(PaymentStatus.Succeeded, (await GetPaymentAsync(payment.Id)).Status);
    }

    [Fact]
    public async Task Declined_webhook_releases_only_the_reservation()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreatePaymentAsync(obligationId, 300m);

        using var webhook = await SendWebhookAsync(payment.Id, "declined", "insufficient_funds");

        Assert.Equal(HttpStatusCode.NoContent, webhook.StatusCode);
        var obligation = await ReadObligationAsync(obligationId);
        Assert.Equal(Money.FromDecimal(1000m), obligation.OutstandingAmount);
        Assert.Equal(Money.Zero, obligation.ReservedAmount);
        var details = await GetPaymentAsync(payment.Id);
        Assert.Equal(PaymentStatus.Failed, details.Status);
        Assert.Equal("insufficient_funds", details.FailureReason);
    }

    [Fact]
    public async Task Provider_without_a_definite_answer_leaves_the_payment_unknown_and_the_amount_reserved()
    {
        Provider.BeUnavailable();
        var obligationId = await CreateObligationAsync(1000m);

        var payment = await CreatePaymentAsync(obligationId, 300m);

        // Timeout is not failure: the provider may have taken the money (spec §3).
        Assert.Equal(PaymentStatus.Unknown, payment.Status);
        var obligation = await ReadObligationAsync(obligationId);
        Assert.Equal(Money.FromDecimal(1000m), obligation.OutstandingAmount);
        Assert.Equal(Money.FromDecimal(300m), obligation.ReservedAmount);
    }

    [Fact]
    public async Task Late_webhook_completes_an_unknown_payment()
    {
        Provider.BeUnavailable();
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreatePaymentAsync(obligationId, 300m);

        using var webhook = await SendWebhookAsync(payment.Id, "succeeded");

        Assert.Equal(PaymentStatus.Succeeded, (await GetPaymentAsync(payment.Id)).Status);
        Assert.Equal(Money.FromDecimal(700m), (await ReadObligationAsync(obligationId)).OutstandingAmount);
    }

    [Fact]
    public async Task Provider_rejection_fails_the_payment_and_releases_the_reservation()
    {
        Provider.RejectAll("provider_rejected_400");
        var obligationId = await CreateObligationAsync(1000m);

        var payment = await CreatePaymentAsync(obligationId, 300m);

        Assert.Equal(PaymentStatus.Failed, payment.Status);
        Assert.Equal("provider_rejected_400", payment.FailureReason);
        Assert.Equal(Money.Zero, (await ReadObligationAsync(obligationId)).ReservedAmount);
    }

    [Fact]
    public async Task Paying_the_full_outstanding_amount_pays_off_the_obligation()
    {
        var obligationId = await CreateObligationAsync(250.50m);
        var payment = await CreatePaymentAsync(obligationId, 250.50m);

        using var webhook = await SendWebhookAsync(payment.Id, "succeeded");

        var obligation = await ReadObligationAsync(obligationId);
        Assert.Equal(Money.Zero, obligation.OutstandingAmount);
        Assert.Equal(ObligationStatus.PaidOff, obligation.Status);

        using var client = ClientFor();
        using var another = await PostPaymentAsync(client, obligationId, 1m);
        Assert.Equal(HttpStatusCode.Conflict, another.StatusCode);
        Assert.Equal("obligation_not_active", await ProblemCodeAsync(another));
    }

    [Fact]
    public async Task Webhook_that_arrives_while_the_provider_call_is_in_flight_is_not_overwritten()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var held = Provider.HoldNextSubmission();
        using var client = ClientFor();

        var post = PostPaymentAsync(client, obligationId, 300m);
        var paymentId = await held.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        using (var webhook = await SendWebhookAsync(paymentId, "succeeded"))
        {
            Assert.Equal(HttpStatusCode.NoContent, webhook.StatusCode);
        }

        held.Answer.SetResult(new ProviderSubmission.Accepted(FakePaymentProvider.ProviderIdFor(paymentId)));
        using var response = await post;

        // The late "accepted" must not move the payment back from Succeeded to Processing.
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(PaymentStatus.Succeeded, (await GetPaymentAsync(paymentId)).Status);
        var obligation = await ReadObligationAsync(obligationId);
        Assert.Equal(Money.FromDecimal(700m), obligation.OutstandingAmount);
        Assert.Equal(Money.Zero, obligation.ReservedAmount);
    }

    [Fact]
    public async Task Rejection_after_another_payment_settled_does_not_restore_its_reservation()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var first = await CreatePaymentAsync(obligationId, 300m);
        var held = Provider.HoldNextSubmission();
        using var client = ClientFor();

        // The second payment waits on the provider while the first one settles.
        var post = PostPaymentAsync(client, obligationId, 50m);
        await held.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        using (var webhook = await SendWebhookAsync(first.Id, "succeeded"))
        {
            Assert.Equal(HttpStatusCode.NoContent, webhook.StatusCode);
        }

        held.Answer.SetResult(new ProviderSubmission.Rejected("provider_rejected_400"));
        using var response = await post;

        // A stale obligation written back would leave Reserved = 300 with no payment behind it.
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var obligation = await ReadObligationAsync(obligationId);
        Assert.Equal(Money.FromDecimal(700m), obligation.OutstandingAmount);
        Assert.Equal(Money.Zero, obligation.ReservedAmount);
    }

    [Fact]
    public async Task Webhook_for_an_unknown_payment_is_404()
    {
        using var webhook = await SendWebhookAsync(Guid.NewGuid(), "succeeded");

        Assert.Equal(HttpStatusCode.NotFound, webhook.StatusCode);
    }

    private async Task<PaymentDetails> GetPaymentAsync(Guid id)
    {
        using var client = ClientFor();
        return (await client.GetFromJsonAsync<PaymentDetails>($"/api/payments/{id}", Json, Ct))!;
    }
}
