using System.Net;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Time.Testing;
using Payment.TestInfrastructure;

namespace Payment.ConcurrencyTests;

/// <summary>
/// Payment schedules under concurrency (ADR 0014). The schedule does not move money, but a payment's success
/// changes it (early repayment trims it), so its writes race with completions. Several rounds each.
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class ConcurrentScheduleTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    private const int Rounds = 5;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly DateOnly FirstDate = new(2027, 1, 15);

    protected override TimeProvider Time { get; } =
        new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task Ten_schedule_requests_under_different_keys_create_one_schedule()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var obligationId = await CreateObligationAsync(1000m);

            var responses = await Concurrently.RunAsync(10, async _ =>
            {
                using var response = await PostScheduleAsync(obligationId, 4, FirstDate);
                return (response.StatusCode, Code: await CodeOrNullAsync(response));
            });

            Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
            Assert.All(responses.Where(r => r.StatusCode != HttpStatusCode.Created), r =>
                Assert.Equal((HttpStatusCode.Conflict, "schedule_already_exists"), r)
            );
            Assert.Equal(1, await ScheduleCountAsync(obligationId));
        }
    }

    /// <summary>
    /// Planned 750 of 1000 outstanding (instalment 4 cancelled); a 300 payment is in flight. An operator raises
    /// instalment 3 to 500 (planned 1000: fine against 1000 outstanding). The edit is stopped right before it
    /// writes, after it has read the schedule and the outstanding amount; the payment's webhook arrives in
    /// that gap. The webhook must wait for the edit (both lock the obligation), then trim the edited schedule
    /// to the 700 now outstanding. Without the edit's lock the webhook trims the old schedule first and the
    /// edit then writes over it: 1000 planned against 700 owed.
    /// </summary>
    [Fact]
    public async Task A_payment_succeeding_during_an_edit_waits_for_it_and_then_trims_the_edited_schedule()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var schedule = await CreateScheduleAsync(obligationId, 4, FirstDate);
        using (await CancelInstalmentAsync(obligationId, schedule.Instalments[3].Id)) { }
        var payment = await CreatePaymentAsync(obligationId, 300m);
        var third = schedule.Instalments[2];

        var hold = Factory.Commands.HoldBefore(null, command =>
            command.CommandText.Contains("UPDATE [ScheduledInstalments]", StringComparison.Ordinal)
        );
        var edit = PutInstalmentAsync(obligationId, third.Id, third.DueDate, 500m);
        await hold.Reached.Task.WaitAsync(Wait, Ct);

        // In the gap: the webhook either finishes (no lock on the edit's side: the bug) or waits for the lock.
        var webhook = SendWebhookAsync(payment.Id, "succeeded");
        await WaitUntilAsync(async () => webhook.IsCompleted || await BlockedRequestsAsync() > 0);

        hold.Release.SetResult();
        using var edited = await edit.WaitAsync(Wait, Ct);
        using var completed = await webhook.WaitAsync(Wait, Ct);

        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, completed.StatusCode);
        var obligation = await ReadObligationAsync(obligationId);
        var stored = await ReadScheduleAsync(obligationId);
        Assert.Equal(700m, obligation.OutstandingAmount.Amount);
        // The edit (250 + 250 + 500 = 1000) trimmed by the 300 paid: instalment 3 ends at 200.
        Assert.Equal(700m, stored.PlannedAmount.Amount);
        Assert.Equal(200m, stored.Instalments.Single(i => i.Id == third.Id).Amount.Amount);
    }

    /// <summary>
    /// 1000 outstanding, a 300 payment in flight. The schedule's creation is stopped right before it inserts,
    /// after it has read the outstanding amount; the payment's webhook arrives in that gap. With the lock the
    /// webhook waits and then trims the new schedule to 700. Without it the webhook finds no schedule to trim,
    /// and the creation then inserts 4 × 250 = 1000 planned against 700 owed.
    /// </summary>
    [Fact]
    public async Task A_payment_succeeding_while_a_schedule_is_created_waits_for_it_and_then_trims_it()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreatePaymentAsync(obligationId, 300m);

        var hold = Factory.Commands.HoldBefore(null, command =>
            command.CommandText.Contains("INSERT INTO [PaymentSchedules]", StringComparison.Ordinal)
        );
        var create = PostScheduleAsync(obligationId, 4, FirstDate);
        await hold.Reached.Task.WaitAsync(Wait, Ct);

        var webhook = SendWebhookAsync(payment.Id, "succeeded");
        await WaitUntilAsync(async () => webhook.IsCompleted || await BlockedRequestsAsync() > 0);

        hold.Release.SetResult();
        using var created = await create.WaitAsync(Wait, Ct);
        using var completed = await webhook.WaitAsync(Wait, Ct);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, completed.StatusCode);
        Assert.Equal(700m, (await ReadObligationAsync(obligationId)).OutstandingAmount.Amount);
        Assert.Equal(700m, (await ReadScheduleAsync(obligationId)).PlannedAmount.Amount);
    }

    [Fact]
    public async Task An_edit_after_a_payment_succeeded_is_checked_against_what_is_outstanding_now()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var schedule = await CreateScheduleAsync(obligationId, 4, FirstDate);
        using (await CancelInstalmentAsync(obligationId, schedule.Instalments[3].Id)) { }
        await CreateSucceededPaymentAsync(obligationId, 300m); // planned 750 → 700

        using var response = await PutInstalmentAsync(
            obligationId,
            schedule.Instalments[2].Id,
            FirstDate.AddMonths(2),
            500m
        );

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("schedule_exceeds_outstanding", await ProblemCodeAsync(response));
        Assert.Equal(700m, (await ReadScheduleAsync(obligationId)).PlannedAmount.Amount);
    }

    /// <summary>Requests in this database waiting on another session's lock.</summary>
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

    /// <summary>Waits for a state produced by work the test cannot step through (a request blocked in SQL).</summary>
    private static async Task WaitUntilAsync(Func<Task<bool>> done)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(Wait);
        while (!await done())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
        }
    }

    private static async Task<string?> CodeOrNullAsync(HttpResponseMessage response) =>
        response.IsSuccessStatusCode ? null : await ProblemCodeAsync(response);
}
