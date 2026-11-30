using System.Net;
using System.Net.Http.Json;
using Payment.Application.Common;
using Payment.Application.Payments;
using Payment.Domain;
using Payment.Domain.Payments;
using Payment.TestInfrastructure;

namespace Payment.IntegrationTests.Payments;

/// <summary>Validation, identity (spec §5) and partner isolation.</summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class PaymentRequestRulesTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    [Theory]
    [InlineData("10.005", "USD", "amount")]
    [InlineData("10.000", "USD", "amount")]
    [InlineData("0", "USD", "amount")]
    [InlineData("-5", "USD", "amount")]
    [InlineData("10", "EUR", "currency")]
    [InlineData("10", "usd", "currency")]
    public async Task Invalid_request_is_400_and_nothing_is_reserved(string amount, string currency, string field)
    {
        var obligationId = await CreateObligationAsync(1000m);
        using var client = ClientFor();

        using var response = await PostPaymentAsync(
            client,
            obligationId,
            decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture),
            currency
        );

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("validation_failed", await ProblemCodeAsync(response));
        Assert.Contains($"\"{field}\"", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(Money.Zero, (await ReadObligationAsync(obligationId)).ReservedAmount);
        Assert.Empty(Provider.Submissions);
    }

    [Fact]
    public async Task Malformed_json_and_unparsable_query_values_are_400_with_a_code()
    {
        using var client = ClientFor();
        using var body = new StringContent(
            "{\"obligationId\":1,\"amount\":01.00,\"currency\":\"USD\"}",
            System.Text.Encoding.UTF8,
            "application/json"
        );

        using var malformed = await client.PostAsync(new Uri("/api/payments", UriKind.Relative), body, Ct);
        using var badStatus = await client.GetAsync(new Uri("/api/payments?status=Nope", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Equal("validation_failed", await ProblemCodeAsync(malformed));
        Assert.Equal(HttpStatusCode.BadRequest, badStatus.StatusCode);
        Assert.Equal("validation_failed", await ProblemCodeAsync(badStatus));
    }

    [Fact]
    public async Task Amounts_near_the_decimal_19_2_limit_are_reserved_without_overflow()
    {
        // Above decimal(18,2), the default for an untyped decimal SQL parameter.
        var obligationId = await CreateObligationAsync(20_000_000_000_000_000.00m);
        using var client = ClientFor();

        using var response = await PostPaymentAsync(client, obligationId, 15_000_000_000_000_000.55m);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(
            Money.FromDecimal(15_000_000_000_000_000.55m),
            (await ReadObligationAsync(obligationId)).ReservedAmount
        );
    }

    [Fact]
    public async Task Amount_above_available_is_409_and_counts_existing_reservations()
    {
        var obligationId = await CreateObligationAsync(1000m);
        await CreatePaymentAsync(obligationId, 900m);
        using var client = ClientFor();

        using var tooMuch = await PostPaymentAsync(client, obligationId, 100.01m);
        using var exact = await PostPaymentAsync(client, obligationId, 100m);

        Assert.Equal(HttpStatusCode.Conflict, tooMuch.StatusCode);
        Assert.Equal("insufficient_available_amount", await ProblemCodeAsync(tooMuch));
        Assert.Equal(HttpStatusCode.Created, exact.StatusCode);
        Assert.Equal(Money.FromDecimal(1000m), (await ReadObligationAsync(obligationId)).ReservedAmount);
    }

    [Theory]
    [InlineData(null, "alice", HttpStatusCode.Unauthorized, "partner_required")]
    [InlineData("nobody", "alice", HttpStatusCode.Unauthorized, "unknown_partner")]
    [InlineData("acme", "carol", HttpStatusCode.Forbidden, "operator_not_in_partner")]
    [InlineData("acme", null, HttpStatusCode.Unauthorized, "operator_required")]
    public async Task Creating_a_payment_requires_a_known_partner_and_one_of_its_operators(
        string? partner,
        string? @operator,
        HttpStatusCode expected,
        string code
    )
    {
        var obligationId = await CreateObligationAsync(1000m);
        using var client = ClientFor(partner, @operator);

        using var response = await PostPaymentAsync(client, obligationId, 10m);

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(code, await ProblemCodeAsync(response));
        Assert.Equal(Money.Zero, (await ReadObligationAsync(obligationId)).ReservedAmount);
    }

    [Fact]
    public async Task Partner_header_is_case_insensitive_and_reads_need_no_operator()
    {
        using var client = ClientFor("ACME", @operator: null);

        using var response = await client.GetAsync(new Uri("/api/payments", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Another_partners_obligation_and_payment_are_404()
    {
        var acmeObligation = await CreateObligationAsync(1000m);
        var acmePayment = await CreatePaymentAsync(acmeObligation, 10m);
        using var globex = ClientFor("globex", "carol");

        using var pay = await PostPaymentAsync(globex, acmeObligation, 10m);
        using var read = await globex.GetAsync(new Uri($"/api/payments/{acmePayment.Id}", UriKind.Relative), Ct);
        using var obligation = await globex.GetAsync(
            new Uri($"/api/obligations/{acmeObligation}", UriKind.Relative),
            Ct
        );
        var list = await globex.GetFromJsonAsync<PagedResult<PaymentDetails>>("/api/payments?pageSize=100", Json, Ct);

        Assert.Equal(HttpStatusCode.NotFound, pay.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, obligation.StatusCode);
        Assert.DoesNotContain(list!.Items, p => p.Id == acmePayment.Id);
    }

    [Fact]
    public async Task List_filters_by_status_and_pages_newest_first()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var first = await CreatePaymentAsync(obligationId, 1m);
        var second = await CreatePaymentAsync(obligationId, 2m);
        var third = await CreatePaymentAsync(obligationId, 3m);
        using var declined = await SendWebhookAsync(second.Id, "declined", "insufficient_funds");
        using var client = ClientFor();

        var failed = await client.GetFromJsonAsync<PagedResult<PaymentDetails>>(
            "/api/payments?status=Failed&pageSize=100",
            Json,
            Ct
        );
        var page1 = await client.GetFromJsonAsync<PagedResult<PaymentDetails>>(
            "/api/payments?page=1&pageSize=2",
            Json,
            Ct
        );
        var page2 = await client.GetFromJsonAsync<PagedResult<PaymentDetails>>(
            "/api/payments?page=2&pageSize=2",
            Json,
            Ct
        );

        Assert.Contains(failed!.Items, p => p.Id == second.Id);
        Assert.All(failed.Items, p => Assert.Equal(PaymentStatus.Failed, p.Status));

        Assert.Equal(2, page1!.Items.Count);
        Assert.Equal(third.Id, page1.Items[0].Id);
        Assert.Equal(second.Id, page1.Items[1].Id);
        Assert.Contains(page2!.Items, p => p.Id == first.Id);
        Assert.True(page1.TotalCount >= 3);
    }
}
