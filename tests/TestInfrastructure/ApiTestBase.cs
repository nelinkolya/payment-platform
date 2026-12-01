using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Payments;
using Payment.Application.Persistence;
using Payment.Application.Refunds;
using Payment.Application.Schedules;
using Payment.Domain;
using Payment.Domain.Obligations;
using Payment.Domain.Schedules;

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

    /// <summary>The host's clock; null keeps the real one. A fixed clock makes business dates deterministic.</summary>
    protected virtual TimeProvider? Time => null;

    protected FakePaymentProvider Provider => Factory.Provider;

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        Factory = new PaymentApiFactory(sqlServer.GetConnectionString(GetType().Name), settings: Settings, time: Time);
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
            // Any failure while stopping the host, with the whole chain (including AggregateException inner
            // exceptions from hosted services). The former "rare NRE" here came from clients created
            // concurrently; see PaymentApiFactory.CreateClient.
            throw new InvalidOperationException("Stopping the test host failed: " + ex, ex);
        }
    }

    /// <summary>
    /// A client with no identity headers (e.g. the provider's webhooks). Safe from any thread: the factory's
    /// CreateClient is (see PaymentApiFactory).
    /// </summary>
    protected HttpClient NewClient() => Factory.CreateClient();

    /// <summary>A client acting as a partner (and optionally an operator) via the spec §5 headers.</summary>
    protected HttpClient ClientFor(string? partner = "acme", string? @operator = "alice")
    {
        var client = NewClient();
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
    ) => await SendPaymentRequestAsync(client, idempotencyKey, obligationId, amount, currency, Ct);

    /// <summary>POST /api/payments that the caller can abandon with <paramref name="cancellationToken"/>.</summary>
    protected static async Task<HttpResponseMessage> SendPaymentRequestAsync(
        HttpClient client,
        string? idempotencyKey,
        int obligationId,
        decimal amount,
        string currency,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(client);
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

        return await client.SendAsync(request, cancellationToken);
    }

    protected async Task<PaymentDetails> CreatePaymentAsync(int obligationId, decimal amount)
    {
        using var client = ClientFor();
        using var response = await PostPaymentAsync(client, obligationId, amount);
        Assert.Equal(System.Net.HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<PaymentDetails>(Json, Ct))!;
    }

    /// <summary>A succeeded payment: created (accepted by the fake provider), then settled by its webhook.</summary>
    protected async Task<PaymentDetails> CreateSucceededPaymentAsync(int obligationId, decimal amount)
    {
        var payment = await CreatePaymentAsync(obligationId, amount);
        using var webhook = await SendWebhookAsync(payment.Id, "succeeded");
        Assert.Equal(System.Net.HttpStatusCode.NoContent, webhook.StatusCode);
        return payment;
    }

    /// <summary>POST /api/payments/{id}/refund with the given Idempotency-Key (a fresh one if null).</summary>
    protected async Task<HttpResponseMessage> PostRefundAsync(
        Guid paymentId,
        string? idempotencyKey = null,
        bool sendKey = true,
        HttpClient? client = null
    )
    {
        using var own = client is null ? ClientFor() : null;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/payments/{paymentId}/refund");
        if (sendKey)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey ?? Guid.NewGuid().ToString());
        }

        return await (client ?? own!).SendAsync(request, Ct);
    }

    /// <summary>A refund requested over HTTP (201), accepted by the fake provider: Processing.</summary>
    protected async Task<RefundDetails> RequestRefundAsync(Guid paymentId)
    {
        using var response = await PostRefundAsync(paymentId);
        Assert.Equal(System.Net.HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<RefundDetails>(Json, Ct))!;
    }

    /// <summary>Delivers the provider's <c>refund.succeeded</c> event (stable id unless one is given).</summary>
    protected async Task<HttpResponseMessage> SendRefundWebhookAsync(
        Guid refundId,
        Guid paymentId,
        string? eventId = null
    )
    {
        using var client = NewClient();
        return await client.PostAsJsonAsync(
            "/api/webhooks/provider",
            new
            {
                eventId = eventId ?? FakePaymentProvider.RefundEventIdFor(refundId),
                type = "refund.succeeded",
                occurredAt = DateTimeOffset.UtcNow,
                providerPaymentId = FakePaymentProvider.ProviderIdFor(paymentId),
                merchantReference = refundId,
                providerRefundId = FakePaymentProvider.ProviderRefundIdFor(refundId),
            },
            Ct
        );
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
        using var client = NewClient();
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

    /// <summary>A schedule created over HTTP (201) with a fresh key.</summary>
    protected async Task<ScheduleDetails> CreateScheduleAsync(int obligationId, int count, DateOnly firstDueDate)
    {
        using var response = await PostScheduleAsync(obligationId, count, firstDueDate);
        Assert.Equal(System.Net.HttpStatusCode.Created, response.StatusCode);
        return await ReadScheduleResponseAsync(response);
    }

    /// <summary>POST /api/obligations/{id}/schedule; a fresh Idempotency-Key unless one is given.</summary>
    protected async Task<HttpResponseMessage> PostScheduleAsync(
        int obligationId,
        int count,
        DateOnly firstDueDate,
        string? key = null,
        bool sendKey = true,
        HttpClient? client = null
    )
    {
        using var own = client is null ? ClientFor() : null;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/obligations/{obligationId}/schedule")
        {
            Content = JsonContent.Create(new { instalmentCount = count, firstDueDate }),
        };
        if (sendKey)
        {
            request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString());
        }

        return await (client ?? own!).SendAsync(request, Ct);
    }

    /// <summary>
    /// PUT an instalment. If-Match: <paramref name="ifMatch"/> if given; otherwise the instalment's current version,
    /// as an operator with an up-to-date screen would send; <paramref name="sendIfMatch"/> false sends none.
    /// </summary>
    protected async Task<HttpResponseMessage> PutInstalmentAsync(
        int obligationId,
        Guid instalmentId,
        DateOnly dueDate,
        decimal amount,
        HttpClient? client = null,
        string? ifMatch = null,
        bool sendIfMatch = true
    )
    {
        using var own = client is null ? ClientFor() : null;
        using var request = new HttpRequestMessage(
            HttpMethod.Put,
            $"/api/obligations/{obligationId}/schedule/instalments/{instalmentId}"
        )
        {
            Content = JsonContent.Create(new { dueDate, amount }),
        };
        await AddIfMatchAsync(request, instalmentId, ifMatch, sendIfMatch);
        return await (client ?? own!).SendAsync(request, Ct);
    }

    /// <summary>Cancel an instalment; If-Match as for <see cref="PutInstalmentAsync"/>.</summary>
    protected async Task<HttpResponseMessage> CancelInstalmentAsync(
        int obligationId,
        Guid instalmentId,
        HttpClient? client = null,
        string? ifMatch = null,
        bool sendIfMatch = true
    )
    {
        using var own = client is null ? ClientFor() : null;
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/obligations/{obligationId}/schedule/instalments/{instalmentId}/cancel"
        );
        await AddIfMatchAsync(request, instalmentId, ifMatch, sendIfMatch);
        return await (client ?? own!).SendAsync(request, Ct);
    }

    /// <summary>The instalment's current version as an ETag (what GET schedule shows), or a dummy if it has none.</summary>
    protected async Task<string> CurrentVersionAsync(Guid instalmentId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var version = await db
            .ScheduledInstalments.Where(i => i.Id == instalmentId)
            .Select(i => i.Version)
            .SingleOrDefaultAsync(Ct);
        return Payment.Application.Common.EntityTags.Format(version ?? [0]);
    }

    private async Task AddIfMatchAsync(HttpRequestMessage request, Guid instalmentId, string? ifMatch, bool send)
    {
        if (send)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch ?? await CurrentVersionAsync(instalmentId));
        }
    }

    protected static async Task<ScheduleDetails> ReadScheduleResponseAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<ScheduleDetails>(Json, Ct))!;

    protected async Task<PaymentSchedule> ReadScheduleAsync(int obligationId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db
            .PaymentSchedules.AsNoTracking()
            .Include(s => s.Instalments)
            .SingleAsync(s => s.ObligationId == obligationId, Ct);
    }

    protected async Task<int> ScheduleCountAsync(int obligationId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db.PaymentSchedules.CountAsync(s => s.ObligationId == obligationId, Ct);
    }

    /// <summary>POST /api/obligations/{id}/mandate; a fresh Idempotency-Key unless one is given.</summary>
    protected async Task<HttpResponseMessage> PostMandateAsync(
        int obligationId,
        string accountLast4,
        string? key = null,
        HttpClient? client = null
    )
    {
        using var own = client is null ? ClientFor() : null;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/obligations/{obligationId}/mandate")
        {
            Content = JsonContent.Create(new { accountLast4 }),
        };
        request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString());
        return await (client ?? own!).SendAsync(request, Ct);
    }

    /// <summary>
    /// POST /api/obligations/{id}/mandates/{mandateId}/revoke. Without <paramref name="mandateId"/>: the
    /// obligation's live mandate, else its newest (or a random id if it has none, which answers 404).
    /// </summary>
    protected async Task<HttpResponseMessage> RevokeAsync(
        int obligationId,
        HttpClient? client = null,
        Guid? mandateId = null
    )
    {
        if (mandateId is null)
        {
            await using var scope = Factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            mandateId = await db
                .Mandates.Where(m => m.ObligationId == obligationId)
                .OrderByDescending(m =>
                    m.Status == Payment.Domain.Mandates.MandateStatus.Pending
                    || m.Status == Payment.Domain.Mandates.MandateStatus.Active
                )
                .ThenByDescending(m => m.CreatedAt)
                .Select(m => (Guid?)m.Id)
                .FirstOrDefaultAsync(Ct)
                ?? Guid.NewGuid();
        }

        using var own = client is null ? ClientFor() : null;
        return await (client ?? own!).PostAsync(
            $"/api/obligations/{obligationId}/mandates/{mandateId}/revoke",
            content: null,
            Ct
        );
    }

    protected static async Task<string?> ProblemCodeAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return document.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }
}
