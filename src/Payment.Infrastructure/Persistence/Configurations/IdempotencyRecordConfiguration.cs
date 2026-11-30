using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Payment.Application.Idempotency;
using Payment.Domain.Partners;

namespace Payment.Infrastructure.Persistence.Configurations;

public sealed class IdempotencyRecordConfiguration : IEntityTypeConfiguration<IdempotencyRecord>
{
    /// <summary>The index that makes a key unique per partner and operation (docs/api-contracts/idempotency.md).</summary>
    public const string ScopeIndex = "UX_IdempotencyRecords_Scope";

    public void Configure(EntityTypeBuilder<IdempotencyRecord> builder)
    {
        builder.ToTable("IdempotencyRecords");
        builder
            .Property(r => r.Operation)
            .HasMaxLength(IdempotencyRecord.MaxOperationLength)
            .IsUnicode(false)
            .IsRequired();

        // Keys are case-sensitive opaque strings; the server's default collation is case-insensitive,
        // so "abc" and "ABC" would collide without a binary collation.
        builder
            .Property(r => r.Key)
            .HasMaxLength(IdempotencyRecord.MaxKeyLength)
            .IsUnicode(false)
            .UseCollation("Latin1_General_100_BIN2")
            .IsRequired();

        builder.Property(r => r.RequestHash).HasMaxLength(32).IsFixedLength().IsRequired();
        builder.Property(r => r.ResponseLocation).HasMaxLength(200);

        builder.HasOne<Partner>().WithMany().HasForeignKey(r => r.PartnerId).OnDelete(DeleteBehavior.Restrict);
        builder
            .HasIndex(r => new
            {
                r.PartnerId,
                r.Operation,
                r.Key,
            })
            .IsUnique()
            .HasDatabaseName(ScopeIndex);
        builder.HasIndex(r => r.ExpiresAt); // cleanup of expired keys (phase 4 job)
    }
}
