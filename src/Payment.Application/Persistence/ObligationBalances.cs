using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Payment.Domain;
using Payment.Domain.Obligations;

namespace Payment.Application.Persistence;

/// <summary>
/// Concurrency-safe access to an obligation's balance (ADR 0004, docs/scenarios/lost-update.md). Every path
/// that changes a balance goes through here. Both members must run inside the caller's transaction.
/// </summary>
public sealed class ObligationBalances(PaymentsDbContext db)
{
    /// <summary>
    /// Reserves <paramref name="amount"/> with one conditional UPDATE: succeeds only if the obligation
    /// belongs to the partner, is active and has at least that much available — checked and changed
    /// atomically, so no concurrent request can act on a stale balance. False when nothing was reserved.
    /// </summary>
    public async Task<bool> TryReserveAsync(
        int partnerId,
        int obligationId,
        Money amount,
        CancellationToken cancellationToken
    )
    {
        // The same rule as Obligation.Reserve, as one statement: the check and the write cannot be
        // separated by another transaction. The X lock it takes is held until the caller commits.
        // Typed as the column (decimal(19,2)): an untyped decimal parameter defaults to decimal(18,2) and
        // would overflow for amounts the Money type accepts.
        var value = new SqlParameter("@amount", SqlDbType.Decimal)
        {
            Precision = 19,
            Scale = 2,
            Value = amount.Amount,
        };
        var rows = await db.Database.ExecuteSqlAsync(
            $"""
            UPDATE dbo.Obligations
            SET ReservedAmount = ReservedAmount + {value}
            WHERE Id = {obligationId}
              AND PartnerId = {partnerId}
              AND Status = {nameof(ObligationStatus.Active)}
              AND OutstandingAmount - ReservedAmount >= {value}
            """,
            cancellationToken
        );
        return rows == 1;
    }

    /// <summary>
    /// Loads the obligation for update (<c>UPDLOCK</c>): other writers wait until the transaction ends,
    /// and the row read is the latest committed version even under READ COMMITTED SNAPSHOT.
    /// </summary>
    public Task<Obligation?> LockAsync(int obligationId, CancellationToken cancellationToken) =>
        db
            .Obligations.FromSql($"SELECT * FROM dbo.Obligations WITH (UPDLOCK, ROWLOCK) WHERE Id = {obligationId}")
            .SingleOrDefaultAsync(cancellationToken);
}
