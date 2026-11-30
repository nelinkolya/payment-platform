using Microsoft.EntityFrameworkCore;
using Payment.Domain.Customers;
using Payment.Domain.Obligations;
using Payment.Domain.Partners;
using Payment.Domain.Payments;
using Payment.Infrastructure.Persistence;

namespace Payment.ConcurrencyTests.Investigation;

/// <summary>
/// Test-only contexts over the production schema, so each approach can be expressed with plain EF Core
/// without changing the production model for the sake of an experiment.
/// </summary>
public class PlainContext(DbContextOptions options) : DbContext(options)
{
    public DbSet<Obligation> Obligations => Set<Obligation>();

    public DbSet<CustomerPayment> Payments => Set<CustomerPayment>();

    public static DbContextOptions Options(string connectionString) =>
        new DbContextOptionsBuilder().UseSqlServer(connectionString).Options;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(PaymentsDbContext).Assembly);
        modelBuilder.Entity<Partner>();
        modelBuilder.Entity<Operator>();
        modelBuilder.Entity<Customer>();
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
        PaymentsDbContext.ApplyConventions(configurationBuilder);
}

/// <summary>
/// Same model plus a <c>rowversion</c> concurrency token on Obligations: EF adds
/// <c>WHERE RowVersion = @original</c> to the UPDATE and throws DbUpdateConcurrencyException on 0 rows.
/// The column exists only in the investigation databases (added by <see cref="ScenarioDatabase"/>).
/// </summary>
public sealed class VersionedContext(DbContextOptions options) : PlainContext(options)
{
    public const string RowVersion = "RowVersion";

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<Obligation>().Property<byte[]>(RowVersion).IsRowVersion();
    }
}
