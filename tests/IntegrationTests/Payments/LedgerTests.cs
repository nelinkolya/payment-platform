using System.Net;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Abstractions;
using Payment.Application.Reconciliation;
using Payment.Domain;
using Payment.Domain.Ledger;
using Payment.Domain.Payments;
using Payment.Infrastructure.Persistence;
using Payment.TestInfrastructure;

namespace Payment.IntegrationTests.Payments;

/// <summary>The immutable ledger (ADR 0008): one entry per money movement, written with the balance change.</summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class LedgerTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    [Fact]
    public async Task A_succeeded_payment_writes_one_settlement_entry_and_a_declined_one_none()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var paid = (await CreatePaymentAsync(obligationId, 300m)).Id;
        var declined = (await CreatePaymentAsync(obligationId, 200m)).Id;

        using (var success = await SendWebhookAsync(paid, "succeeded"))
        using (var decline = await SendWebhookAsync(declined, "declined", "insufficient_funds"))
        {
            Assert.Equal(HttpStatusCode.NoContent, success.StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, decline.StatusCode);
        }

        var entry = Assert.Single(await LedgerOfAsync(obligationId));
        Assert.Equal(paid, entry.PaymentId);
        Assert.Equal(LedgerEntryType.PaymentSettled, entry.Type);
        Assert.Equal(Money.FromDecimal(300m), entry.Amount);
        Assert.Equal(AcmePartnerId, entry.PartnerId);
        Assert.True((await ReadBalanceAsync(obligationId)).IsConsistent);
    }

    [Fact]
    public async Task Every_later_report_of_the_same_success_leaves_one_entry()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var payment = (await CreatePaymentAsync(obligationId, 300m)).Id;

        using (var first = await SendWebhookAsync(payment, "succeeded"))
        using (var duplicate = await SendWebhookAsync(payment, "succeeded"))
        using (var distinct = await SendWebhookAsync(payment, "succeeded", eventId: "another-event-id"))
        {
            Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, duplicate.StatusCode); // same event id: inbox duplicate
            Assert.Equal(HttpStatusCode.NoContent, distinct.StatusCode); // new event id: state machine ignores it
        }

        Provider.SetCharge(payment, ProviderChargeState.Succeeded);
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            var outcome = await scope
                .ServiceProvider.GetRequiredService<PaymentReconciliation>()
                .ReconcileAsync(payment, Ct);
            Assert.Equal(ReconciliationOutcome.Unchanged, outcome);
        }

        Assert.Single(await LedgerOfAsync(obligationId));
        Assert.Equal(Money.FromDecimal(700m), (await ReadObligationAsync(obligationId)).OutstandingAmount);
    }

    [Theory]
    [InlineData("UPDATE dbo.LedgerEntries SET Amount = Amount + 1")]
    [InlineData("DELETE FROM dbo.LedgerEntries")]
    public async Task The_database_refuses_to_change_or_delete_an_entry(string statement)
    {
        var obligationId = await CreateObligationAsync(1000m);
        var payment = (await CreatePaymentAsync(obligationId, 300m)).Id;
        using (var success = await SendWebhookAsync(payment, "succeeded"))
        {
            Assert.Equal(HttpStatusCode.NoContent, success.StatusCode);
        }

        var ex = await Assert.ThrowsAsync<SqlException>(() =>
            ExecuteSqlAsync(statement + $" WHERE PaymentId = '{payment}'")
        );

        Assert.Equal(51000, ex.Number); // the immutability trigger
        var entry = Assert.Single(await LedgerOfAsync(obligationId));
        Assert.Equal(Money.FromDecimal(300m), entry.Amount);
    }

    [Fact]
    public async Task The_database_refuses_a_second_settlement_for_the_same_payment()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var payment = (await CreatePaymentAsync(obligationId, 300m)).Id;
        using (var success = await SendWebhookAsync(payment, "succeeded"))
        {
            Assert.Equal(HttpStatusCode.NoContent, success.StatusCode);
        }

        // Bypassing the domain and the state machine: the unique index is the last line of defence.
        var ex = await Assert.ThrowsAsync<SqlException>(() =>
            ExecuteSqlAsync(
                $"""
                INSERT INTO dbo.LedgerEntries (PartnerId, ObligationId, PaymentId, Type, Amount, Currency, CreatedAt)
                SELECT PartnerId, ObligationId, PaymentId, Type, Amount, Currency, SYSUTCDATETIME()
                FROM dbo.LedgerEntries WHERE PaymentId = '{payment}'
                """
            )
        );

        Assert.True(ex.Number is 2601 or 2627, $"SQL error {ex.Number}");
        Assert.Single(await LedgerOfAsync(obligationId));
    }

    private async Task<List<LedgerEntry>> LedgerOfAsync(int obligationId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
        return await db.LedgerEntries.AsNoTracking().Where(e => e.ObligationId == obligationId).ToListAsync(Ct);
    }

    private async Task<BalanceSnapshot> ReadBalanceAsync(int obligationId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await BalanceSnapshot.ReadAsync(
            scope.ServiceProvider.GetRequiredService<PaymentsDbContext>(),
            obligationId,
            Ct
        );
    }

#pragma warning disable EF1002 // Test-only SQL; the values are GUIDs this test created.
    private async Task ExecuteSqlAsync(string sql)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PaymentsDbContext>().Database.ExecuteSqlRawAsync(sql, Ct);
    }
#pragma warning restore EF1002
}
