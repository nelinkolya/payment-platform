using Microsoft.EntityFrameworkCore;
using MockPaymentProvider.Mandates;

namespace MockPaymentProvider.Payments;

/// <summary>The provider's own database (ProviderDb). The Payment API never touches it.</summary>
public sealed class ProviderDbContext(DbContextOptions<ProviderDbContext> options) : DbContext(options)
{
    public DbSet<ProviderPayment> Payments => Set<ProviderPayment>();

    public DbSet<ProviderRefund> Refunds => Set<ProviderRefund>();

    public DbSet<ProviderMandate> Mandates => Set<ProviderMandate>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        var payment = modelBuilder.Entity<ProviderPayment>();
        payment.ToTable("Payments");
        payment.Property(p => p.Id).ValueGeneratedNever();
        payment.Property(p => p.MerchantReference).HasMaxLength(100).IsRequired();
        payment.Property(p => p.Amount).HasPrecision(19, 2);
        payment.Property(p => p.Currency).HasMaxLength(3).IsFixedLength().IsUnicode(false).IsRequired();
        payment.Property(p => p.Status).HasConversion<string>().HasMaxLength(20);
        payment.Property(p => p.DeclineReason).HasMaxLength(100);
        payment.Property(p => p.IdempotencyKey).HasMaxLength(ProviderPayment.MaxIdempotencyKeyLength).IsUnicode(false);
        payment.HasIndex(p => p.IdempotencyKey).IsUnique().HasFilter("[IdempotencyKey] IS NOT NULL");
        payment.HasIndex(p => p.MerchantReference);
        payment.HasIndex(p => p.Status);
        payment.Property(p => p.TraceParent).HasMaxLength(100).IsUnicode(false);

        var refund = modelBuilder.Entity<ProviderRefund>();
        refund.ToTable("Refunds");
        refund.Property(r => r.Id).ValueGeneratedNever();
        refund.Property(r => r.MerchantReference).HasMaxLength(100).IsRequired();
        refund.Property(r => r.Amount).HasPrecision(19, 2);
        refund.Property(r => r.Currency).HasMaxLength(3).IsFixedLength().IsUnicode(false).IsRequired();
        refund.Property(r => r.Status).HasConversion<string>().HasMaxLength(20);
        refund.Property(r => r.IdempotencyKey).HasMaxLength(ProviderPayment.MaxIdempotencyKeyLength).IsUnicode(false);
        refund.HasOne<ProviderPayment>().WithMany().HasForeignKey(r => r.PaymentId).OnDelete(DeleteBehavior.Restrict);
        // Full refunds only: one refund per payment, decided by the database, not by a check-then-insert.
        refund.HasIndex(r => r.PaymentId).IsUnique();
        refund.HasIndex(r => r.IdempotencyKey).IsUnique().HasFilter("[IdempotencyKey] IS NOT NULL");
        refund.HasIndex(r => r.MerchantReference);
        refund.HasIndex(r => r.Status);
        refund.Property(r => r.TraceParent).HasMaxLength(100).IsUnicode(false);

        var mandate = modelBuilder.Entity<ProviderMandate>();
        mandate.ToTable("Mandates");
        mandate.Property(m => m.Id).ValueGeneratedNever();
        mandate.Property(m => m.MerchantReference).HasMaxLength(100).IsRequired();
        mandate.Property(m => m.AccountLast4).HasMaxLength(4).IsFixedLength().IsUnicode(false).IsRequired();
        mandate.Property(m => m.Status).HasConversion<string>().HasMaxLength(20);
        mandate.Property(m => m.IdempotencyKey).HasMaxLength(ProviderPayment.MaxIdempotencyKeyLength).IsUnicode(false);
        mandate.HasIndex(m => m.IdempotencyKey).IsUnique().HasFilter("[IdempotencyKey] IS NOT NULL");
        mandate.HasIndex(m => m.MerchantReference);
    }
}
