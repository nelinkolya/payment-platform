using System.Data;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Payment.Application.Idempotency;
using Payment.Infrastructure.Persistence.Configurations;
using Payment.TestInfrastructure;

namespace Payment.ConcurrencyTests.Investigation;

/// <summary>
/// Phase 3 investigation: why "if (!await AnyAsync(key)) Insert(key)" does not make a key unique,
/// and what does. Ten identical requests per round register the same key at the same moment.
/// </summary>
/// <remarks>Explicit. Run with <c>dotnet test --project tests/ConcurrencyTests -- --explicit only</c>.</remarks>
[Collection(SqlServerTestGroup.Name)]
public sealed class CheckThenInsertInvestigation(SqlServerFixture sqlServer)
{
    private enum Result
    {
        /// <summary>This request registered the key.</summary>
        Inserted,

        /// <summary>The pre-check saw the key and replayed it.</summary>
        SawExisting,

        /// <summary>The insert lost on the unique index and the winner was read and replayed.</summary>
        LostAndReplayed,

        /// <summary>Unhandled 2601/2627: the client would get a 500.</summary>
        DuplicateKeyError,

        /// <summary>1205: chosen as deadlock victim.</summary>
        Deadlock,

        Error,
    }

    private sealed record Variant(
        string Key,
        string Name,
        bool UniqueIndex,
        Func<string, string, Task<Result>> Register
    );

    private static readonly Variant[] Variants =
    [
        new(
            "check-then-insert",
            "AnyAsync, then Insert · no unique index",
            false,
            CheckThenInsert(IsolationLevel.ReadCommitted)
        ),
        new(
            "check-then-insert-index",
            "AnyAsync, then Insert · unique index",
            true,
            CheckThenInsert(IsolationLevel.ReadCommitted)
        ),
        new(
            "check-then-insert-serializable",
            "AnyAsync, then Insert · SERIALIZABLE, no index",
            false,
            CheckThenInsert(IsolationLevel.Serializable)
        ),
        new("insert-first", "Insert first · unique index · on 2601 read the winner", true, InsertFirst),
    ];

    [Fact(Explicit = true)]
    [Trait("Category", "Investigation")]
    public async Task Compare_key_registration_strategies()
    {
        const int rounds = 20;
        const int concurrency = 10;
        var ct = TestContext.Current.CancellationToken;
        var report = new StringBuilder();
        var inv = CultureInfo.InvariantCulture;
        report.AppendLine(
            inv,
            $"{rounds} rounds × {concurrency} identical requests registering one key (correct: exactly 1 row, every request answered)."
        );
        report.AppendLine();
        report.AppendLine(
            "| Strategy | Rounds with duplicate rows | Rows per round (avg / max) | Inserted / saw existing / lost and replayed | Unhandled duplicate-key errors | Deadlocks | Latency p50 / p95 ms |"
        );
        report.AppendLine("|---|---|---|---|---|---|---|");

        foreach (var variant in Variants)
        {
            var database = await ScenarioDatabase.CreateAsync(
                sqlServer,
                "keys_" + variant.Key,
                new DatabaseSettings(true, false, true),
                ct
            );
            if (!variant.UniqueIndex)
            {
                await database.ExecuteAsync(
                    $"DROP INDEX {IdempotencyRecordConfiguration.ScopeIndex} ON dbo.IdempotencyRecords;",
                    ct
                );
            }

            var results = new List<(Result Result, double Ms)>();
            var rowsPerRound = new List<int>();
            for (var round = -1; round < rounds; round++) // round -1 is a warm-up
            {
                var key = Guid.NewGuid().ToString();
                var attempts = await Concurrently.RunAsync(concurrency, async _ =>
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    var result = await Classify(() => variant.Register(database.ConnectionString, key));
                    return (result, watch.Elapsed.TotalMilliseconds);
                });
                if (round < 0)
                {
                    continue;
                }

                results.AddRange(attempts);
                rowsPerRound.Add(await CountRowsAsync(database.ConnectionString, key, ct));
            }

            var latencies = results.Select(r => r.Ms).Order().ToArray();
            int Count(Result r) => results.Count(x => x.Result == r);
            report.AppendLine(
                inv,
                $"| {variant.Name} | {rowsPerRound.Count(r => r > 1)}/{rounds} | {rowsPerRound.Average():0.0} / {rowsPerRound.Max()} | {Count(Result.Inserted)} / {Count(Result.SawExisting)} / {Count(Result.LostAndReplayed)} | {Count(Result.DuplicateKeyError)} | {Count(Result.Deadlock)} | {Percentile(latencies, 0.5):0} / {Percentile(latencies, 0.95):0} |"
            );
        }

        var path = Path.Combine(AppContext.BaseDirectory, "check-then-insert-investigation.md");
        await File.WriteAllTextAsync(path, report.ToString(), ct);
        TestContext.Current.TestOutputHelper?.WriteLine(report.ToString());
    }

    /// <summary>
    /// Every variant runs in a transaction and, after registering the key, keeps it open for this long:
    /// the rest of the production transaction (reserve the amount, insert the payment). Without it the
    /// variants would differ by transaction shape, not by strategy.
    /// </summary>
    private const string RestOfTransaction = "WAITFOR DELAY '00:00:00.010'";

    /// <summary>The intuitive version: ask first, insert if absent.</summary>
    private static Func<string, string, Task<Result>> CheckThenInsert(IsolationLevel isolation) =>
        async (connectionString, key) =>
        {
            await using var db = new PlainContext(PlainContext.Options(connectionString));
            await using var tx = await db.Database.BeginTransactionAsync(isolation);
            var exists = await db.Set<IdempotencyRecord>()
                .AnyAsync(r =>
                    r.PartnerId == 1 && r.Operation == IdempotencyKeys.CreatePaymentOperation && r.Key == key
                );
            if (exists)
            {
                return Result.SawExisting;
            }

            db.Add(NewRecord(key));
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync(RestOfTransaction);
            await tx.CommitAsync();
            return Result.Inserted;
        };

    /// <summary>
    /// The production approach: insert first and let the unique index decide. A loser blocks on the key
    /// until the winner's transaction ends, gets 2601, rolls back and replays the winner's record.
    /// </summary>
    private static async Task<Result> InsertFirst(string connectionString, string key)
    {
        await using var db = new PlainContext(PlainContext.Options(connectionString));
        await using (var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            try
            {
                db.Add(NewRecord(key));
                await db.SaveChangesAsync();
                await db.Database.ExecuteSqlRawAsync(RestOfTransaction);
                await tx.CommitAsync();
                return Result.Inserted;
            }
            catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
            {
                await tx.RollbackAsync();
            }
        }

        db.ChangeTracker.Clear();
        await db.Set<IdempotencyRecord>()
            .AsNoTracking()
            .SingleAsync(r =>
                r.PartnerId == 1 && r.Operation == IdempotencyKeys.CreatePaymentOperation && r.Key == key
            );
        return Result.LostAndReplayed;
    }

    private static IdempotencyRecord NewRecord(string key) =>
        new(
            1,
            IdempotencyKeys.CreatePaymentOperation,
            key,
            new byte[32],
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            TimeSpan.FromHours(24)
        );

    private static async Task<Result> Classify(Func<Task<Result>> attempt)
    {
        try
        {
            return await attempt();
        }
#pragma warning disable CA1031 // An investigation classifies every failure.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            for (var e = ex; e is not null; e = e.InnerException)
            {
                if (e is SqlException sql)
                {
                    return sql.Number switch
                    {
                        2601 or 2627 => Result.DuplicateKeyError,
                        1205 => Result.Deadlock,
                        _ => Result.Error,
                    };
                }
            }

            return Result.Error;
        }
    }

    private static async Task<int> CountRowsAsync(string connectionString, string key, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM dbo.IdempotencyRecords WHERE [Key] = @k";
        command.Parameters.AddWithValue("@k", key);
        return (int)(await command.ExecuteScalarAsync(ct))!;
    }

    private static double Percentile(double[] sorted, double p) =>
        sorted.Length == 0 ? 0 : sorted[(int)Math.Min(sorted.Length - 1, Math.Ceiling(p * sorted.Length) - 1)];
}
