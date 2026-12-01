using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Abstractions;
using Payment.Application.Payments;
using Payment.Domain.Payments;
using Payment.TestInfrastructure;

namespace Payment.IntegrationTests.Payments;

/// <summary>
/// Cancellation end to end (ADR 0011): a client that gives up cancels a read all the way down to its SQL
/// query, but never an operation that moves money once it has started.
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class CancellationTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task A_client_that_gives_up_on_a_list_cancels_its_SQL_query()
    {
        await CreatePaymentAsync(await CreateObligationAsync(1000m), 10m);

        // Stop the list query right before it runs: it then waits for its CancellationToken (RequestAborted).
        var hold = Factory.Commands.HoldBefore(null, c =>
            c.CommandText.Contains("FROM [Payments]", StringComparison.Ordinal)
            && c.CommandText.Contains("OFFSET", StringComparison.Ordinal)
        );
        using var giveUp = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var client = ClientFor();
        var request = client.GetAsync("/api/payments?pageSize=5", giveUp.Token);
        await hold.Reached.Task.WaitAsync(Wait, Ct);

        try
        {
            await giveUp.CancelAsync(); // the user typed a new search, or left the page

            // ASP.NET Core's RequestAborted → the endpoint's CancellationToken → EF Core → SqlClient: the query
            // is cancelled, not left running for a response nobody will read.
            await WaitUntilAsync(() =>
                Factory.Commands.Canceled.Any(c => c.Contains("FROM [Payments]", StringComparison.Ordinal))
            );
        }
        finally
        {
            // If the token never fires (a regression), release the query so the test fails instead of hanging.
            hold.Release.TrySetResult();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(Wait, Ct));
    }

    [Fact]
    public async Task Cancelling_the_create_request_does_not_cancel_the_payment()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var held = Provider.HoldNextSubmission();
        var key = Guid.NewGuid().ToString();
        using var giveUp = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var client = ClientFor();
        var create = SendPaymentRequestAsync(client, key, obligationId, 300m, "USD", giveUp.Token);

        // Committed and at the provider: the money is on its way. Now the client gives up.
        var paymentId = await held.Arrived.Task.WaitAsync(Wait, Ct);
        await giveUp.CancelAsync();

        // The server carries on (the inline dispatch is not tied to the request): the provider's answer is still
        // recorded. TestServer completes the abandoned call only once the server is done, so answer first.
        held.Answer.SetResult(new ProviderSubmission.Accepted(FakePaymentProvider.ProviderIdFor(paymentId)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => create.WaitAsync(Wait, Ct));
        await WaitUntilAsync(async () => await StatusOfAsync(paymentId) == PaymentStatus.Processing);
        Assert.Equal(Payment.Domain.Money.FromDecimal(300m), (await ReadObligationAsync(obligationId)).ReservedAmount);

        // The client's retry with the same key gets the payment, not a second one.
        using var retry = await PostPaymentWithKeyAsync(client, key, obligationId, 300m);
        Assert.True(retry.StatusCode is HttpStatusCode.Created or HttpStatusCode.Accepted, retry.StatusCode.ToString());
        Assert.Equal(paymentId, (await retry.Content.ReadFromJsonAsync<PaymentDetails>(Json, Ct))!.Id);
        Assert.Single(Provider.Submissions, s => s.PaymentId == paymentId);
    }

    private async Task<PaymentStatus> StatusOfAsync(Guid paymentId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
        return await db.Payments.Where(p => p.Id == paymentId).Select(p => p.Status).SingleAsync(Ct);
    }

    /// <summary>Waits for a state produced by work the test cannot await (a server request it abandoned).</summary>
    private static Task WaitUntilAsync(Func<bool> done) => WaitUntilAsync(() => Task.FromResult(done()));

    private static async Task WaitUntilAsync(Func<Task<bool>> done)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(Wait);
        while (!await done())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
        }
    }
}
