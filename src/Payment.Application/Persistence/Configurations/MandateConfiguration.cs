using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Payment.Domain.Mandates;
using Payment.Domain.Obligations;
using Payment.Domain.Partners;

namespace Payment.Application.Persistence.Configurations;

internal sealed class MandateConfiguration : IEntityTypeConfiguration<Mandate>
{
    public const string LiveMandateIndex = "UX_Mandates_Obligation_Live";

    public void Configure(EntityTypeBuilder<Mandate> builder)
    {
        builder.ToTable("Mandates");
        builder.Property(m => m.Id).ValueGeneratedNever();
        builder.Property(m => m.AccountLast4).HasMaxLength(4).IsFixedLength().IsUnicode(false).IsRequired();
        builder.Property(m => m.ProviderMandateId).HasMaxLength(100).IsUnicode(false);
        builder.Property(m => m.FailureReason).HasMaxLength(Mandate.MaxFailureReasonLength);
        builder.Ignore(m => m.IsLive);
        builder.HasOne<Partner>().WithMany().HasForeignKey(m => m.PartnerId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Obligation>().WithMany().HasForeignKey(m => m.ObligationId).OnDelete(DeleteBehavior.Restrict);
        builder
            .HasOne<Operator>()
            .WithMany()
            .HasForeignKey(m => m.CreatedByOperatorId)
            .OnDelete(DeleteBehavior.Restrict);
        builder
            .HasOne<Operator>()
            .WithMany()
            .HasForeignKey(m => m.RevokedByOperatorId)
            .OnDelete(DeleteBehavior.Restrict);

        // At most one live mandate per obligation, decided by the database (ADR 0015). A failed or revoked one
        // does not count, so a new mandate can follow it.
        builder
            .HasIndex(m => m.ObligationId)
            .IsUnique()
            .HasFilter("[Status] IN ('Pending', 'Active')")
            .HasDatabaseName(LiveMandateIndex);
        builder.HasIndex(m => new { m.ObligationId, m.CreatedAt });
        // Foreign-key indexes of a low-volume table, kept as the EF convention made them (ADR 0020).
        builder.HasIndex(m => m.PartnerId);
        builder.HasIndex(m => m.CreatedByOperatorId);
        builder.HasIndex(m => m.RevokedByOperatorId);
    }
}
