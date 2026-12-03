using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Payment.Application.Idempotency;
using Payment.Application.Messaging;
using Payment.Application.Notifications;
using Payment.Application.Reconciliation;
using Payment.Domain;
using Payment.Domain.Calendar;
using Payment.Domain.Customers;
using Payment.Domain.Ledger;
using Payment.Domain.Mandates;
using Payment.Domain.Obligations;
using Payment.Domain.Partners;
using Payment.Domain.Payments;
using Payment.Domain.Refunds;
using Payment.Domain.Schedules;

namespace Payment.Application.Persistence;

/// <summary>The Payment Management database (PaymentDb).</summary>
public sealed class PaymentsDbContext(DbContextOptions<PaymentsDbContext> options) : DbContext(options)
{
    public DbSet<Partner> Partners => Set<Partner>();

    public DbSet<Operator> Operators => Set<Operator>();

    public DbSet<Customer> Customers => Set<Customer>();

    public DbSet<Obligation> Obligations => Set<Obligation>();

    public DbSet<CustomerPayment> Payments => Set<CustomerPayment>();

    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();

    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    public DbSet<InboxMessage> InboxMessages => Set<InboxMessage>();

    public DbSet<ReconciliationCheck> ReconciliationChecks => Set<ReconciliationCheck>();

    public DbSet<LedgerEntry> LedgerEntries => Set<LedgerEntry>();

    public DbSet<Refund> Refunds => Set<Refund>();

    public DbSet<RefundReconciliationCheck> RefundReconciliationChecks => Set<RefundReconciliationCheck>();

    public DbSet<BankHoliday> BankHolidays => Set<BankHoliday>();

    public DbSet<PaymentSchedule> PaymentSchedules => Set<PaymentSchedule>();

    public DbSet<ScheduledInstalment> ScheduledInstalments => Set<ScheduledInstalment>();

    public DbSet<Mandate> Mandates => Set<Mandate>();

    public DbSet<Notification> Notifications => Set<Notification>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(PaymentsDbContext).Assembly);
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
        ApplyConventions(configurationBuilder);

    /// <summary>Type mappings shared by every context over this schema (also the test-only ones).</summary>
    public static void ApplyConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);

        // No index for every foreign key by default: each one is declared where something reads by it (or kept on
        // purpose), so a busy table does not maintain indexes nothing reads. Measured: docs/adr/0020-foreign-key-indexes.md.
        configurationBuilder.Conventions.Remove<ForeignKeyIndexConvention>();

        // Money and every decimal: decimal(19,2), see ADR 0003.
        configurationBuilder.Properties<Money>().HaveConversion<MoneyConverter>().HavePrecision(19, 2);
        configurationBuilder.Properties<decimal>().HavePrecision(19, 2);

        // Enums as readable strings: status columns are read in SQL during investigations.
        configurationBuilder.Properties<PaymentStatus>().HaveConversion<string>().HaveMaxLength(20);
        configurationBuilder.Properties<ObligationStatus>().HaveConversion<string>().HaveMaxLength(20);
        configurationBuilder.Properties<IdempotencyStatus>().HaveConversion<string>().HaveMaxLength(20);
        configurationBuilder.Properties<LedgerEntryType>().HaveConversion<string>().HaveMaxLength(30);
        configurationBuilder.Properties<RefundStatus>().HaveConversion<string>().HaveMaxLength(20);
        configurationBuilder.Properties<InstalmentStatus>().HaveConversion<string>().HaveMaxLength(20);
        configurationBuilder.Properties<MandateStatus>().HaveConversion<string>().HaveMaxLength(20);
    }
}
