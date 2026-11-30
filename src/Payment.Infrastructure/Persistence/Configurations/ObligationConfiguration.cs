using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Payment.Domain.Customers;
using Payment.Domain.Obligations;
using Payment.Domain.Partners;

namespace Payment.Infrastructure.Persistence.Configurations;

internal sealed class ObligationConfiguration : IEntityTypeConfiguration<Obligation>
{
    public void Configure(EntityTypeBuilder<Obligation> builder)
    {
        builder.ToTable("Obligations");
        builder.Property(o => o.Id).UseIdentityColumn(seed: 1000);
        builder.Property(o => o.Reference).HasMaxLength(50).IsRequired();
        builder.Ignore(o => o.AvailableAmount);

        // Phase 1: deliberately no rowversion and no CHECK (0 <= Reserved <= Outstanding).
        // Both are among the fixes compared in phase 2 (docs/plan.md).

        builder.HasOne<Partner>().WithMany().HasForeignKey(o => o.PartnerId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Customer>().WithMany().HasForeignKey(o => o.CustomerId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(o => new { o.PartnerId, o.Reference }).IsUnique();
        builder.HasData(SeedData.Obligations);
    }
}
