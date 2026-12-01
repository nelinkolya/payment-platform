using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Payment.Application.Abstractions;
using Payment.Application.Idempotency;
using Payment.Application.Payments;
using Payment.Application.Refunds;
using Payment.Domain;
using Payment.Domain.Payments;
using Payment.Domain.Refunds;
using Payment.TestInfrastructure;

namespace Payment.IntegrationTests.Payments;

/// <summary>
/// Cancellation end to end (ADR 0011): a client that gives up cancels a read all the way down to SQL Server, but
/// never an operation that moves money once it has committed; before the commit, it rolls back cleanly.
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class CancellationTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    // The test does the dispatching it needs; the background worker stays out of the way.
    protected override IReadOnlyDictionary<string, string?> Settings =>
        new Dictionary<string, string?> { ["Outbox:PollInterval"] = "01:00:00" };

    private static bool IsListQuery(string sql) =>
        sql.Contains("FROM [Payments]", StringComparison.Ordinal) && sql.Contains("OFFSET", StringComparison.Ordinal);

    [Fact]
    public async Task The_requests_token_reaches_the_list_query()
    {
        await CreatePaymentAsync(await CreateObligationAsync(1000m), 10m);

        // Stop the list query right before it runs: it then waits for its own CancellationToken.
        var hold = Factory.Commands.HoldBefore(null, c => IsListQuery(c.CommandText));
        using var giveUp = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var client = ClientFor();
        var request = client.GetAsync("/api/payments?pageSize=5", giveUp.Token);
        await hold.Reached.Task.WaitAsync(Wait, Ct);

        try
        {
            await giveUp.CancelAsync(); // the user typed a new search, or left the page

            // RequestAborted → the endpoint's CancellationToken → EF Core: the command is reported cancelled.
            await WaitUntilAsync(() => Factory.Commands.Canceled.Any(IsListQuery));
        }
        finally
        {
            // If the token never fires (a regression), release the query so the test fails instead of hanging.
            hold.Release.TrySetResult();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(Wait, Ct));
    }

    [Fact]
    public async Task A_query_running_in_SQL_Server_is_stopped_there_and_not_logged_as_an_error()
    {
        await CreatePaymentAsync(await CreateObligationAsync(1000m), 10m);

        // Another session holds a schema lock on Payments: the list query really starts and waits in SQL Server.
        // (A row lock would not do: with READ_COMMITTED_SNAPSHOT readers do not wait for writers.)
        await using var blocker = new SqlConnection(SqlServer.GetConnectionString(nameof(CancellationTests)));
        await blocker.OpenAsync(Ct);
        await using var blocking = (SqlTransaction)await blocker.BeginTransactionAsync(Ct);
        await using (
            var alter = new SqlCommand("ALTER TABLE dbo.Payments ADD CancellationProbe int NULL", blocker, blocking)
        )
        {
            await alter.ExecuteNonQueryAsync(Ct);
        }

        using var giveUp = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var client = ClientFor();
        var request = client.GetAsync("/api/payments?pageSize=5", giveUp.Token);
        try
        {
            await WaitUntilAsync(async () => await BlockedByAsync(blocker, blocking) > 0); // running, waiting

            await giveUp.CancelAsync();

            // SqlClient sent an attention: SQL Server dropped the query while it was still waiting.
            await WaitUntilAsync(async () => await BlockedByAsync(blocker, blocking) == 0);
        }
        finally
        {
            await blocking.RollbackAsync(CancellationToken.None);
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(Wait, Ct));
        // SqlClient reports it as a SqlException ("Operation cancelled by user"). Still, a user typing faster than
        // the server answers is not an incident: nothing at Error level.
        Assert.DoesNotContain(Factory.Logs.Entries, e => e.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task Abandoning_a_payment_creation_after_its_commit_does_not_cancel_the_payment()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var key = Guid.NewGuid().ToString();

        // Stop right after the commit, at the dispatcher's claim of the outbox message, and abandon the request
        // there: everything from this point on must not depend on the request's token.
        var hold = Factory.Commands.HoldBefore(null, c =>
            c.CommandText.Contains("UPDATE dbo.OutboxMessages", StringComparison.Ordinal)
        );
        using var giveUp = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var client = ClientFor();
        var create = SendPaymentRequestAsync(client, key, obligationId, 300m, "USD", giveUp.Token);
        await hold.Reached.Task.WaitAsync(Wait, Ct);
        await giveUp.CancelAsync();
        hold.Release.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => create.WaitAsync(Wait, Ct));

        // The server finished the job: submitted, Processing, and the idempotent response stored.
        var payment = await SinglePaymentOfAsync(obligationId);
        await WaitUntilAsync(async () =>
            await RecordStatusAsync(IdempotencyKeys.CreatePaymentOperation, key) == IdempotencyStatus.Completed
        );
        Assert.Equal(PaymentStatus.Processing, payment.Status);
        Assert.Single(Provider.Submissions, s => s.PaymentId == payment.Id);

        // The client's retry gets exactly the stored 201 for the same payment.
        using var retry = await PostPaymentWithKeyAsync(client, key, obligationId, 300m);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.Equal(payment.Id, (await retry.Content.ReadFromJsonAsync<PaymentDetails>(Json, Ct))!.Id);
    }

    [Fact]
    public async Task Abandoning_a_refund_request_after_its_commit_does_not_cancel_the_refund()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreateSucceededPaymentAsync(obligationId, 300m);
        var key = Guid.NewGuid().ToString();

        var hold = Factory.Commands.HoldBefore(null, c =>
            c.CommandText.Contains("UPDATE dbo.OutboxMessages", StringComparison.Ordinal)
        );
        using var giveUp = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var client = ClientFor();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/payments/{payment.Id}/refund");
        request.Headers.Add("Idempotency-Key", key);
        var refunding = client.SendAsync(request, giveUp.Token);
        await hold.Reached.Task.WaitAsync(Wait, Ct);
        await giveUp.CancelAsync();
        hold.Release.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refunding.WaitAsync(Wait, Ct));

        await WaitUntilAsync(async () =>
            await RecordStatusAsync(RequestRefundHandler.Operation, key) == IdempotencyStatus.Completed
        );
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
            Assert.Equal(
                RefundStatus.Processing,
                await db.Refunds.Where(r => r.PaymentId == payment.Id).Select(r => r.Status).SingleAsync(Ct)
            );
        }

        Assert.Single(Provider.RefundSubmissions);
        using var retry = await PostRefundAsync(payment.Id, key);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
    }

    [Fact]
    public async Task Abandoning_a_payment_creation_before_its_commit_leaves_nothing_behind()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var key = Guid.NewGuid().ToString();

        // Stop at the reservation, inside the transaction: the request's token still counts here.
        var hold = Factory.Commands.HoldBefore(null, c =>
            c.CommandText.Contains("UPDATE dbo.Obligations", StringComparison.Ordinal)
        );
        using var giveUp = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var client = ClientFor();
        var create = SendPaymentRequestAsync(client, key, obligationId, 300m, "USD", giveUp.Token);
        await hold.Reached.Task.WaitAsync(Wait, Ct);
        await giveUp.CancelAsync(); // the held reservation now runs with a cancelled token and fails
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => create.WaitAsync(Wait, Ct));

        // Rolled back: no payment, no key, no reservation, nothing sent to the provider.
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
            Assert.False(await db.Payments.AnyAsync(p => p.ObligationId == obligationId, Ct));
            Assert.False(await db.IdempotencyRecords.AnyAsync(r => r.Key == key, Ct));
        }

        Assert.Equal(Money.Zero, (await ReadObligationAsync(obligationId)).ReservedAmount);
        Assert.Empty(Provider.Submissions);

        // The key was not consumed: the retry creates the payment.
        using var retry = await PostPaymentWithKeyAsync(client, key, obligationId, 300m);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
    }

    private static async Task<int> BlockedByAsync(SqlConnection blocker, SqlTransaction blocking)
    {
        await using var count = new SqlCommand(
            "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @@SPID",
            blocker,
            blocking
        );
        return (int)(await count.ExecuteScalarAsync(Ct))!;
    }

    private async Task<CustomerPayment> SinglePaymentOfAsync(int obligationId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
        CustomerPayment? payment = null;
        await WaitUntilAsync(async () =>
        {
            payment = await db.Payments.AsNoTracking().SingleOrDefaultAsync(p => p.ObligationId == obligationId, Ct);
            return payment?.Status == PaymentStatus.Processing;
        });
        return payment!;
    }

    private async Task<IdempotencyStatus?> RecordStatusAsync(string operation, string key)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
        return await db
            .IdempotencyRecords.Where(r => r.Operation == operation && r.Key == key)
            .Select(r => (IdempotencyStatus?)r.Status)
            .SingleOrDefaultAsync(Ct);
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
