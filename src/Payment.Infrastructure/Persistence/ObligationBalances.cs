using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Payment.Application.Abstractions;
using Payment.Domain;
using Payment.Domain.Obligations;

namespace Payment.Infrastructure.Persistence;

/// <summary>SQL Server implementation of <see cref="IObligationBalances"/>. See ADR 0004.</summary>
internal sealed class ObligationBalances(PaymentsDbContext db) : IObligationBalances
{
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

    public Task<Obligation?> LockAsync(int obligationId, CancellationToken cancellationToken) =>
        db
            .Obligations.FromSql($"SELECT * FROM dbo.Obligations WITH (UPDLOCK, ROWLOCK) WHERE Id = {obligationId}")
            .SingleOrDefaultAsync(cancellationToken);
}
