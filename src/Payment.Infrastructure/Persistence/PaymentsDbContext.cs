using Microsoft.EntityFrameworkCore;

namespace Payment.Infrastructure.Persistence;

/// <summary>
/// The Payment Management database. Entities are added from phase 1 onwards.
/// </summary>
public sealed class PaymentsDbContext(DbContextOptions<PaymentsDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(PaymentsDbContext).Assembly);
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);

        // Every decimal is money unless configured otherwise: decimal(19,2), see ADR 0003.
        configurationBuilder.Properties<decimal>().HavePrecision(19, 2);
    }
}
