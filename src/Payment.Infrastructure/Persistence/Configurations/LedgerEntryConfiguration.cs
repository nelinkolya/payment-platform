using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Payment.Domain.Ledger;
using Payment.Domain.Obligations;
using Payment.Domain.Payments;

namespace Payment.Infrastructure.Persistence.Configurations;

internal sealed class LedgerEntryConfiguration : IEntityTypeConfiguration<LedgerEntry>
{
    /// <summary>INSTEAD OF UPDATE, DELETE: the database itself refuses to change an entry (ADR 0008).</summary>
    public const string ImmutableTrigger = "TR_LedgerEntries_Immutable";

    /// <summary>One entry of a type per payment: a second finalisation cannot write a second entry.</summary>
    public const string UniquePaymentType = "UX_LedgerEntries_Payment_Type";

    public const string CheckAmountPositive = "CK_LedgerEntries_Amount_Positive";

    public void Configure(EntityTypeBuilder<LedgerEntry> builder)
    {
        builder.ToTable("LedgerEntries", table =>
        {
            table.HasCheckConstraint(CheckAmountPositive, "[Amount] > 0");
            // Declared so EF does not use a bare OUTPUT clause, which SQL Server refuses on a table with
            // triggers. The trigger itself is created by the migration.
            table.HasTrigger(ImmutableTrigger);
        });
        builder.Property(e => e.Currency).HasMaxLength(3).IsFixedLength().IsUnicode(false).IsRequired();

        builder.HasOne<CustomerPayment>().WithMany().HasForeignKey(e => e.PaymentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Obligation>().WithMany().HasForeignKey(e => e.ObligationId).OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(e => new { e.PaymentId, e.Type }).IsUnique().HasDatabaseName(UniquePaymentType);
        builder.HasIndex(e => e.ObligationId);
    }
}
