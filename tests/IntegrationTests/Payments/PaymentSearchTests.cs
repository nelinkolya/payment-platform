using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Common;
using Payment.Application.Payments;
using Payment.Application.Persistence;
using Payment.TestInfrastructure;

namespace Payment.IntegrationTests.Payments;

/// <summary>GET /api/payments?search=: a transaction number, a whole obligation reference, or a customer name fragment.</summary>
[Collection(SqlServerTestGroup.Name)]
public class PaymentSearchTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    private const int MariaLopez = 2;
    private const int DavidKim = 3;
    private const int GlobexPartnerId = 2;
    private const int GlobexCustomerId = 4; // Sarah Thompson

    [Fact]
    public async Task A_name_fragment_finds_that_customers_payments_case_insensitively()
    {
        var maria = await CreatePaymentAsync(await CreateObligationAsync(1000m, customerId: MariaLopez), 10m);
        await CreatePaymentAsync(await CreateObligationAsync(1000m, customerId: DavidKim), 20m);

        var found = await SearchAsync("lOPe");

        Assert.Contains(found.Items, p => p.Id == maria.Id);
        Assert.All(found.Items, p => Assert.Equal("Maria Lopez", p.CustomerName));
        Assert.Equal(found.Items.Count, found.TotalCount);
    }

    [Fact]
    public async Task A_transaction_number_finds_exactly_that_payment()
    {
        var obligationId = await CreateObligationAsync(1000m, customerId: DavidKim);
        var payment = await CreatePaymentAsync(obligationId, 30m);
        await CreatePaymentAsync(obligationId, 31m);

        var byOurId = await SearchAsync(payment.Id.ToString());
        var byProviderId = await SearchAsync(payment.ProviderPaymentId!);

        Assert.Equal(payment.Id, Assert.Single(byOurId.Items).Id);
        Assert.Equal(payment.Id, Assert.Single(byProviderId.Items).Id);
    }

    [Fact]
    public async Task An_obligation_reference_finds_that_obligations_payments_case_insensitively()
    {
        var obligationId = await CreateObligationAsync(1000m, customerId: DavidKim);
        var first = await CreatePaymentAsync(obligationId, 32m);
        var second = await CreatePaymentAsync(obligationId, 33m);
        // The same customer's other obligation: not part of the answer.
        await CreatePaymentAsync(await CreateObligationAsync(1000m, customerId: DavidKim), 34m);
        var reference = (await ReadObligationAsync(obligationId)).Reference;

        var found = await SearchAsync(reference.ToLowerInvariant());

        Assert.Equal([first.Id, second.Id], found.Items.Select(p => p.Id).Order());
        Assert.Equal(2, found.TotalCount);
        Assert.All(found.Items, p => Assert.Equal(reference, p.ObligationReference));
    }

    [Fact]
    public async Task An_obligation_reference_is_matched_whole()
    {
        var obligationId = await CreateObligationAsync(1000m, customerId: DavidKim);
        await CreatePaymentAsync(obligationId, 35m);
        var reference = (await ReadObligationAsync(obligationId)).Reference;

        // A part of a reference is no reference (and no customer name): nothing.
        Assert.Empty((await SearchAsync(reference[..^2])).Items);
    }

    [Fact]
    public async Task Each_partner_finds_only_its_own_obligation_under_a_shared_reference()
    {
        // References are unique per partner, not globally: Globex may use the same one as Acme.
        var acmeObligation = await CreateObligationAsync(1000m, customerId: DavidKim);
        var reference = (await ReadObligationAsync(acmeObligation)).Reference;
        var globexObligation = await CreateObligationAsync(
            1000m,
            partnerId: GlobexPartnerId,
            customerId: GlobexCustomerId
        );
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            await scope
                .ServiceProvider.GetRequiredService<PaymentsDbContext>()
                .Obligations.Where(o => o.Id == globexObligation)
                .ExecuteUpdateAsync(o => o.SetProperty(x => x.Reference, reference), Ct);
        }

        var acmePayment = await CreatePaymentAsync(acmeObligation, 36m);
        using var globex = ClientFor("globex", "carol");
        using var posted = await PostPaymentAsync(globex, globexObligation, 37m);
        Assert.Equal(HttpStatusCode.Created, posted.StatusCode);
        var globexPayment = (await posted.Content.ReadFromJsonAsync<PaymentDetails>(Json, Ct))!;

        var acmeFound = await SearchAsync(reference);
        var globexFound = await globex.GetFromJsonAsync<PagedResult<PaymentDetails>>(
            $"/api/payments?search={Uri.EscapeDataString(reference)}",
            Json,
            Ct
        );

        Assert.Equal(acmePayment.Id, Assert.Single(acmeFound.Items).Id);
        Assert.Equal(globexPayment.Id, Assert.Single(globexFound!.Items).Id);
    }

    [Theory]
    [InlineData("%")]
    [InlineData("_")]
    [InlineData("[a-z]")]
    public async Task Like_wildcards_typed_by_the_user_are_taken_literally(string search)
    {
        await CreatePaymentAsync(await CreateObligationAsync(1000m, customerId: MariaLopez), 40m);

        Assert.Empty((await SearchAsync(search)).Items); // no customer name contains these characters
    }

    [Fact]
    public async Task Search_combines_with_the_status_filter_and_stays_within_the_partner()
    {
        var obligationId = await CreateObligationAsync(1000m, customerId: MariaLopez);
        var succeeded = await CreateSucceededPaymentAsync(obligationId, 50m);
        await CreatePaymentAsync(obligationId, 51m); // Processing

        var onlySucceeded = await SearchAsync("Maria", status: "Succeeded");
        Assert.Contains(onlySucceeded.Items, p => p.Id == succeeded.Id);
        Assert.All(onlySucceeded.Items, p => Assert.Equal(Payment.Domain.Payments.PaymentStatus.Succeeded, p.Status));

        using var globex = ClientFor("globex", "carol");
        var foreign = await globex.GetFromJsonAsync<PagedResult<PaymentDetails>>(
            "/api/payments?search=Maria",
            Json,
            Ct
        );
        Assert.Empty(foreign!.Items);
    }

    [Fact]
    public async Task An_over_long_search_is_a_validation_error()
    {
        using var client = ClientFor();
        using var response = await client.GetAsync($"/api/payments?search={new string('a', 101)}", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("validation_failed", await ProblemCodeAsync(response));
    }

    private async Task<PagedResult<PaymentDetails>> SearchAsync(string search, string? status = null)
    {
        using var client = ClientFor();
        var url =
            $"/api/payments?pageSize=100&search={Uri.EscapeDataString(search)}"
            + (status is null ? "" : $"&status={status}");
        return (await client.GetFromJsonAsync<PagedResult<PaymentDetails>>(url, Json, Ct))!;
    }
}

/// <summary>
/// The same search behaviour through the other query shape: with the threshold at 0 every name search counts as
/// "common" and walks the payments with the customer subquery inside SQL (docs/scenarios/large-lists.md).
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class PaymentSearchCommonTermTests(SqlServerFixture sqlServer) : PaymentSearchTests(sqlServer)
{
    protected override IReadOnlyDictionary<string, string?> Settings =>
        new Dictionary<string, string?> { ["Search:SelectiveCustomers"] = "0" };
}
