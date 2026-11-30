using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Payments;
using Payment.Domain;
using Payment.Domain.Obligations;
using Payment.Infrastructure.Persistence;

namespace Payment.TestInfrastructure;

/// <summary>
/// One database per test class (named after the class), one API host per test.
/// Tests stay independent by creating their own obligation instead of sharing seeded ones.
/// </summary>
public abstract class ApiTestBase(SqlServerFixture sqlServer) : IAsyncLifetime
{
    public const int AcmePartnerId = 1;
    public const int AcmeCustomerId = 1;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private int _nextObligation;

    protected PaymentApiFactory Factory { get; private set; } = null!;

    protected SqlServerFixture SqlServer => sqlServer;

    /// <summary>Extra configuration for the API host of this test class.</summary>
    protected virtual IReadOnlyDictionary<string, string?>? Settings => null;

    protected FakePaymentProvider Provider => Factory.Provider;

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        Factory = new PaymentApiFactory(sqlServer.GetConnectionString(GetType().Name), settings: Settings);
        _ = Factory.Server; // start the host now: applies migrations
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        try
        {
            await Factory.DisposeAsync();
        }
        catch (Exception ex)
        {
            // Rare NullReferenceException while stopping the host under heavy parallel load (open issue,
            // docs/scenarios/outbox-inbox.md). Still a failure, but with the whole chain, including
            // AggregateException inner exceptions from hosted services, so the source can be found.
            throw new InvalidOperationException("Stopping the test host failed: " + ex, ex);
        }
    }

    /// <summary>A client acting as a partner (and optionally an operator) via the spec §5 headers.</summary>
    protected HttpClient ClientFor(string? partner = "acme", string? @operator = "alice")
    {
        var client = Factory.CreateClient();
        if (partner is not null)
        {
            client.DefaultRequestHeaders.Add("X-Partner-Id", partner);
        }

        if (@operator is not null)
        {
            client.DefaultRequestHeaders.Add("X-Operator-Id", @operator);
        }

        return client;
    }

    protected async Task<int> CreateObligationAsync(
        decimal principal,
        int partnerId = AcmePartnerId,
        int customerId = AcmeCustomerId
    )
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var obligation = new Obligation(
            0,
            partnerId,
            customerId,
            $"T-{Guid.NewGuid():N}"[..20] + Interlocked.Increment(ref _nextObligation),
            Money.FromDecimal(principal),
            DateTimeOffset.UtcNow
        );
        db.Obligations.Add(obligation);
        await db.SaveChangesAsync(Ct);
        return obligation.Id;
    }

    protected async Task<Obligation> ReadObligationAsync(int id)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db.Obligations.AsNoTracking().SingleAsync(o => o.Id == id, Ct);
    }

    /// <summary>POST /api/payments with a fresh Idempotency-Key: a new intent every call.</summary>
    protected static Task<HttpResponseMessage> PostPaymentAsync(
        HttpClient client,
        int obligationId,
        decimal amount,
        string currency = "USD"
    ) => PostPaymentWithKeyAsync(client, Guid.NewGuid().ToString(), obligationId, amount, currency);

    /// <summary>POST /api/payments with the given Idempotency-Key; null sends no header.</summary>
    protected static async Task<HttpResponseMessage> PostPaymentWithKeyAsync(
        HttpClient client,
        string? idempotencyKey,
        int obligationId,
        decimal amount,
        string currency = "USD"
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/payments")
        {
            Content = JsonContent.Create(
                new
                {
                    obligationId,
                    amount,
                    currency,
                }
            ),
        };
        if (idempotencyKey is not null)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        return await client.SendAsync(request, Ct);
    }

    protected async Task<PaymentDetails> CreatePaymentAsync(int obligationId, decimal amount)
    {
        using var client = ClientFor();
        using var response = await PostPaymentAsync(client, obligationId, amount);
        Assert.Equal(System.Net.HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<PaymentDetails>(Json, Ct))!;
    }

    /// <summary>
    /// Delivers a provider event. <paramref name="status"/> is <c>processing</c>, <c>succeeded</c> or
    /// <c>declined</c>. The event id defaults to the provider's stable one, so sending the same event twice
    /// is a duplicate delivery; pass <paramref name="eventId"/> to send a distinct event.
    /// </summary>
    protected async Task<HttpResponseMessage> SendWebhookAsync(
        Guid paymentId,
        string status,
        string? declineReason = null,
        string? eventId = null
    )
    {
        var type = "payment." + status;
        using var client = Factory.CreateClient();
        return await client.PostAsJsonAsync(
            "/api/webhooks/provider",
            new
            {
                eventId = eventId ?? FakePaymentProvider.EventIdFor(paymentId, type), // the provider's format
                type,
                occurredAt = DateTimeOffset.UtcNow,
                providerPaymentId = FakePaymentProvider.ProviderIdFor(paymentId),
                merchantReference = paymentId,
                declineReason,
            },
            Ct
        );
    }

    protected static async Task<string?> ProblemCodeAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return document.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }
}
