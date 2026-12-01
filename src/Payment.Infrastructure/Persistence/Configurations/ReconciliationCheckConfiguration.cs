using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Payment.Application.Reconciliation;
using Payment.Domain.Payments;

namespace Payment.Infrastructure.Persistence.Configurations;

public sealed class ReconciliationCheckConfiguration : IEntityTypeConfiguration<ReconciliationCheck>
{
    public void Configure(EntityTypeBuilder<ReconciliationCheck> builder)
    {
        builder.ToTable("ReconciliationChecks");
        builder.HasKey(c => c.PaymentId);
        builder.Property(c => c.LastOutcome).HasMaxLength(30).IsUnicode(false).IsRequired();
        builder
            .HasOne<CustomerPayment>()
            .WithOne()
            .HasForeignKey<ReconciliationCheck>(c => c.PaymentId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(c => c.NextCheckAt);
    }
}
