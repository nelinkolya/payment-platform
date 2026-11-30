using System.Net;
using System.Net.Http.Json;
using MockPaymentProvider.Payments;
using Payment.TestInfrastructure;

namespace Payment.ProviderTests;

/// <summary>The provider side of idempotency: a repeat with the same key never charges twice.</summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class ProviderIdempotencyTests(SqlServerFixture sqlServer) : IAsyncLifetime
{
    private ProviderHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        _host = new ProviderHost(sqlServer.GetConnectionString(nameof(ProviderIdempotencyTests)));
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
    public async Task Same_key_returns_the_same_payment()
    {
        var reference = Guid.NewGuid().ToString();

        using var first = await SubmitAsync(reference, 25m, key: reference);
        using var second = await SubmitAsync(reference, 25m, key: reference);

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        Assert.True(second.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal((await IdOf(first)), (await IdOf(second)));
        Assert.Single(await LookupAsync(reference));
    }

    [Fact]
    public async Task Concurrent_requests_with_one_key_create_one_payment()
    {
        var reference = Guid.NewGuid().ToString();

        var ids = await Concurrently.RunAsync(10, async _ =>
        {
            using var response = await SubmitAsync(reference, 25m, key: reference);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            return await IdOf(response);
        });

        Assert.Single(ids.Distinct());
        Assert.Single(await LookupAsync(reference));
    }

    [Fact]
    public async Task Same_key_for_a_different_payment_is_409()
    {
        var reference = Guid.NewGuid().ToString();
        using var first = await SubmitAsync(reference, 25m, key: reference);

        using var different = await SubmitAsync(reference, 26m, key: reference);

        Assert.Equal(HttpStatusCode.Conflict, different.StatusCode);
    }

    [Fact]
    public async Task Without_a_key_every_request_is_a_new_payment()
    {
        var reference = Guid.NewGuid().ToString();

        using var first = await SubmitAsync(reference, 25m, key: null);
        using var second = await SubmitAsync(reference, 25m, key: null);

        Assert.Equal(2, (await LookupAsync(reference)).Count);
    }

    private async Task<HttpResponseMessage> SubmitAsync(string reference, decimal amount, string? key)
    {
        using var client = _host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/payments")
        {
            Content = JsonContent.Create(
                new
                {
                    merchantReference = reference,
                    amount,
                    currency = "USD",
                }
            ),
        };
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        return await client.SendAsync(request, Ct);
    }

    private static async Task<string> IdOf(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<ProviderPaymentResponse>(ProviderHost.Json, Ct))!.Id;

    private async Task<List<ProviderPaymentResponse>> LookupAsync(string reference)
    {
        using var client = _host.CreateClient();
        return (
            await client.GetFromJsonAsync<List<ProviderPaymentResponse>>(
                $"/payments?merchantReference={reference}",
                ProviderHost.Json,
                Ct
            )
        )!;
    }
}
