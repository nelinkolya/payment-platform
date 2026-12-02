using System.Net.Http.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Payment.Application.Mandates;
using Payment.Application.Persistence;
using Payment.Application.Schedules;
using Payment.Domain.Payments;
using Payment.TestInfrastructure;

namespace Payment.ConcurrencyTests;

/// <summary>
/// Scheduled debits under concurrency (ADR 0016): a debit is a balance-changing path, so it races with the
/// operator's payments, with mandate revocation and with another run of the job.
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class ConcurrentDebitTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    private const int Rounds = 5;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly DateOnly FirstDate = new(2027, 1, 15);
    private static readonly DateTimeOffset OnFirstDueDate = new(2027, 1, 15, 15, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.Zero));

    protected override TimeProvider Time => _clock;

    /// <summary>
    /// The operator's revocation is stopped right before it writes, after it has read the mandate under the
    /// obligation's lock; the job runs in that gap. The debit must wait for the revocation and then find no active
    /// mandate. Without the lock on the debit's side it would read the mandate as still active and debit the
    /// customer after they withdrew their permission.
    /// </summary>
    [Fact]
    public async Task A_debit_waits_for_a_revocation_in_progress_and_then_takes_nothing()
    {
        var (obligationId, mandate) = await ScheduleWithMandateAsync();
        _clock.SetUtcNow(OnFirstDueDate);
        IReadOnlyList<DueInstalment> due;
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            due = await scope.ServiceProvider.GetRequiredService<ScheduledDebits>().FindDueAsync(Ct);
        }

        var hold = Factory.Commands.HoldBefore(null, command =>
            command.CommandText.Contains("UPDATE [Mandates]", StringComparison.Ordinal)
        );
        var revoke = RevokeAsync(obligationId, mandateId: mandate.Id);
        await hold.Reached.Task.WaitAsync(Wait, Ct);

        await using var debitScope = Factory.Services.CreateAsyncScope();
        var debit = debitScope
            .ServiceProvider.GetRequiredService<ScheduledDebits>()
            .CollectAsync(Assert.Single(due), Ct);
        await WaitUntilAsync(async () => debit.IsCompleted || await BlockedRequestsAsync() > 0);

        hold.Release.SetResult();
        using (var revoked = await revoke.WaitAsync(Wait, Ct))
        {
            Assert.True(revoked.IsSuccessStatusCode);
        }

        Assert.Equal(CollectionOutcome.NoActiveMandate, await debit.WaitAsync(Wait, Ct));
        Assert.Equal(0, await PaymentCountAsync(obligationId));
        Assert.Equal(0m, (await ReadObligationAsync(obligationId)).ReservedAmount.Amount);
    }

    [Fact]
    public async Task Two_runs_of_the_job_at_once_debit_each_instalment_once()
    {
        // Every round's schedule is created first (they need a future first date), then the clock moves once.
        var obligations = new List<int>();
        for (var round = 0; round < Rounds; round++)
        {
            obligations.Add((await ScheduleWithMandateAsync()).ObligationId);
        }

        _clock.SetUtcNow(OnFirstDueDate);
        foreach (var obligationId in obligations)
        {
            var due = await DueOfAsync(obligationId);

            var outcomes = await Concurrently.RunAsync(4, async _ =>
            {
                await using var scope = Factory.Services.CreateAsyncScope();
                return await scope.ServiceProvider.GetRequiredService<ScheduledDebits>().CollectAsync(due, Ct);
            });

            Assert.Equal(1, outcomes.Count(o => o == CollectionOutcome.Charged));
            Assert.All(outcomes.Where(o => o != CollectionOutcome.Charged), o =>
                Assert.Equal(CollectionOutcome.NotPlanned, o)
            );
            Assert.Equal(1, await PaymentCountAsync(obligationId));
            Assert.Equal(250m, (await ReadObligationAsync(obligationId)).ReservedAmount.Amount);
        }
    }

    /// <summary>
    /// The customer pays by hand while the job debits the same due instalment. Both may go through (the customer
    /// chose to pay), but never more than is owed: the reservations stay within the outstanding amount, and the
    /// instalment is debited at most once.
    /// </summary>
    [Fact]
    public async Task A_manual_payment_and_the_debit_at_once_never_reserve_more_than_is_owed()
    {
        var obligations = new List<int>();
        for (var round = 0; round < Rounds; round++)
        {
            obligations.Add((await ScheduleWithMandateAsync(principal: 400m)).ObligationId);
        }

        _clock.SetUtcNow(OnFirstDueDate);
        foreach (var obligationId in obligations)
        {
            var due = await DueOfAsync(obligationId);

            await Concurrently.RunAsync(2, async i =>
            {
                if (i == 0)
                {
                    await using var scope = Factory.Services.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<ScheduledDebits>().CollectAsync(due, Ct);
                }
                else
                {
                    using var client = ClientFor();
                    using var response = await PostPaymentAsync(client, obligationId, 350m);
                }

                return 0;
            });

            var obligation = await ReadObligationAsync(obligationId);
            Assert.True(obligation.ReservedAmount <= obligation.OutstandingAmount, $"Obligation {obligationId}");
            await using var check = Factory.Services.CreateAsyncScope();
            var db = check.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            var live = await db
                .Payments.Where(p => p.ObligationId == obligationId && p.Status != PaymentStatus.Failed)
                .Select(p => p.Amount)
                .ToListAsync(Ct);
            Assert.Equal(obligation.ReservedAmount.Amount, live.Sum(a => a.Amount));
            Assert.True(await db.Payments.CountAsync(p => p.InstalmentId == due.InstalmentId, Ct) <= 1);
        }
    }

    private async Task<DueInstalment> DueOfAsync(int obligationId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var due = await scope.ServiceProvider.GetRequiredService<ScheduledDebits>().FindDueAsync(Ct);
        return Assert.Single(due, d => d.ObligationId == obligationId);
    }

    private async Task<(int ObligationId, MandateDetails Mandate)> ScheduleWithMandateAsync(decimal principal = 1000m)
    {
        var obligationId = await CreateObligationAsync(principal);
        await CreateScheduleAsync(obligationId, 4, FirstDate);
        using var created = await PostMandateAsync(obligationId, "6789");
        return (obligationId, (await created.Content.ReadFromJsonAsync<MandateDetails>(Json, Ct))!);
    }

    private async Task<int> PaymentCountAsync(int obligationId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db.Payments.CountAsync(p => p.ObligationId == obligationId, Ct);
    }

    private async Task<int> BlockedRequestsAsync()
    {
        await using var connection = new SqlConnection(SqlServer.GetConnectionString(GetType().Name));
        await connection.OpenAsync(Ct);
        await using var count = new SqlCommand(
            "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id <> 0 AND database_id = DB_ID()",
            connection
        );
        return (int)(await count.ExecuteScalarAsync(Ct))!;
    }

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
