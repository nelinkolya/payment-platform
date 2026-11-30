using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Payment.Application.Abstractions;
using Payment.Domain;

namespace Payment.Infrastructure.Provider;

public sealed class ProviderOptions
{
    public const string SectionName = "Provider";

    /// <summary>Base URL of MockPaymentProvider, e.g. http://localhost:5090.</summary>
    public Uri BaseUrl { get; set; } = new("http://localhost:5090");

    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// HTTP client for MockPaymentProvider. Phase 1: one attempt, no retries, no circuit breaker (phase 4).
/// </summary>
internal sealed class MockProviderClient(HttpClient http) : IPaymentProviderClient
{
    public async Task<ProviderSubmission> SubmitAsync(Guid paymentId, Money amount, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.PostAsJsonAsync(
                new Uri("payments", UriKind.Relative),
                new SubmitRequest(paymentId.ToString(), amount.Amount, Money.Currency),
                cancellationToken
            );
        }
        catch (HttpRequestException ex)
        {
            throw new ProviderUnavailableException($"Provider unreachable: {ex.Message}", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ProviderUnavailableException("Provider did not answer in time.", ex);
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
            {
                SubmitResponse? body;
                try
                {
                    body = await response.Content.ReadFromJsonAsync<SubmitResponse>(cancellationToken);
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException)
                {
                    // 2xx but unreadable: the provider may well have accepted it, so this is no definite answer.
                    throw new ProviderUnavailableException("Provider returned an unreadable body.", ex);
                }

                return string.IsNullOrEmpty(body?.Id)
                    ? throw new ProviderUnavailableException("Provider returned no payment id.")
                    : new ProviderSubmission.Accepted(body.Id);
            }

            // 4xx: the provider refused the request, so no money moved. 408/429 and 5xx: no definite answer.
            var status = (int)response.StatusCode;
            if (
                status is >= 400 and < 500
                && response.StatusCode is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests)
            )
            {
                return new ProviderSubmission.Rejected(
                    string.Create(CultureInfo.InvariantCulture, $"provider_rejected_{status}")
                );
            }

            throw new ProviderUnavailableException(
                string.Create(CultureInfo.InvariantCulture, $"Provider returned {status}.")
            );
        }
    }

    private sealed record SubmitRequest(string MerchantReference, decimal Amount, string Currency);

    private sealed record SubmitResponse(string Id, string Status);
}
