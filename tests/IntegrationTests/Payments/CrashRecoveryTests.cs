using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Abstractions;
using Payment.Application.Messaging;
using Payment.Application.Payments;
using Payment.Application.Persistence;
using Payment.Application.Reconciliation;
using Payment.Domain;
using Payment.Domain.Payments;
using Payment.TestInfrastructure;

namespace Payment.IntegrationTests.Payments;

/// <summary>
/// The key scenario of phase 4 (plan §6, ADR 0008): the provider charged the customer, and the service died
/// before it saved the result. After recovery there is exactly one charge and one ledger entry.
/// </summary>
/// <remarks>
/// "Died" is <see cref="CommandGate.CrashBefore"/>: the command that would have saved the result throws, and
/// the open transaction rolls back, as SQL Server does when the connection of a killed process drops. Killing
/// the real process: ProviderTests/Extended/ProcessCrashTests (phase 8).
/// </remarks>
[Collection(SqlServerTestGroup.Name)]
public sealed class CrashRecoveryTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    protected override IReadOnlyDictionary<string, string?> Settings =>
        new Dictionary<string, string?> { ["Outbox:PollInterval"] = "01:00:00" };

    [Theory]
    [InlineData("ledger insert", "webhook redelivered")]
    [InlineData("ledger insert", "reconciliation")]
    [InlineData("commit", "webhook redelivered")]
    [InlineData("commit", "reconciliation")]
    public async Task Charged_then_crashed_while_saving_the_success_recovers_to_one_settlement(
        string crashPoint,
        string recovery
    )
    {
        var obligationId = await CreateObligationAsync(1000m);
        var payment = (await CreatePaymentAsync(obligationId, 300m)).Id; // accepted: Processing
        Provider.SetCharge(payment, ProviderChargeState.Succeeded); // the provider has taken the money

        // The success webhook arrives; the service dies while saving it: on the ledger insert, or at the very
        // commit, after every write of the transaction has run. A write committed on its own (a ledger entry
        // saved in a separate transaction, in either order) would survive the commit crash and fail this test.
        var crash =
            crashPoint == "commit"
                ? Factory.Commands.CrashAtCommit()
                : Factory.Commands.CrashBefore(c =>
                    c.CommandText.Contains("[LedgerEntries]", StringComparison.Ordinal)
                );
        using (var lost = await SendWebhookAsync(payment, "succeeded"))
        {
            Assert.True(crash.Happened.Task.IsCompleted);
            Assert.Equal(HttpStatusCode.InternalServerError, lost.StatusCode); // the provider will redeliver
        }

        // Nothing of it survived: not the status, not the balance, not even the inbox row.
        Assert.Equal(PaymentStatus.Processing, await StatusOfAsync(payment));
        Assert.Equal(0, await InboxCountAsync(payment));
        await AssertBalanceAsync(obligationId, outstanding: 1000m, reserved: 300m, ledgerEntries: 0);

        if (recovery == "webhook redelivered")
        {
            using var redelivered = await SendWebhookAsync(payment, "succeeded");
            Assert.Equal(HttpStatusCode.NoContent, redelivered.StatusCode);
        }
        else
        {
            Assert.Equal(ReconciliationOutcome.Applied, await ReconcileAsync(payment));
            // …and the provider's own redelivery, whenever it comes, is a duplicate.
            using var late = await SendWebhookAsync(payment, "succeeded");
            Assert.Equal(HttpStatusCode.NoContent, late.StatusCode);
        }

        Assert.Equal(PaymentStatus.Succeeded, await StatusOfAsync(payment));
        Assert.Equal(1, await InboxCountAsync(payment));
        await AssertBalanceAsync(obligationId, outstanding: 700m, reserved: 0m, ledgerEntries: 1);
        Assert.Single(Provider.Submissions, s => s.PaymentId == payment); // one charge at the provider
    }

    [Fact]
    public async Task Accepted_then_crashed_before_recording_it_is_never_submitted_again_once_settled()
    {
        var obligationId = await CreateObligationAsync(1000m);
        Provider.BeUnavailable();
        var payment = (await CreatePaymentAsync(obligationId, 300m)).Id; // first attempt: no answer, Unknown
        Provider.AcceptAll();
        var messageId = await OutboxMessageOfAsync(payment);

        var attemptsBefore = (await MessageStateAsync(messageId)).Attempts;

        // The retry is accepted (the provider will charge), and the process dies before saving "Processing".
        // Dead means dead: its error handler cannot schedule a retry or release the claim either.
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            var crash = Factory.Commands.CrashBefore(
                c => c.CommandText.Contains("UPDATE [p]", StringComparison.Ordinal),
                scope.ServiceProvider.GetRequiredService<PaymentsDbContext>()
            );
            await Assert.ThrowsAsync<SimulatedCrashException>(() =>
                scope.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchAsync(messageId, Ct)
            );
            Assert.True(crash.Happened.Task.IsCompleted);
        }

        // Left exactly as a crash leaves it: still claimed under the dead process's lease, attempt not counted.
        var afterCrash = await MessageStateAsync(messageId);
        Assert.NotNull(afterCrash.ClaimToken);
        Assert.NotNull(afterCrash.LockedUntil);
        Assert.Null(afterCrash.ProcessedAt);
        Assert.Equal(attemptsBefore, afterCrash.Attempts);
        Assert.Equal(PaymentStatus.Unknown, await StatusOfAsync(payment));
        Assert.Equal(2, Provider.Submissions.Count(s => s.PaymentId == payment)); // the retry did reach it

        // The provider's success webhook settles it…
        using (var success = await SendWebhookAsync(payment, "succeeded"))
        {
            Assert.Equal(HttpStatusCode.NoContent, success.StatusCode);
        }

        // …the dead process's lease runs out (moved into the past here instead of waiting)…
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            await scope
                .ServiceProvider.GetRequiredService<PaymentsDbContext>()
                .Database.ExecuteSqlAsync(
                    $"UPDATE dbo.OutboxMessages SET LockedUntil = DATEADD(SECOND, -1, SYSUTCDATETIME()) WHERE Id = {messageId}",
                    Ct
                );
        }

        // …and another dispatcher takes the message over and closes it without a second submission.
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchAsync(messageId, Ct);
        }

        Assert.Equal(PaymentStatus.Succeeded, await StatusOfAsync(payment));
        await AssertBalanceAsync(obligationId, outstanding: 700m, reserved: 0m, ledgerEntries: 1);
        Assert.Equal(2, Provider.Submissions.Count(s => s.PaymentId == payment)); // the lost attempt + the retry
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            Assert.NotNull(
                await db.OutboxMessages.Where(m => m.Id == messageId).Select(m => m.ProcessedAt).SingleAsync(Ct)
            );
        }
    }

    private async Task AssertBalanceAsync(int obligationId, decimal outstanding, decimal reserved, int ledgerEntries)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var balance = await BalanceSnapshot.ReadAsync(
            scope.ServiceProvider.GetRequiredService<PaymentsDbContext>(),
            obligationId,
            Ct
        );
        Assert.True(balance.IsConsistent, balance.ToString());
        Assert.Equal(outstanding, balance.Outstanding);
        Assert.Equal(reserved, balance.Reserved);
        Assert.Equal(ledgerEntries, balance.LedgerSettledCount);
        Assert.Equal(Money.FromDecimal(outstanding), (await ReadObligationAsync(obligationId)).OutstandingAmount);
    }

    private async Task<(
        Guid? ClaimToken,
        DateTimeOffset? LockedUntil,
        DateTimeOffset? ProcessedAt,
        int Attempts
    )> MessageStateAsync(long messageId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var m = await db
            .OutboxMessages.AsNoTracking()
            .Where(m => m.Id == messageId)
            .Select(m => new
            {
                m.ClaimToken,
                m.LockedUntil,
                m.ProcessedAt,
                m.Attempts,
            })
            .SingleAsync(Ct);
        return (m.ClaimToken, m.LockedUntil, m.ProcessedAt, m.Attempts);
    }

    private async Task<long> OutboxMessageOfAsync(Guid paymentId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db.OutboxMessages.Where(m => m.PaymentId == paymentId).Select(m => m.Id).SingleAsync(Ct);
    }

    private async Task<ReconciliationOutcome> ReconcileAsync(Guid paymentId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PaymentReconciliation>().ReconcileAsync(paymentId, Ct);
    }

    private async Task<PaymentStatus> StatusOfAsync(Guid paymentId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db.Payments.Where(p => p.Id == paymentId).Select(p => p.Status).SingleAsync(Ct);
    }

    private async Task<int> InboxCountAsync(Guid paymentId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db.InboxMessages.CountAsync(m => m.PaymentId == paymentId, Ct);
    }
}
