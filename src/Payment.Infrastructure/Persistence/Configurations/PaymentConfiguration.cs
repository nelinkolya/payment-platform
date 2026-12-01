using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Payment.Domain.Obligations;
using Payment.Domain.Partners;
using Payment.Domain.Payments;

namespace Payment.Infrastructure.Persistence.Configurations;

internal sealed class PaymentConfiguration : IEntityTypeConfiguration<CustomerPayment>
{
    public void Configure(EntityTypeBuilder<CustomerPayment> builder)
    {
        builder.ToTable("Payments");

        // UUIDv7 generated in the domain: time-ordered, so inserts append to the clustered index.
        builder.Property(p => p.Id).ValueGeneratedNever();
        builder.Property(p => p.Currency).HasMaxLength(3).IsFixedLength().IsUnicode(false).IsRequired();
        builder.Property(p => p.ProviderPaymentId).HasMaxLength(100);
        builder.Property(p => p.FailureReason).HasMaxLength(CustomerPayment.MaxFailureReasonLength);

        builder.HasOne<Partner>().WithMany().HasForeignKey(p => p.PartnerId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Obligation>().WithMany().HasForeignKey(p => p.ObligationId).OnDelete(DeleteBehavior.Restrict);
        builder
            .HasOne<Operator>()
            .WithMany()
            .HasForeignKey(p => p.CreatedByOperatorId)
            .OnDelete(DeleteBehavior.Restrict);

        // The dashboard list: partner's payments, optionally by status, newest first.
        builder
            .HasIndex(p => new
            {
                p.PartnerId,
                p.CreatedAt,
                p.Id,
            })
            .IsDescending(false, true, true);
        // The list filtered by status (keyset: the clustered key Id rides along as the tie-breaker), and the
        // stats row's GROUP BY Status with SUM(Amount) without touching the table (docs/scenarios/large-lists.md).
        builder
            .HasIndex(p => new
            {
                p.PartnerId,
                p.Status,
                p.CreatedAt,
            })
            .IncludeProperties(p => p.Amount);
        // Search by the provider's transaction number: a seek, not a scan of the partner's payments.
        builder.HasIndex(p => new { p.PartnerId, p.ProviderPaymentId }).HasFilter("[ProviderPaymentId] IS NOT NULL");
        builder.HasIndex(p => p.ObligationId);
    }
}
