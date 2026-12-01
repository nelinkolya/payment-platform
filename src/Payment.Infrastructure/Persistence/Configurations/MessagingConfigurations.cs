using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Payment.Application.Messaging;
using Payment.Domain.Payments;

namespace Payment.Infrastructure.Persistence.Configurations;

public sealed class OutboxMessageConfiguration : IEntityTypeConfiguration<OutboxMessage>
{
    public void Configure(EntityTypeBuilder<OutboxMessage> builder)
    {
        builder.ToTable("OutboxMessages");
        builder.Property(m => m.Type).HasMaxLength(50).IsUnicode(false).IsRequired();
        builder.Property(m => m.LastError).HasMaxLength(OutboxMessage.MaxErrorLength);
        builder.HasOne<CustomerPayment>().WithMany().HasForeignKey(m => m.PaymentId).OnDelete(DeleteBehavior.Restrict);

        // The worker's query: unprocessed messages that are due. Filtered, so processed rows cost nothing.
        builder
            .HasIndex(m => m.NextAttemptAt)
            .HasFilter("[ProcessedAt] IS NULL")
            .HasDatabaseName("IX_OutboxMessages_Due");
        builder.HasIndex(m => m.PaymentId);
        // Cleanup deletes processed messages by age: without this every batch would scan the table.
        builder
            .HasIndex(m => m.ProcessedAt)
            .HasFilter("[ProcessedAt] IS NOT NULL")
            .HasDatabaseName("IX_OutboxMessages_Processed");
    }
}

public sealed class InboxMessageConfiguration : IEntityTypeConfiguration<InboxMessage>
{
    public void Configure(EntityTypeBuilder<InboxMessage> builder)
    {
        builder.ToTable("InboxMessages");
        // The event id is the key: a duplicate delivery is a unique violation, i.e. "already consumed".
        builder.HasKey(m => m.EventId);
        builder
            .Property(m => m.EventId)
            .HasMaxLength(InboxMessage.MaxEventIdLength)
            .IsUnicode(false)
            .UseCollation("Latin1_General_100_BIN2");
        builder.Property(m => m.Type).HasMaxLength(50).IsUnicode(false).IsRequired();
        builder.Property(m => m.Outcome).HasMaxLength(100).IsRequired();
        builder.HasIndex(m => m.PaymentId);
        builder.HasIndex(m => m.ReceivedAt); // cleanup deletes by age
    }
}
