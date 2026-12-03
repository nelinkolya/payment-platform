using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Payment.Domain.Obligations;
using Payment.Domain.Partners;
using Payment.Domain.Payments;
using Payment.Domain.Refunds;

namespace Payment.Application.Persistence.Configurations;

internal sealed class RefundConfiguration : IEntityTypeConfiguration<Refund>
{
    /// <summary>
    /// At most one refund per payment that has not failed: two refund requests under different keys at the
    /// same moment cannot both be accepted. The unique index decides, not a check-then-insert (ADR 0009).
    /// </summary>
    public const string OneActiveRefundPerPayment = "UX_Refunds_Payment_Active";

    public void Configure(EntityTypeBuilder<Refund> builder)
    {
        builder.ToTable("Refunds");
        builder.Property(r => r.Id).ValueGeneratedNever();
        builder.Property(r => r.Currency).HasMaxLength(3).IsFixedLength().IsUnicode(false).IsRequired();
        builder.Property(r => r.ProviderRefundId).HasMaxLength(100);
        builder.Property(r => r.FailureReason).HasMaxLength(Refund.MaxFailureReasonLength);

        builder.HasOne<Partner>().WithMany().HasForeignKey(r => r.PartnerId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Obligation>().WithMany().HasForeignKey(r => r.ObligationId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<CustomerPayment>().WithMany().HasForeignKey(r => r.PaymentId).OnDelete(DeleteBehavior.Restrict);
        builder
            .HasOne<Operator>()
            .WithMany()
            .HasForeignKey(r => r.CreatedByOperatorId)
            .OnDelete(DeleteBehavior.Restrict);

        builder
            .HasIndex(r => r.PaymentId)
            .IsUnique()
            .HasFilter("[Status] <> N'Failed'")
            .HasDatabaseName(OneActiveRefundPerPayment);
        builder.HasIndex(r => new { r.Status, r.UpdatedAt }); // reconciliation candidates
        builder.HasIndex(r => new { r.PartnerId, r.Status }).IncludeProperties(r => r.Amount); // the stats row
        // A payment's latest refund (shown on every payments list row): the filtered index above cannot serve it.
        builder.HasIndex(r => new { r.PaymentId, r.CreatedAt });
        // Foreign-key indexes of a low-volume table, kept as the EF convention made them (ADR 0020).
        builder.HasIndex(r => r.ObligationId);
        builder.HasIndex(r => r.CreatedByOperatorId);
    }
}
