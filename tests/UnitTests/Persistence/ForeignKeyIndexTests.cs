using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Payment.Application.Persistence;

namespace Payment.UnitTests.Persistence;

/// <summary>
/// The model builds no index per foreign key by convention (ADR 0020): each one is declared. These tests keep a
/// foreign key without an index a decision, not an accident of a new configuration.
/// </summary>
public sealed class ForeignKeyIndexTests
{
    /// <summary>Foreign keys left without an index on purpose: nothing reads by them, the tables are busy.</summary>
    private static readonly string[] Unindexed =
    [
        "LedgerEntries(PartnerId)", // read by obligation or payment; one entry per settled payment
        "Payments(CreatedByOperatorId)", // lists join from the payment to its operator, never the other way
    ];

    /// <summary>Filtered indexes accepted as their foreign key's only index.</summary>
    private static readonly string[] FilteredCover =
    [
        // One live payment per instalment (ADR 0016). Nothing reads payments by instalment, and instalments are
        // never deleted (a removed one keeps its row), so no lookup needs the failed ones.
        "UX_Payments_Instalment_Live",
    ];

    private static IModel Model()
    {
        // The model only: no connection is opened.
        using var db = new PaymentsDbContext(
            new DbContextOptionsBuilder<PaymentsDbContext>().UseSqlServer("Server=unused").Options
        );
        return db.Model;
    }

    [Fact]
    public void Every_foreign_key_has_an_index_or_key_that_leads_with_its_columns_or_is_listed_as_unindexed()
    {
        var unindexed = Model()
            .GetEntityTypes()
            .SelectMany(entity => entity.GetForeignKeys())
            .Where(fk =>
                !fk
                    .DeclaringEntityType.GetIndexes()
                    // A filtered index serves only the rows its filter keeps: it covers a foreign key when the filter is
                    // just "the key is set" (a lookup by a value implies it), or when listed.
                    .Where(index =>
                        index.GetFilter() is null
                        || (
                            fk.Properties.Count == 1
                            && index.GetFilter() == $"[{fk.Properties[0].GetColumnName()}] IS NOT NULL"
                        )
                        || FilteredCover.Contains(index.GetDatabaseName())
                    )
                    .Select(index => index.Properties)
                    .Concat(fk.DeclaringEntityType.GetKeys().Select(key => key.Properties)) // a key is an index too
                    .Any(columns => columns.Take(fk.Properties.Count).SequenceEqual(fk.Properties))
            )
            .Select(fk =>
                $"{fk.DeclaringEntityType.GetTableName()}({string.Join(", ", fk.Properties.Select(p => p.GetColumnName()))})"
            )
            .Order()
            .ToList();

        Assert.Equal(string.Join(Environment.NewLine, Unindexed.Order()), string.Join(Environment.NewLine, unindexed));
    }

    [Fact]
    public void The_inbox_has_no_index_on_the_payment()
    {
        // Events are found by EventId; nothing reads the inbox by payment (ADR 0020).
        var inbox = Model().GetEntityTypes().Single(e => e.GetTableName() == "InboxMessages");

        Assert.DoesNotContain(inbox.GetIndexes(), index => index.Properties.Any(p => p.Name == "PaymentId"));
    }
}
