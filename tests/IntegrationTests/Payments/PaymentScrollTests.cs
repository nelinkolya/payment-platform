using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Common;
using Payment.Application.Payments;
using Payment.Infrastructure.Persistence;
using Payment.TestInfrastructure;

namespace Payment.IntegrationTests.Payments;

/// <summary>GET /api/payments/scroll: keyset pagination (ADR 0012). Its own database: whole-list walks.</summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class PaymentScrollTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    [Fact]
    public async Task Walking_the_cursors_visits_every_payment_once_in_the_paged_order_even_with_equal_timestamps()
    {
        var obligationId = await CreateObligationAsync(100_000m);
        for (var i = 0; i < 23; i++)
        {
            await CreatePaymentAsync(obligationId, 10m + i);
        }

        // Ties: eight payments share one CreatedAt, so only the Id tie-breaker orders them.
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            await scope
                .ServiceProvider.GetRequiredService<PaymentsDbContext>()
                .Database.ExecuteSqlAsync(
                    $"UPDATE TOP (8) dbo.Payments SET CreatedAt = '2026-12-01T12:00:00+00:00' WHERE ObligationId = {obligationId}",
                    Ct
                );
        }

        var walked = new List<Guid>();
        string? cursor = null;
        var slices = 0;
        do
        {
            var slice = await ScrollAsync($"pageSize=5{(cursor is null ? "" : $"&cursor={cursor}")}");
            walked.AddRange(slice.Items.Select(p => p.Id));
            cursor = slice.NextCursor;
            slices++;
        } while (cursor is not null && slices < 100);

        // Every numbered page, in order (the class shares its database: other tests' payments are in both).
        using var client = ClientFor();
        var expected = new List<Guid>();
        for (var page = 1; ; page++)
        {
            var paged = await client.GetFromJsonAsync<PagedResult<PaymentDetails>>(
                $"/api/payments?pageSize=50&page={page}",
                Json,
                Ct
            );
            expected.AddRange(paged!.Items.Select(p => p.Id));
            if (page * 50 >= paged.TotalCount)
            {
                break;
            }
        }

        Assert.Equal(expected, walked); // same order, nothing skipped, nothing twice
        Assert.Equal(walked.Count, walked.Distinct().Count());
        Assert.Equal((walked.Count + 4) / 5, slices); // the last slice says there is no next one
    }

    [Fact]
    public async Task Filters_apply_to_every_slice_and_stay_within_the_partner()
    {
        var obligationId = await CreateObligationAsync(10_000m, customerId: 2); // Maria Lopez
        var succeeded = new List<Guid>();
        for (var i = 0; i < 4; i++)
        {
            succeeded.Add((await CreateSucceededPaymentAsync(obligationId, 20m + i)).Id);
            await CreatePaymentAsync(obligationId, 30m + i); // Processing
        }

        var first = await ScrollAsync("status=Succeeded&search=lopez&pageSize=3");
        var second = await ScrollAsync($"status=Succeeded&search=lopez&pageSize=3&cursor={first.NextCursor}");

        Assert.Equal(succeeded.AsEnumerable().Reverse(), first.Items.Concat(second.Items).Select(p => p.Id));
        Assert.Null(second.NextCursor);

        using var globex = ClientFor("globex", "carol");
        var foreign = await globex.GetFromJsonAsync<CursorPage<PaymentDetails>>("/api/payments/scroll", Json, Ct);
        Assert.Empty(foreign!.Items);
        Assert.Null(foreign.NextCursor);
    }

    [Fact]
    public async Task A_transaction_number_search_composes_with_the_cursor()
    {
        var payment = await CreatePaymentAsync(await CreateObligationAsync(1000m), 15m);

        var found = await ScrollAsync($"search={payment.Id}");
        Assert.Equal(payment.Id, Assert.Single(found.Items).Id);
        Assert.Null(found.NextCursor);

        // After that very payment there is nothing more for this search (the UNION is filtered by the cursor too).
        var after = PaymentCursor.Encode(found.Items[0].CreatedAt, payment.Id);
        Assert.Empty((await ScrollAsync($"search={payment.Id}&cursor={after}")).Items);
        var byProvider = await ScrollAsync($"search={payment.ProviderPaymentId}&pageSize=1");
        Assert.Equal(payment.Id, Assert.Single(byProvider.Items).Id);
    }

    [Theory]
    [InlineData("not-base64!")]
    [InlineData("bm90LWEtY3Vyc29y")] // base64url of "not-a-cursor"
    public async Task A_tampered_cursor_is_a_validation_error(string cursor)
    {
        using var client = ClientFor();
        using var response = await client.GetAsync($"/api/payments/scroll?cursor={cursor}", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("validation_failed", await ProblemCodeAsync(response));
    }

    [Fact]
    public void A_cursor_round_trips()
    {
        var at = new DateTimeOffset(2026, 12, 1, 12, 0, 0, 123, TimeSpan.Zero);
        var id = Guid.CreateVersion7(at);

        Assert.Equal(new PaymentCursor(at, id), PaymentCursor.Decode(PaymentCursor.Encode(at, id)));
    }

    private async Task<CursorPage<PaymentDetails>> ScrollAsync(string query)
    {
        using var client = ClientFor();
        return (await client.GetFromJsonAsync<CursorPage<PaymentDetails>>($"/api/payments/scroll?{query}", Json, Ct))!;
    }
}
