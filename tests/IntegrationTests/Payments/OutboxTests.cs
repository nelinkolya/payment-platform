using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Abstractions;
using Payment.Application.Payments;
using Payment.Domain.Payments;
using Payment.Infrastructure.Persistence;
using Payment.TestInfrastructure;

namespace Payment.IntegrationTests.Payments;

/// <summary>
/// The submission outbox (ADR 0006): a committed payment is always submitted, even when the request that
/// created it never got to call the provider.
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class OutboxTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    protected override IReadOnlyDictionary<string, string?> Settings =>
        new Dictionary<string, string?>
        {
            ["Outbox:PollInterval"] = "00:00:00.100",
            ["Outbox:RetryDelay"] = "00:00:00.100",
            ["Outbox:MaxRetryDelay"] = "00:00:00.200",
            ["Outbox:MaxAttempts"] = "3",
        };

    [Fact]
    public async Task A_payment_whose_request_never_reached_the_provider_is_submitted_by_the_worker()
    {
        // Simulates a crash between the commit and the provider call: the request does not dispatch at all.
        await using var factory = new PaymentApiFactory(
            ConnectionStringFor("OutboxNoInline"),
            settings: new Dictionary<string, string?>(Settings) { ["Outbox:DispatchInline"] = "false" }
        );
        var obligationId = await CreateObligationInAsync(factory, 1000m);
        using var client = ClientOf(factory);

        using var response = await PostPaymentAsync(client, obligationId, 300m);
        var created = (await response.Content.ReadFromJsonAsync<PaymentDetails>(Json, Ct))!;

        Assert.Equal(PaymentStatus.Reserved, created.Status);
        await WaitForStatusAsync(factory, created.Id, PaymentStatus.Processing);
        Assert.Single(factory.Provider.Submissions, s => s.PaymentId == created.Id);
    }

    [Fact]
    public async Task A_payment_left_Unknown_by_a_provider_outage_is_resubmitted_when_it_recovers()
    {
        Provider.BeUnavailable();
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreatePaymentAsync(obligationId, 300m);
        Assert.Equal(PaymentStatus.Unknown, payment.Status);

        Provider.AcceptAll();

        await WaitForStatusAsync(Factory, payment.Id, PaymentStatus.Processing);
        Assert.True(Provider.Submissions.Count(s => s.PaymentId == payment.Id) >= 2);
    }

    [Fact]
    public async Task After_the_last_attempt_the_payment_stays_Unknown_for_reconciliation()
    {
        Provider.BeUnavailable();
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreatePaymentAsync(obligationId, 300m);

        var message = await WaitForAsync(async () =>
            (await ReadMessageAsync(Factory, payment.Id)) is { ProcessedAt: not null } m ? m : null
        );

        Assert.Equal(3, message.Attempts);
        Assert.StartsWith("gave up", message.LastError, StringComparison.Ordinal);
        Assert.Equal(PaymentStatus.Unknown, (await ReadPaymentAsync(Factory, payment.Id)).Status);
        Assert.Equal(3, Provider.Submissions.Count(s => s.PaymentId == payment.Id));
    }

    [Fact]
    public async Task A_leased_message_cannot_be_claimed_until_the_lease_expires_and_the_old_owner_loses_it()
    {
        // The worker is idle (inline off, poll 1 h): this test does all the claiming, on the app's clock.
        await using var factory = new PaymentApiFactory(
            ConnectionStringFor("OutboxLease"),
            settings: new Dictionary<string, string?>(Settings)
            {
                ["Outbox:DispatchInline"] = "false",
                ["Outbox:PollInterval"] = "01:00:00",
            }
        );
        var obligationId = await CreateObligationInAsync(factory, 1000m);
        using var client = ClientOf(factory);
        using var response = await PostPaymentAsync(client, obligationId, 300m);
        var created = (await response.Content.ReadFromJsonAsync<PaymentDetails>(Json, Ct))!;

        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
        var first = await store.ClaimNextDueAsync(TimeSpan.FromMinutes(5), Ct);
        Assert.NotNull(first);

        // While leased, nobody else gets it.
        Assert.Null(await store.ClaimNextDueAsync(TimeSpan.FromMinutes(5), Ct));

        // The first dispatcher "dies": its lease is made to have expired (set from the app clock).
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var expired = DateTimeOffset.UtcNow.AddSeconds(-1);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE dbo.OutboxMessages SET LockedUntil = {expired} WHERE Id = {first.Value.Id}",
            Ct
        );
        var second = await store.ClaimNextDueAsync(TimeSpan.FromMinutes(5), Ct);
        Assert.Equal(first.Value.Id, second?.Id);

        // The old owner wakes up and processes with its stale token: nothing happens to the message.
        var submission = scope.ServiceProvider.GetRequiredService<PaymentSubmission>();
        await submission.ProcessClaimedAsync(first.Value.Id, first.Value.Token, Ct);
        var message = (await ReadMessageAsync(factory, created.Id))!;
        Assert.Null(message.ProcessedAt);
        Assert.Equal(second!.Value.Token, message.ClaimToken);
        Assert.Equal(PaymentStatus.Processing, (await ReadPaymentAsync(factory, created.Id)).Status);
    }

    [Fact]
    public async Task A_refusal_after_an_ambiguous_attempt_leaves_the_payment_Unknown()
    {
        // Attempt 1: no definite answer (the provider may have charged). Later attempts: refused.
        Provider.BeUnavailable();
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreatePaymentAsync(obligationId, 300m);
        Provider.RejectAll("provider_rejected_400");

        var message = await WaitForAsync(async () =>
            (await ReadMessageAsync(Factory, payment.Id)) is { ProcessedAt: not null } m ? m : null
        );

        Assert.StartsWith("gave up", message.LastError, StringComparison.Ordinal);
        Assert.Equal(PaymentStatus.Unknown, (await ReadPaymentAsync(Factory, payment.Id)).Status);
        Assert.Equal(Payment.Domain.Money.FromDecimal(300m), (await ReadObligationAsync(obligationId)).ReservedAmount);
    }

    private string ConnectionStringFor(string database) => SqlServer.GetConnectionString(database);

    private static HttpClient ClientOf(PaymentApiFactory factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Partner-Id", "acme");
        client.DefaultRequestHeaders.Add("X-Operator-Id", "alice");
        return client;
    }

    private static async Task<int> CreateObligationInAsync(PaymentApiFactory factory, decimal principal)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var obligation = new Payment.Domain.Obligations.Obligation(
            0,
            AcmePartnerId,
            AcmeCustomerId,
            "OB-" + Guid.NewGuid().ToString("N")[..12],
            Payment.Domain.Money.FromDecimal(principal),
            DateTimeOffset.UtcNow
        );
        db.Obligations.Add(obligation);
        await db.SaveChangesAsync(Ct);
        return obligation.Id;
    }

    private static async Task<CustomerPayment> ReadPaymentAsync(PaymentApiFactory factory, Guid id)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
        return await db.Payments.AsNoTracking().SingleAsync(p => p.Id == id, Ct);
    }

    private static async Task<Payment.Application.Messaging.OutboxMessage?> ReadMessageAsync(
        PaymentApiFactory factory,
        Guid paymentId
    )
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
        return await db.OutboxMessages.AsNoTracking().SingleOrDefaultAsync(m => m.PaymentId == paymentId, Ct);
    }

    private static Task<object> WaitForStatusAsync(PaymentApiFactory factory, Guid id, PaymentStatus status) =>
        WaitForAsync(async () => (await ReadPaymentAsync(factory, id)).Status == status ? (object)true : null);

    private static async Task<T> WaitForAsync<T>(Func<Task<T?>> probe)
        where T : class
    {
        var deadline = DateTimeOffset.UtcNow + Patience;
        while (true)
        {
            if (await probe() is { } value)
            {
                return value;
            }

            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException($"Condition not met within {Patience}.");
            }

            await Task.Delay(50, Ct);
        }
    }
}
