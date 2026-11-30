using Microsoft.EntityFrameworkCore;

namespace MockPaymentProvider.Payments;

/// <summary>The provider's own database (ProviderDb). The Payment API never touches it.</summary>
public sealed class ProviderDbContext(DbContextOptions<ProviderDbContext> options) : DbContext(options)
{
    public DbSet<ProviderPayment> Payments => Set<ProviderPayment>();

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
    }
}
