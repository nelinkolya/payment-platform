using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Payment.Domain;
using Payment.Domain.Payments;

namespace Payment.ConcurrencyTests.Investigation;

public enum Outcome
{
    /// <summary>Reserved and the payment row inserted.</summary>
    Accepted,

    /// <summary>Correctly refused: not enough available amount.</summary>
    Rejected,

    /// <summary>Optimistic concurrency conflict (rowversion changed), given up.</summary>
    Conflict,

    /// <summary>SQL Server chose this transaction as a deadlock victim (error 1205), given up.</summary>
    Deadlock,

    /// <summary>SNAPSHOT isolation update conflict (error 3960), given up.</summary>
    UpdateConflict,

    /// <summary>A CHECK constraint refused the write (error 547).</summary>
    CheckViolation,

    Error,
}

public sealed record AttemptResult(Outcome Outcome, int Retries, TimeSpan Elapsed, string? Error = null);

/// <summary>Database settings a scenario needs.</summary>
public sealed record DatabaseSettings(bool ReadCommittedSnapshot, bool AllowSnapshot, bool CheckConstraints);

/// <summary>
/// One way to "reserve 300 on obligation X and insert the payment", run in its own connection/context,
/// exactly as one API request would.
/// </summary>
public sealed record Approach(
    string Key,
    string Name,
    DatabaseSettings Database,
    Func<string, int, Money, int, Task<AttemptResult>> Reserve
)
{
    public override string ToString() => Key;
}

public static class ReservationApproaches
{
    private const int OperatorId = 1; // acme / alice, from seed data
    private const int MaxRetries = 10;

    private static readonly DatabaseSettings Rcsi = new(true, false, false);
    private static readonly DatabaseSettings RcsiWithCheck = new(true, false, true);
    private static readonly DatabaseSettings LockingReadCommitted = new(false, false, false);
    private static readonly DatabaseSettings Snapshot = new(true, true, false);

    public static IReadOnlyList<Approach> All { get; } =
    [
        new(
            "naive-rc",
            "Naive read → modify → SaveChanges · READ COMMITTED (locking)",
            LockingReadCommitted,
            Naive(IsolationLevel.ReadCommitted)
        ),
        new("naive-rcsi", "Naive · READ COMMITTED SNAPSHOT", Rcsi, Naive(IsolationLevel.ReadCommitted)),
        new(
            "naive-check",
            "Naive · RCSI + CHECK (0 ≤ Reserved ≤ Outstanding)",
            RcsiWithCheck,
            Naive(IsolationLevel.ReadCommitted)
        ),
        new("naive-snapshot", "Naive · SNAPSHOT isolation", Snapshot, Naive(IsolationLevel.Snapshot)),
        new("serializable", "Naive · SERIALIZABLE", Rcsi, Naive(IsolationLevel.Serializable)),
        new(
            "serializable-retry",
            "Naive · SERIALIZABLE + retry on deadlock",
            Rcsi,
            Naive(IsolationLevel.Serializable, retryOn: Outcome.Deadlock)
        ),
        new("rowversion", "Optimistic rowversion", Rcsi, Optimistic(retry: false)),
        new("rowversion-retry", "Optimistic rowversion + re-read and retry", Rcsi, Optimistic(retry: true)),
        new("atomic-update", "Atomic conditional UPDATE", RcsiWithCheck, AtomicUpdate),
        new("updlock", "Pessimistic SELECT … WITH (UPDLOCK)", RcsiWithCheck, Pessimistic),
        new("semaphore-1", "SemaphoreSlim, one API instance", Rcsi, Semaphore(instances: 1)),
        new("semaphore-2", "SemaphoreSlim, two API instances", Rcsi, Semaphore(instances: 2)),
    ];

    /// <summary>Read the obligation, check and reserve in memory, save. The phase 1 code.</summary>
    private static Func<string, int, Money, int, Task<AttemptResult>> Naive(
        IsolationLevel isolation,
        Outcome? retryOn = null
    ) => (connectionString, obligationId, amount, _) => WithRetries(retryOn, async () =>
            {
                await using var db = new PlainContext(PlainContext.Options(connectionString));
                await using var tx = await db.Database.BeginTransactionAsync(isolation);
                var obligation = await db.Obligations.SingleAsync(o => o.Id == obligationId);
                db.Payments.Add(CustomerPayment.Create(obligation, OperatorId, amount, DateTimeOffset.UtcNow));
                await db.SaveChangesAsync();
                await tx.CommitAsync();
            });

    /// <summary>EF rowversion token: the UPDATE matches only the version that was read.</summary>
    private static Func<string, int, Money, int, Task<AttemptResult>> Optimistic(bool retry) =>
        (connectionString, obligationId, amount, _) => WithRetries(retry ? Outcome.Conflict : null, async () =>
            {
                await using var db = new VersionedContext(PlainContext.Options(connectionString));
                var obligation = await db.Obligations.SingleAsync(o => o.Id == obligationId);
                db.Payments.Add(CustomerPayment.Create(obligation, OperatorId, amount, DateTimeOffset.UtcNow));
                await db.SaveChangesAsync(); // one implicit transaction: UPDATE … WHERE RowVersion = @v; INSERT
            });

    /// <summary>Check and change in one statement; the row lock is taken by the UPDATE itself.</summary>
    private static Task<AttemptResult> AtomicUpdate(string connectionString, int obligationId, Money amount, int _) =>
        WithRetries(null, async () =>
        {
            await using var db = new PlainContext(PlainContext.Options(connectionString));
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            var rows = await db.Database.ExecuteSqlAsync(
                $"""
                UPDATE dbo.Obligations
                SET ReservedAmount = ReservedAmount + {amount.Amount}
                WHERE Id = {obligationId}
                  AND Status = 'Active'
                  AND OutstandingAmount - ReservedAmount >= {amount.Amount}
                """
            );
            if (rows == 0)
            {
                throw new DomainException("insufficient_available_amount", "Not enough available.");
            }

            await InsertPaymentAsync(db, obligationId, amount);
            await tx.CommitAsync();
        });

    /// <summary>
    /// Lock the row for update while reading it; concurrent requests queue on the lock and then read the
    /// committed value. UPDLOCK makes the read a locking read even under RCSI.
    /// </summary>
    private static Task<AttemptResult> Pessimistic(string connectionString, int obligationId, Money amount, int _) =>
        WithRetries(null, async () =>
        {
            await using var db = new PlainContext(PlainContext.Options(connectionString));
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            var obligation = await db
                .Obligations.FromSql($"SELECT * FROM dbo.Obligations WITH (UPDLOCK, ROWLOCK) WHERE Id = {obligationId}")
                .SingleAsync();
            db.Payments.Add(CustomerPayment.Create(obligation, OperatorId, amount, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        });

    /// <summary>
    /// Process-local lock around the naive code. "Instances" simulates several API processes, each with
    /// its own semaphore: requests are split between them.
    /// </summary>
    private static Func<string, int, Money, int, Task<AttemptResult>> Semaphore(int instances)
    {
        var semaphores = Enumerable.Range(0, instances).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
        var naive = Naive(IsolationLevel.ReadCommitted);
        return async (connectionString, obligationId, amount, index) =>
        {
            var semaphore = semaphores[index % instances];
            var started = DateTimeOffset.UtcNow;
            await semaphore.WaitAsync();
            try
            {
                var result = await naive(connectionString, obligationId, amount, index);
                return result with { Elapsed = DateTimeOffset.UtcNow - started };
            }
            finally
            {
                semaphore.Release();
            }
        };
    }

    private static Task<int> InsertPaymentAsync(DbContext db, int obligationId, Money amount)
    {
        var now = DateTimeOffset.UtcNow;
        return db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO dbo.Payments (Id, PartnerId, ObligationId, CreatedByOperatorId, Amount, Currency, Status, CreatedAt, UpdatedAt)
            SELECT {Guid.CreateVersion7(
                now
            )}, PartnerId, Id, {OperatorId}, {amount.Amount}, 'USD', 'Reserved', {now}, {now}
            FROM dbo.Obligations WHERE Id = {obligationId}
            """
        );
    }

    private static async Task<AttemptResult> WithRetries(Outcome? retryOn, Func<Task> attempt)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var retries = 0; ; retries++)
        {
            var outcome = await Classify(attempt);
            if (outcome.Outcome == retryOn && retries < MaxRetries)
            {
                continue;
            }

            return outcome with
            {
                Retries = retries,
                Elapsed = watch.Elapsed,
            };
        }
    }

    private static async Task<AttemptResult> Classify(Func<Task> attempt)
    {
        try
        {
            await attempt();
            return new AttemptResult(Outcome.Accepted, 0, TimeSpan.Zero);
        }
        catch (DomainException ex) when (ex.Code is "insufficient_available_amount")
        {
            return new AttemptResult(Outcome.Rejected, 0, TimeSpan.Zero);
        }
        catch (DbUpdateConcurrencyException)
        {
            return new AttemptResult(Outcome.Conflict, 0, TimeSpan.Zero);
        }
#pragma warning disable CA1031 // An investigation classifies every failure instead of crashing.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            var sql = Find<SqlException>(ex);
            var outcome = sql?.Number switch
            {
                1205 => Outcome.Deadlock,
                3960 => Outcome.UpdateConflict,
                547 => Outcome.CheckViolation,
                _ => Outcome.Error,
            };
            return new AttemptResult(outcome, 0, TimeSpan.Zero, outcome == Outcome.Error ? ex.Message : null);
        }
    }

    private static T? Find<T>(Exception? ex)
        where T : Exception
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            if (ex is T match)
            {
                return match;
            }
        }

        return null;
    }
}
