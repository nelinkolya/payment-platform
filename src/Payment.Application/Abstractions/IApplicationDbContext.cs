using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Payment.Application.Idempotency;
using Payment.Application.Messaging;
using Payment.Application.Reconciliation;
using Payment.Domain.Customers;
using Payment.Domain.Ledger;
using Payment.Domain.Obligations;
using Payment.Domain.Partners;
using Payment.Domain.Payments;

namespace Payment.Application.Abstractions;

/// <summary>The Payment Management database as seen by use cases.</summary>
public interface IApplicationDbContext
{
    DbSet<Partner> Partners { get; }

    DbSet<Operator> Operators { get; }

    DbSet<Customer> Customers { get; }

    DbSet<Obligation> Obligations { get; }

    DbSet<CustomerPayment> Payments { get; }

    DbSet<IdempotencyRecord> IdempotencyRecords { get; }

    DbSet<OutboxMessage> OutboxMessages { get; }

    DbSet<InboxMessage> InboxMessages { get; }

    DbSet<ReconciliationCheck> ReconciliationChecks { get; }

    DbSet<LedgerEntry> LedgerEntries { get; }

    ChangeTracker ChangeTracker { get; }

    DatabaseFacade Database { get; }

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
}
