using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Payment.Application.Reconciliation;
using Payment.Domain.Payments;
using Payment.Domain.Refunds;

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

public sealed class RefundReconciliationCheckConfiguration : IEntityTypeConfiguration<RefundReconciliationCheck>
{
    public void Configure(EntityTypeBuilder<RefundReconciliationCheck> builder)
    {
        builder.ToTable("RefundReconciliationChecks");
        builder.HasKey(c => c.RefundId);
        builder.Property(c => c.LastOutcome).HasMaxLength(30).IsUnicode(false).IsRequired();
        builder
            .HasOne<Refund>()
            .WithOne()
            .HasForeignKey<RefundReconciliationCheck>(c => c.RefundId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(c => c.NextCheckAt);
    }
}
