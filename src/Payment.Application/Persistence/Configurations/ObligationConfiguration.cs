using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Payment.Domain.Customers;
using Payment.Domain.Obligations;
using Payment.Domain.Partners;

namespace Payment.Application.Persistence.Configurations;

public sealed class ObligationConfiguration : IEntityTypeConfiguration<Obligation>
{
    /// <summary>The longest obligation reference; a longer search term cannot be one.</summary>
    public const int ReferenceMaxLength = 50;

    public const string CheckOutstandingNonNegative = "CK_Obligations_Outstanding_NonNegative";
    public const string CheckReservedWithinOutstanding = "CK_Obligations_Reserved_WithinOutstanding";
    public const string CheckOutstandingWithinPrincipal = "CK_Obligations_Outstanding_WithinPrincipal";

    public void Configure(EntityTypeBuilder<Obligation> builder)
    {
        // Spec §3 invariants, enforced by the database as the last line of defence. On their own they do
        // not prevent lost updates (docs/scenarios/lost-update.md): a stale write can still be "valid".
        builder.ToTable("Obligations", table =>
        {
            table.HasCheckConstraint(CheckOutstandingNonNegative, "[OutstandingAmount] >= 0");
            table.HasCheckConstraint(
                CheckReservedWithinOutstanding,
                "[ReservedAmount] >= 0 AND [ReservedAmount] <= [OutstandingAmount]"
            );
            // A refund only gives back what was paid (ADR 0009): the debt never grows above the principal.
            table.HasCheckConstraint(CheckOutstandingWithinPrincipal, "[OutstandingAmount] <= [PrincipalAmount]");
        });
        builder.Property(o => o.Id).UseIdentityColumn(seed: 1000);
        builder.Property(o => o.Reference).HasMaxLength(ReferenceMaxLength).IsRequired();
        builder.Ignore(o => o.AvailableAmount);

        builder.HasOne<Partner>().WithMany().HasForeignKey(o => o.PartnerId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Customer>().WithMany().HasForeignKey(o => o.CustomerId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(o => o.CustomerId); // the payments search by customer name goes through it
        builder.HasIndex(o => new { o.PartnerId, o.Reference }).IsUnique();
        builder.HasData(SeedData.Obligations);
    }
}
