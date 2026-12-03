using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Payment.Domain.Ledger;
using Payment.Domain.Obligations;
using Payment.Domain.Partners;
using Payment.Domain.Payments;
using Payment.Domain.Refunds;

namespace Payment.Application.Persistence.Configurations;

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

        // Never cascading: SQL Server refuses INSTEAD OF UPDATE/DELETE triggers on a table with cascading FKs.
        builder.HasOne<Partner>().WithMany().HasForeignKey(e => e.PartnerId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<CustomerPayment>().WithMany().HasForeignKey(e => e.PaymentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Obligation>().WithMany().HasForeignKey(e => e.ObligationId).OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<Refund>().WithMany().HasForeignKey(e => e.RefundId).OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(e => new { e.PaymentId, e.Type }).IsUnique().HasDatabaseName(UniquePaymentType);
        builder.HasIndex(e => e.ObligationId);
        builder.HasIndex(e => e.RefundId);
        // No index on PartnerId: nothing reads the ledger by partner, and every settled payment would maintain it.
    }
}
