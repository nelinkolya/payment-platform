using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Abstractions;
using Payment.Application.Payments;
using Payment.Domain;
using Payment.Domain.Payments;
using Payment.TestInfrastructure;

namespace Payment.IntegrationTests.Payments;

/// <summary>Inbox and state machine: duplicate and out-of-order provider events (ADR 0006).</summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class ProviderEventTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    [Fact]
    public async Task A_redelivered_event_is_consumed_once()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreatePaymentAsync(obligationId, 300m);

        using var first = await SendWebhookAsync(payment.Id, "succeeded");
        using var again = await SendWebhookAsync(payment.Id, "succeeded");

        Assert.Equal(HttpStatusCode.NoContent, again.StatusCode);
        Assert.Equal(Money.FromDecimal(700m), (await ReadObligationAsync(obligationId)).OutstandingAmount);
        Assert.Equal(["applied"], await InboxOutcomesAsync(payment.Id));
    }

    [Fact]
    public async Task A_late_processing_event_does_not_move_a_finished_payment_back()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreatePaymentAsync(obligationId, 300m);

        using var outcome = await SendWebhookAsync(payment.Id, "succeeded");
        using var late = await SendWebhookAsync(payment.Id, "processing");

        Assert.Equal(HttpStatusCode.NoContent, late.StatusCode);
        Assert.Equal(PaymentStatus.Succeeded, (await GetPaymentAsync(payment.Id)).Status);
        Assert.Contains("ignored: Succeeded → Processing", await InboxOutcomesAsync(payment.Id));
    }

    [Fact]
    public async Task A_contradicting_second_outcome_is_ignored()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreatePaymentAsync(obligationId, 300m);

        using var succeeded = await SendWebhookAsync(payment.Id, "succeeded");
        using var declined = await SendWebhookAsync(payment.Id, "declined", "insufficient_funds");

        Assert.Equal(PaymentStatus.Succeeded, (await GetPaymentAsync(payment.Id)).Status);
        var obligation = await ReadObligationAsync(obligationId);
        Assert.Equal(Money.FromDecimal(700m), obligation.OutstandingAmount);
        Assert.Equal(Money.Zero, obligation.ReservedAmount);
    }

    [Fact]
    public async Task A_processing_event_resolves_an_unknown_payment()
    {
        Provider.BeUnavailable();
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreatePaymentAsync(obligationId, 300m);
        Assert.Equal(PaymentStatus.Unknown, payment.Status);

        using var processing = await SendWebhookAsync(payment.Id, "processing");

        var current = await GetPaymentAsync(payment.Id);
        Assert.Equal(PaymentStatus.Processing, current.Status);
        Assert.Equal(FakePaymentProvider.ProviderIdFor(payment.Id), current.ProviderPaymentId);
    }

    [Theory]
    [InlineData(null, "payment.succeeded", "eventId")]
    [InlineData("evt-1", "payment.refunded", "type")]
    public async Task A_malformed_event_is_400(string? eventId, string type, string field)
    {
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreatePaymentAsync(obligationId, 10m);
        using var client = Factory.CreateClient();

        using var response = await client.PostAsJsonAsync(
            "/api/webhooks/provider",
            new
            {
                eventId,
                type,
                occurredAt = DateTimeOffset.UtcNow,
                merchantReference = payment.Id,
            },
            Ct
        );

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains($"\"{field}\"", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    private async Task<PaymentDetails> GetPaymentAsync(Guid id)
    {
        using var client = ClientFor();
        return (await client.GetFromJsonAsync<PaymentDetails>($"/api/payments/{id}", Json, Ct))!;
    }

    private async Task<List<string>> InboxOutcomesAsync(Guid paymentId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
        return await db.InboxMessages.Where(m => m.PaymentId == paymentId).Select(m => m.Outcome).ToListAsync(Ct);
    }
}
