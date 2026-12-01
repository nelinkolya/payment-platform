using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Http.Resilience;
using Payment.Application.Abstractions;
using Payment.Domain;
using Polly;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace Payment.Application.Provider;

public sealed class ProviderOptions
{
    public const string SectionName = "Provider";

    /// <summary>Base URL of MockPaymentProvider, e.g. http://localhost:5090.</summary>
    public Uri BaseUrl { get; set; } = new("http://localhost:5090");

    public ProviderResilienceOptions Resilience { get; set; } = new();
}

/// <summary>The resilience pipeline around every provider call (ADR 0005).</summary>
public sealed class ProviderResilienceOptions
{
    /// <summary>Upper bound for the whole call, all retries included.</summary>
    public TimeSpan TotalTimeout { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>One attempt; a hung provider is abandoned after this and retried.</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(3);

    public int MaxRetryAttempts { get; set; } = 3;

    /// <summary>First retry delay; doubles each time (exponential), with jitter.</summary>
    public TimeSpan BaseDelay { get; set; } = TimeSpan.FromMilliseconds(200);

    public TimeSpan MaxDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Open the circuit when at least this share of attempts fails...</summary>
    public double FailureRatio { get; set; } = 0.5;

    /// <summary>...over at least this many attempts...</summary>
    public int MinimumThroughput { get; set; } = 10;

    /// <summary>...within this window.</summary>
    public TimeSpan SamplingDuration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long the circuit stays open before letting a trial call through.</summary>
    public TimeSpan BreakDuration { get; set; } = TimeSpan.FromSeconds(15);
}

/// <summary>
/// HTTP client for MockPaymentProvider. Retries, timeouts and the circuit breaker live in the resilience
/// pipeline configured in DependencyInjection (ADR 0005); this class turns the final outcome into a
/// definite answer or <see cref="ProviderUnavailableException"/>.
/// </summary>
/// <remarks>
/// Every attempt of one submission carries the same <c>Idempotency-Key</c> (our payment id), which is what
/// makes retrying a POST safe: if an attempt charged the customer but its response was lost, the retry gets
/// that same provider payment back instead of a second charge.
/// </remarks>
internal sealed class MockProviderClient(HttpClient http) : IPaymentProviderClient
{
    public const string IdempotencyKeyHeader = "Idempotency-Key";

    /// <summary>
    /// Set by the retry strategy when an attempt of this call ended without a definite answer (timeout,
    /// network error, 408/429/5xx). After that, a later refusal no longer proves that nothing was charged.
    /// </summary>
    public static readonly ResiliencePropertyKey<bool> HadAmbiguousAttempt = new("provider.had-ambiguous-attempt");

    public Task<ProviderSubmission> SubmitAsync(
        Guid paymentId,
        Money amount,
        PaymentRouting routing,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(routing);
        return PostAsync(
            new Uri("payments", UriKind.Relative),
            paymentId,
            new SubmitRequest(
                paymentId.ToString(),
                amount.Amount,
                Money.Currency,
                routing.ProviderMandateId,
                routing.Faster ? "faster" : null
            ),
            cancellationToken,
            // A refused debit says why (mandate_revoked): the reason the operator sees on the payment.
            refusalCodeFromBody: routing.ProviderMandateId is not null
        );
    }

    /// <summary>
    /// A direct-debit mandate (ADR 0015). The same definite-answer rules as a submission, and the same key on
    /// every attempt (our mandate id), so a lost answer never leaves two mandates at the provider.
    /// </summary>
    public Task<ProviderSubmission> RegisterMandateAsync(
        Guid mandateId,
        string accountLast4,
        CancellationToken cancellationToken
    ) =>
        PostAsync(
            new Uri("mandates", UriKind.Relative),
            mandateId,
            new MandateRequest(mandateId.ToString(), accountLast4),
            cancellationToken,
            refusalCodeFromBody: true
        );

    /// <summary>
    /// Revocation is idempotent at the provider, so no key is needed. 200 is done; 404 means there is nothing
    /// to revoke (a definite answer too); anything else is no answer.
    /// </summary>
    public async Task<ProviderSubmission> RevokeMandateAsync(
        string providerMandateId,
        CancellationToken cancellationToken
    )
    {
        try
        {
            using var response = await http.PostAsync(
                new Uri($"mandates/{Uri.EscapeDataString(providerMandateId)}/revoke", UriKind.Relative),
                content: null,
                cancellationToken
            );
            if (response.IsSuccessStatusCode)
            {
                return new ProviderSubmission.Accepted(providerMandateId);
            }

            return response.StatusCode == HttpStatusCode.NotFound
                ? new ProviderSubmission.Rejected("mandate_not_found")
                : throw new ProviderUnavailableException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Provider returned {(int)response.StatusCode} for a revocation."
                    )
                );
        }
        catch (Exception ex)
            when (ex
                    is HttpRequestException
                        or BrokenCircuitException
                        or TimeoutRejectedException
                        or TaskCanceledException
                && !cancellationToken.IsCancellationRequested
            )
        {
            throw new ProviderUnavailableException($"Provider revocation failed: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// A full refund (ADR 0009). The same definite-answer rules as a submission: 202 is accepted, a 4xx other than
    /// 408/409/429 (and without an earlier ambiguous attempt) is a refusal, anything else is no answer. A 409
    /// (already refunded under another key, or this key still in use) is no answer: reconciliation looks it up.
    /// </summary>
    public Task<ProviderSubmission> RefundAsync(
        Guid refundId,
        string providerPaymentId,
        Money amount,
        CancellationToken cancellationToken
    ) =>
        PostAsync(
            new Uri($"payments/{Uri.EscapeDataString(providerPaymentId)}/refund", UriKind.Relative),
            refundId,
            Charge(refundId, amount),
            cancellationToken
        );

    private static SubmitRequest Charge(Guid id, Money amount) => new(id.ToString(), amount.Amount, Money.Currency);

    /// <summary>
    /// POSTs <paramref name="body"/> with <c>Idempotency-Key = id</c> on every attempt.
    /// </summary>
    private async Task<ProviderSubmission> PostAsync(
        Uri path,
        Guid id,
        object body,
        CancellationToken cancellationToken,
        bool refusalCodeFromBody = false
    )
    {
        HttpResponseMessage response;
        var context = ResilienceContextPool.Shared.Get(cancellationToken);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path)
            {
                // Buffered, not a streaming JsonContent: the retry pipeline may send this request several
                // times, and an attempt aborted by a timeout must not leave the body unreadable for the next.
                Content = new StringContent(
                    JsonSerializer.Serialize(body, body.GetType(), JsonSerializerOptions.Web),
                    Encoding.UTF8,
                    "application/json"
                ),
            };
            request.Headers.Add(IdempotencyKeyHeader, id.ToString());
            request.SetResilienceContext(context); // the retry strategy records ambiguous attempts on it
            response = await http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new ProviderUnavailableException($"Provider unreachable: {ex.Message}", ex);
        }
        catch (BrokenCircuitException ex)
        {
            // The circuit opened, possibly after earlier attempts of this very call: no definite answer.
            throw new ProviderUnavailableException("Provider circuit is open.", ex);
        }
        catch (TimeoutRejectedException ex)
        {
            throw new ProviderUnavailableException("Provider did not answer in time.", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ProviderUnavailableException("Provider did not answer in time.", ex);
        }

        var hadAmbiguousAttempt = context.Properties.GetValue(HadAmbiguousAttempt, false);
        ResilienceContextPool.Shared.Return(context);

        using (response)
        {
            if (response.IsSuccessStatusCode)
            {
                SubmitResponse? answer;
                try
                {
                    answer = await response.Content.ReadFromJsonAsync<SubmitResponse>(cancellationToken);
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException)
                {
                    // 2xx but unreadable: the provider may well have accepted it, so this is no definite answer.
                    throw new ProviderUnavailableException("Provider returned an unreadable body.", ex);
                }

                return string.IsNullOrEmpty(answer?.Id)
                    ? throw new ProviderUnavailableException("Provider returned no id.")
                    : new ProviderSubmission.Accepted(answer.Id);
            }

            // A 4xx is a definite refusal (no money moved) only if it is the whole story:
            // - not 408/429 (no answer yet) and not 409 (the key is already in use: a payment exists or is
            //   being created under it);
            // - and no earlier attempt of this call was ambiguous: that attempt may have charged, and a later
            //   refusal does not undo it.
            var status = (int)response.StatusCode;
            if (
                status is >= 400 and < 500
                && response.StatusCode
                    is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or HttpStatusCode.Conflict)
                && !hadAmbiguousAttempt
            )
            {
                // For mandates the provider's own code (e.g. account_rejected) is what the operator needs to see.
                var code = refusalCodeFromBody ? await ProblemCodeAsync(response, cancellationToken) : null;
                return new ProviderSubmission.Rejected(
                    code ?? string.Create(CultureInfo.InvariantCulture, $"provider_rejected_{status}")
                );
            }

            throw new ProviderUnavailableException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Provider returned {status}{(hadAmbiguousAttempt ? " after an ambiguous attempt" : "")}."
                )
            );
        }
    }

    public Task<IReadOnlyList<ProviderCharge>> LookupAsync(Guid paymentId, CancellationToken cancellationToken) =>
        LookupAsync(new Uri($"payments?merchantReference={paymentId}", UriKind.Relative), cancellationToken);

    public async Task<IReadOnlyList<string>> LookupMandatesAsync(Guid mandateId, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.GetAsync(
                new Uri($"mandates?merchantReference={mandateId}", UriKind.Relative),
                cancellationToken
            );
            if (!response.IsSuccessStatusCode)
            {
                throw new ProviderUnavailableException(
                    string.Create(CultureInfo.InvariantCulture, $"Provider lookup returned {(int)response.StatusCode}.")
                );
            }

            var found = await response.Content.ReadFromJsonAsync<List<MandateLookup>>(LookupJson, cancellationToken)
                ?? [];
            return found.OrderBy(m => m.CreatedAt).Select(m => m.Id).ToList();
        }
        catch (Exception ex)
            when (ex
                    is HttpRequestException
                        or BrokenCircuitException
                        or TimeoutRejectedException
                        or TaskCanceledException
                        or System.Text.Json.JsonException
                        or NotSupportedException
                && !cancellationToken.IsCancellationRequested
            )
        {
            throw new ProviderUnavailableException($"Provider mandate lookup failed: {ex.Message}", ex);
        }
    }

    private sealed record MandateLookup(string Id, DateTimeOffset CreatedAt);

    private static async Task<string?> ProblemCodeAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken
    )
    {
        try
        {
            using var document = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken),
                cancellationToken: cancellationToken
            );
            return document.RootElement.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String
                ? code.GetString()
                : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    public Task<IReadOnlyList<ProviderCharge>> LookupRefundsAsync(Guid refundId, CancellationToken cancellationToken) =>
        LookupAsync(new Uri($"refunds?merchantReference={refundId}", UriKind.Relative), cancellationToken);

    private async Task<IReadOnlyList<ProviderCharge>> LookupAsync(Uri path, CancellationToken cancellationToken)
    {
        // A GET: safe to retry, so the same resilience pipeline applies as is.
        try
        {
            using var response = await http.GetAsync(path, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new ProviderUnavailableException(
                    string.Create(CultureInfo.InvariantCulture, $"Provider lookup returned {(int)response.StatusCode}.")
                );
            }

            var charges = await response.Content.ReadFromJsonAsync<List<LookupResponse>>(LookupJson, cancellationToken)
                ?? [];
            return charges
                .Select(c => new ProviderCharge(c.Id, c.Status, c.DeclineReason, c.CreatedAt))
                .OrderBy(c => c.CreatedAt)
                .ToList();
        }
        catch (Exception ex)
            when (ex
                    is HttpRequestException
                        or BrokenCircuitException
                        or TimeoutRejectedException
                        or TaskCanceledException
                        or System.Text.Json.JsonException
                        or NotSupportedException
                && !cancellationToken.IsCancellationRequested
            )
        {
            throw new ProviderUnavailableException($"Provider lookup failed: {ex.Message}", ex);
        }
    }

    private static readonly JsonSerializerOptions LookupJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private sealed record LookupResponse(
        string Id,
        ProviderChargeState Status,
        string? DeclineReason,
        DateTimeOffset CreatedAt
    );

    private sealed record SubmitRequest(
        string MerchantReference,
        decimal Amount,
        string Currency,
        string? MandateId = null,
        string? Route = null
    );

    private sealed record MandateRequest(string MerchantReference, string AccountLast4);

    private sealed record SubmitResponse(string Id, string Status);
}
