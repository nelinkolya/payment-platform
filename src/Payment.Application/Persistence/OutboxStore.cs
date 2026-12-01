using Microsoft.EntityFrameworkCore;

namespace Payment.Application.Persistence;

/// <summary>
/// Claiming outbox messages safely when several dispatchers (requests, workers, instances) compete. A claim
/// returns a fresh token; every later update of the message must present it (ADR 0006).
/// </summary>
public sealed class OutboxStore(PaymentsDbContext db, TimeProvider time)
{
    /// <summary>Claims one message by id if it is unprocessed and not leased to another dispatcher.</summary>
    public async Task<Guid?> TryClaimAsync(long messageId, TimeSpan lease, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var token = Guid.NewGuid();
        var rows = await db.Database.ExecuteSqlAsync(
            $"""
            UPDATE dbo.OutboxMessages
            SET LockedUntil = {now + lease}, ClaimToken = {token}
            WHERE Id = {messageId}
              AND ProcessedAt IS NULL
              AND (LockedUntil IS NULL OR LockedUntil < {now})
            """,
            cancellationToken
        );
        return rows == 1 ? token : null;
    }

    /// <summary>
    /// Claims the oldest due message. One at a time: each claim gets a full lease for one provider call.
    /// </summary>
    public async Task<(long Id, Guid Token)?> ClaimNextDueAsync(TimeSpan lease, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var token = Guid.NewGuid();
        // Oldest due first. UPDLOCK + READPAST: a row another dispatcher is claiming right now is skipped,
        // not waited for, so concurrent workers split the work instead of queueing on the same message.
        var ids = await db
            .Database.SqlQuery<long>(
                $"""
                WITH next AS (
                    SELECT TOP (1) Id, LockedUntil, ClaimToken
                    FROM dbo.OutboxMessages WITH (UPDLOCK, READPAST, ROWLOCK)
                    WHERE ProcessedAt IS NULL
                      AND NextAttemptAt <= {now}
                      AND (LockedUntil IS NULL OR LockedUntil < {now})
                    ORDER BY NextAttemptAt, Id
                )
                UPDATE next
                SET LockedUntil = {now + lease}, ClaimToken = {token}
                OUTPUT inserted.Id AS [Value]
                """
            )
            .ToListAsync(cancellationToken);
        return ids.Count == 1 ? (ids[0], token) : null;
    }
}
