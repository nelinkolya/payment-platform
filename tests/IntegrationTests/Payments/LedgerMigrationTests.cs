using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Persistence;
using Payment.Domain;
using Payment.Domain.Obligations;
using Payment.Domain.Payments;
using Payment.TestInfrastructure;

namespace Payment.IntegrationTests.Payments;

/// <summary>
/// Upgrading a database that already has settled payments (ADR 0008): the migration that creates the ledger
/// backfills one settlement per succeeded payment, so the ledger invariant holds for old data too.
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class LedgerMigrationTests(SqlServerFixture sqlServer)
{
    private const string BeforeLedger = "20261201152858_CleanupIndexes";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Upgrading_backfills_one_settlement_per_succeeded_payment()
    {
        await using var factory = new PaymentApiFactory(
            sqlServer.GetConnectionString("LedgerMigration"),
            migrateOnStartup: false
        );
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var migrator = db.GetService<IMigrator>();

        // The schema as of phase 4c, with payments settled back then: no ledger existed.
        await migrator.MigrateAsync(BeforeLedger, Ct);
        var operatorId = await db
            .Operators.Where(o => o.PartnerId == ApiTestBase.AcmePartnerId)
            .Select(o => o.Id)
            .FirstAsync(Ct);
        var now = DateTimeOffset.UtcNow;
        var obligation = new Obligation(
            0,
            ApiTestBase.AcmePartnerId,
            ApiTestBase.AcmeCustomerId,
            "RQ-" + Guid.NewGuid().ToString("N")[..12],
            Money.FromDecimal(1000m),
            now
        );
        db.Obligations.Add(obligation);
        await db.SaveChangesAsync(Ct); // its id first: the payments reference it
        var settled = CustomerPayment.Create(obligation, operatorId, Money.FromDecimal(300m), now);
        var declined = CustomerPayment.Create(obligation, operatorId, Money.FromDecimal(200m), now);
        var open = CustomerPayment.Create(obligation, operatorId, Money.FromDecimal(100m), now);
        settled.Complete(obligation, true, "p-1", null, now); // the entry it returns is not saved: no table yet
        declined.Complete(obligation, false, "p-2", "insufficient_funds", now);
        await db.SaveChangesAsync(Ct); // the obligation's balance after those payments

        // The payments themselves with the columns of that schema only: the current model has columns added
        // since (InstalmentId, MandateId, Faster, phase 6c) that this old table does not have.
        foreach (var payment in new[] { settled, declined, open })
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO dbo.Payments
                    (Id, PartnerId, ObligationId, CreatedByOperatorId, Amount, Currency, Status,
                     ProviderPaymentId, FailureReason, CreatedAt, UpdatedAt)
                VALUES
                    ({payment.Id}, {payment.PartnerId}, {payment.ObligationId}, {payment.CreatedByOperatorId},
                     {payment.Amount.Amount}, {payment.Currency}, {payment.Status.ToString()},
                     {payment.ProviderPaymentId}, {payment.FailureReason}, {payment.CreatedAt}, {payment.UpdatedAt})
                """,
                Ct
            );
        }

        await migrator.MigrateAsync(cancellationToken: Ct);

        db.ChangeTracker.Clear();
        var entry = Assert.Single(
            await db.LedgerEntries.AsNoTracking().Where(e => e.ObligationId == obligation.Id).ToListAsync(Ct)
        );
        Assert.Equal(settled.Id, entry.PaymentId);
        Assert.Equal(Money.FromDecimal(300m), entry.Amount);
        var balance = await BalanceSnapshot.ReadAsync(db, obligation.Id, Ct);
        Assert.True(balance.IsConsistent, balance.ToString());
    }
}
