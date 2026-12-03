using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Notifications;

namespace Payment.LargeDataset;

/// <summary>
/// The live-updates publisher's poll (<see cref="NotificationStore.PublishPendingAsync"/>, every 250 ms) on a table
/// of published notifications, grown the way the API grows it: rows inserted and published in batches, so SQL
/// Server keeps, recompiles or replaces the poll's plan as it would in a running API. Then the same poll with a
/// plan compiled afresh at that size. Logical reads come from the session counter (as in <see cref="Measurer"/>);
/// the plan's operators come from the plan cache. Empties dbo.Notifications of the …Large database first.
/// </summary>
internal sealed class NotificationsMeasurer(string connectionString)
{
    private const int Runs = 5;
    private const int Batch = 200; // NotificationOptions.BatchSize
    private const int PartnerId = 1;

    /// <summary>Ghost cleanup counts as done at this many: one ghost record was seen to stay for minutes.</summary>
    private const int Settled = 1;

    public async Task<string> MeasureAsync(IReadOnlyList<int> sizes, TextWriter log, CancellationToken ct)
    {
        var reads = new ReadCounter();
        await using var provider = Measurer.CreateServices(connectionString, PartnerId, reads);

        var report = new StringBuilder();
        // Under read committed snapshot a published row leaves a version ghost; the dev database has it on.
        report.AppendLine(
            CultureInfo.InvariantCulture,
            $"Read committed snapshot: {(await ScalarAsync<bool>("SELECT is_read_committed_snapshot_on FROM sys.databases WHERE database_id = DB_ID()", ct) ? "on" : "off")}. Reads: the largest of {Runs} polls."
        );
        report.AppendLine();
        report.AppendLine(
            "| Published rows | Poll plan | Poll operators | Idle poll right after growing: reads (ghosts before) | Idle poll, ghosts cleaned: reads (ghosts left) | median ms | Poll publishing 200: reads | Mark-published operators |"
        );
        report.AppendLine("|---:|---|---|---:|---:|---:|---:|---|");

        foreach (var size in sizes)
        {
            await ExecuteAsync("TRUNCATE TABLE dbo.Notifications", ct);
            await ClearPlanCacheAsync(ct);

            var watch = Stopwatch.StartNew();
            for (var count = 0; count < size; count += Batch)
            {
                await InsertPendingAsync(Math.Min(Batch, size - count), ct);
                await PollAsync(provider, ct);
            }

            log.WriteLine($"{size:N0} published rows in {watch.Elapsed.TotalSeconds:N0} s");

            // The plan SQL Server kept while the table grew, right after the growth burst and once its ghosts are
            // cleaned. The publisher removes every row from the filtered index (PublishedAt set): those entries stay
            // as ghost records (version ghosts under read committed snapshot) until SQL Server's background cleanup
            // removes them, and a scan of the index reads through them.
            await PollAsync(provider, ct);
            var keptOperators = await PlanOperatorsAsync(NotificationStore.PendingTag, ct);
            var ghosts = await PendingIndexGhostsAsync(ct);
            var afterBurst = await RunAsync(provider, reads, beforeEach: null, ct);
            var keptIdle = await IdleOnceCleanedAsync(provider, reads, log, ct);
            var keptBusy = await BusyAsync(provider, reads, ct);
            report.AppendLine(
                CultureInfo.InvariantCulture,
                $"| {size:N0} | kept from growing the table | {keptOperators} | {afterBurst.Reads:N0} ({ghosts:N0}) | {keptIdle.Text} | {keptIdle.Ms:N2} | {keptBusy.Reads:N0} | {keptBusy.Operators} |"
            );

            // The same table with the poll compiled afresh at this size.
            await ClearPlanCacheAsync(ct);
            await PollAsync(provider, ct);
            var freshOperators = await PlanOperatorsAsync(NotificationStore.PendingTag, ct);
            var freshIdle = await IdleOnceCleanedAsync(provider, reads, log, ct);
            var freshBusy = await BusyAsync(provider, reads, ct);
            report.AppendLine(
                CultureInfo.InvariantCulture,
                $"| {size:N0} | compiled afresh at this size | {freshOperators} | – | {freshIdle.Text} | {freshIdle.Ms:N2} | {freshBusy.Reads:N0} | {freshBusy.Operators} |"
            );
        }

        return report.ToString();
    }

    private async Task<(string Text, double Ms)> IdleOnceCleanedAsync(
        IServiceProvider provider,
        ReadCounter reads,
        TextWriter log,
        CancellationToken ct
    )
    {
        var left = await WaitForGhostCleanupAsync(ct);
        var idle = await RunAsync(provider, reads, beforeEach: null, ct);
        if (left > Settled)
        {
            log.WriteLine($"Ghost cleanup did not finish: {left:N0} ghost records left");
        }

        return (string.Create(CultureInfo.InvariantCulture, $"{idle.Reads:N0} ({left:N0})"), idle.Ms);
    }

    /// <summary>A full batch, re-armed before every poll outside the counted connection: the same 200 rows.</summary>
    private async Task<(long Reads, string Operators)> BusyAsync(
        IServiceProvider provider,
        ReadCounter reads,
        CancellationToken ct
    )
    {
        await InsertPendingAsync(Batch, ct);
        await PollAsync(provider, ct);
        var busy = await RunAsync(
            provider,
            reads,
            beforeEach: async () =>
            {
                var rearmed = await ExecuteAsync(
                    $"UPDATE dbo.Notifications SET PublishedAt = NULL WHERE Id > (SELECT MAX(Id) - {Batch} FROM dbo.Notifications)",
                    ct
                );
                if (rearmed != Batch)
                {
                    throw new InvalidOperationException($"Re-armed {rearmed} notifications, expected {Batch}.");
                }
            },
            ct
        );
        return (busy.Reads, await PlanOperatorsAsync(NotificationStore.MarkPublishedTag, ct));
    }

    private static async Task<(long Reads, double Ms)> RunAsync(
        IServiceProvider provider,
        ReadCounter reads,
        Func<Task>? beforeEach,
        CancellationToken ct
    )
    {
        var runs = new List<(long Reads, double Ms)>();
        for (var i = 0; i < Runs; i++)
        {
            if (beforeEach is not null)
            {
                await beforeEach();
            }

            reads.Reset();
            var watch = Stopwatch.StartNew();
            await PollAsync(provider, ct);
            runs.Add((reads.Total, watch.Elapsed.TotalMilliseconds));
        }

        var median = runs.OrderBy(r => r.Ms).ElementAt(Runs / 2).Ms;
        // Reads of one plan are the same in every run; the largest is shown in case one differs.
        return (runs.Max(r => r.Reads), median);
    }

    private static async Task PollAsync(IServiceProvider provider, CancellationToken ct)
    {
        await using var scope = provider.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<NotificationStore>()
            .PublishPendingAsync(Batch, (_, _) => Task.CompletedTask, ct);
    }

    private async Task<long> PendingIndexGhostsAsync(CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand(
            """
            SELECT COALESCE(SUM(ps.ghost_record_count + ps.version_ghost_record_count), 0)
            FROM sys.indexes AS i
            CROSS APPLY sys.dm_db_index_physical_stats(DB_ID(), i.object_id, i.index_id, NULL, 'DETAILED') AS ps
            WHERE i.object_id = OBJECT_ID('dbo.Notifications') AND i.name = 'IX_Notifications_Pending'
            """,
            connection
        );
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    /// <returns>The ghost records left: at most <see cref="Settled"/> unless cleanup took longer than two minutes.</returns>
    private async Task<long> WaitForGhostCleanupAsync(CancellationToken ct)
    {
        for (var i = 0; ; i++)
        {
            var ghosts = await PendingIndexGhostsAsync(ct);
            if (ghosts <= Settled || i == 120)
            {
                return ghosts;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
    }

    private Task<int> InsertPendingAsync(int rows, CancellationToken ct) =>
        ExecuteAsync(
            $"""
            INSERT INTO dbo.Notifications (PartnerId, Kinds, CreatedAt)
            SELECT TOP ({rows}) {PartnerId}, 3, SYSUTCDATETIME() FROM sys.all_objects
            """,
            ct
        );

    /// <summary>This database's plans only (not the server's).</summary>
    private Task<int> ClearPlanCacheAsync(CancellationToken ct) =>
        ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE", ct);

    /// <summary>The operators of the cached plan of a tagged statement, e.g. "Clustered Index Scan PK_…".</summary>
    private async Task<string> PlanOperatorsAsync(string tag, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand(
            """
            WITH XMLNAMESPACES (DEFAULT 'http://schemas.microsoft.com/sqlserver/2004/07/showplan'),
            statement AS (
                SELECT TOP 1 qp.query_plan
                FROM sys.dm_exec_query_stats AS qs
                CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) AS st
                CROSS APPLY sys.dm_exec_query_plan(qs.plan_handle) AS qp
                CROSS APPLY (SELECT CAST(value AS int) AS dbid FROM sys.dm_exec_plan_attributes(qs.plan_handle)
                             WHERE attribute = 'dbid') AS pa
                WHERE pa.dbid = DB_ID() AND st.text LIKE '%-- ' + @tag + '%' -- after sp_executesql's "(@p int)"
                ORDER BY qs.last_execution_time DESC
            )
            SELECT STRING_AGG(op, ' + ') WITHIN GROUP (ORDER BY op)
            FROM (
                SELECT DISTINCT r.value('@PhysicalOp', 'nvarchar(60)') + ' ' + o.value('@Index', 'nvarchar(128)') AS op
                FROM statement
                CROSS APPLY query_plan.nodes('//RelOp') AS a(r)
                CROSS APPLY r.nodes('./*/Object') AS b(o)
            ) AS ops
            """,
            connection
        );
        command.Parameters.AddWithValue("@tag", tag);
        return await command.ExecuteScalarAsync(ct) as string ?? "(not in the plan cache)";
    }

    private async Task<T> ScalarAsync<T>(string sql, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync(ct))!;
    }

    private async Task<int> ExecuteAsync(string sql, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 600 };
        return await command.ExecuteNonQueryAsync(ct);
    }
}
