using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Payment.Application.Messaging;
using Payment.Application.Notifications;
using Payment.Domain.Mandates;
using Payment.Domain.Payments;
using Payment.Domain.Refunds;

namespace Payment.Application.Persistence.Configurations;

public sealed class OutboxMessageConfiguration : IEntityTypeConfiguration<OutboxMessage>
{
    public void Configure(EntityTypeBuilder<OutboxMessage> builder)
    {
        // Every message is about a payment (and maybe its refund) or about a mandate, matching its type.
        builder.ToTable("OutboxMessages", table =>
            table.HasCheckConstraint(
                "CK_OutboxMessages_Subject",
                "([Type] IN ('submit-payment', 'submit-refund') AND [PaymentId] IS NOT NULL AND [MandateId] IS NULL) OR ([Type] IN ('register-mandate', 'revoke-mandate') AND [PaymentId] IS NULL AND [MandateId] IS NOT NULL AND [RefundId] IS NULL)"
            )
        );
        builder.Property(m => m.Type).HasMaxLength(50).IsUnicode(false).IsRequired();
        builder.Property(m => m.LastError).HasMaxLength(OutboxMessage.MaxErrorLength);
        builder.HasOne<CustomerPayment>().WithMany().HasForeignKey(m => m.PaymentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Refund>().WithMany().HasForeignKey(m => m.RefundId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Mandate>().WithMany().HasForeignKey(m => m.MandateId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(m => m.MandateId).HasFilter("[MandateId] IS NOT NULL");
        builder.Ignore(m => m.SubjectId);
        builder.Property(m => m.TraceParent).HasMaxLength(100).IsUnicode(false);

        // The worker's query: unprocessed messages that are due. Filtered, so processed rows cost nothing.
        builder
            .HasIndex(m => m.NextAttemptAt)
            .HasFilter("[ProcessedAt] IS NULL")
            .HasDatabaseName("IX_OutboxMessages_Due");
        builder.HasIndex(m => m.PaymentId);
        builder.HasIndex(m => m.RefundId).HasFilter("[RefundId] IS NOT NULL");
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
        // No index on PaymentId: nothing reads the inbox by payment (events are found by EventId), and every
        // provider event would maintain it (ADR 0020).
        builder.HasIndex(m => m.ReceivedAt); // cleanup deletes by age
    }
}

public sealed class NotificationConfiguration : IEntityTypeConfiguration<Notification>
{
    public void Configure(EntityTypeBuilder<Notification> builder)
    {
        builder.ToTable("Notifications");
        builder.HasKey(n => n.Id);
        builder.Property(n => n.Kinds).HasConversion<int>();
        // The publisher's query: unpublished rows in order. Filtered, so published rows cost nothing; covering, so
        // the poll need not read the table. PublishedAt is included too: without it SQL Server re-checks an IS NULL
        // filter in the table (a key lookup per row). Without the INCLUDE a plan compiled while the table was small
        // scanned the clustered index and stayed cached as the table grew; with it, that plan was never seen
        // (measured: docs/adr/0018-live-updates.md).
        builder
            .HasIndex(n => n.Id)
            .HasFilter("[PublishedAt] IS NULL")
            .IncludeProperties(n => new
            {
                n.PartnerId,
                n.Kinds,
                n.PublishedAt,
            })
            .HasDatabaseName("IX_Notifications_Pending");
        builder.HasIndex(n => n.PublishedAt).HasFilter("[PublishedAt] IS NOT NULL"); // cleanup by age
    }
}
