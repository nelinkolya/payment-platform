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

    public async Task<string> MeasureAsync(IReadOnlyList<int> sizes, TextWriter log, CancellationToken ct)
    {
        var reads = new ReadCounter();
        await using var provider = Measurer.CreateServices(connectionString, PartnerId, reads);

        var report = new StringBuilder();
        report.AppendLine(
            "| Published rows | Plan | Operators | Idle poll after a burst: reads (ghosts in pending index) | Idle poll once ghosts are cleaned: reads | median ms | Poll publishing 200: reads |"
        );
        report.AppendLine("|---:|---|---|---:|---:|---:|---:|");

        foreach (var size in sizes)
        {
            await ExecuteAsync("TRUNCATE TABLE dbo.Notifications", ct);
            await ClearPlanCacheAsync(ct);

            var watch = Stopwatch.StartNew();
            for (var count = 0; count < size; count += Batch)
            {
                await InsertPendingAsync(Batch, ct);
                await PollAsync(provider, ct);
            }

            log.WriteLine($"{size:N0} published rows in {watch.Elapsed.TotalSeconds:N0} s");

            await AppendAsync(report, provider, reads, size, "kept from growing the table", ct);
            await ClearPlanCacheAsync(ct);
            await AppendAsync(report, provider, reads, size, "compiled afresh at this size", ct);
        }

        return report.ToString();
    }

    private async Task AppendAsync(
        StringBuilder report,
        IServiceProvider provider,
        ReadCounter reads,
        int size,
        string plan,
        CancellationToken ct
    )
    {
        await PollAsync(provider, ct); // compiles the plan if there is none; warms the buffer pool
        var operators = await PlanOperatorsAsync(ct);
        var ghosts = await PendingIndexGhostsAsync(ct);
        var afterBurst = await RunAsync(provider, reads, beforeEach: null, ct);
        // The publisher removes every row from the filtered index (PublishedAt set): those entries stay as ghost
        // records (version ghosts under read committed snapshot) until SQL Server's background cleanup removes
        // them, and a scan reads through them.
        await WaitForGhostCleanupAsync(ct);
        var idle = await RunAsync(provider, reads, beforeEach: null, ct);

        // A full batch, re-armed before every run outside the counted connection: the same 200 rows each time.
        await InsertPendingAsync(Batch, ct);
        await PollAsync(provider, ct);
        var busy = await RunAsync(
            provider,
            reads,
            beforeEach: () =>
                ExecuteAsync(
                    $"UPDATE dbo.Notifications SET PublishedAt = NULL WHERE Id > (SELECT MAX(Id) - {Batch} FROM dbo.Notifications)",
                    ct
                ),
            ct
        );

        report.AppendLine(
            CultureInfo.InvariantCulture,
            $"| {size:N0} | {plan} | {operators} | {afterBurst.Reads:N0} ({ghosts:N0}) | {idle.Reads:N0} | {idle.Ms:N2} | {busy.Reads:N0} |"
        );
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

    private async Task WaitForGhostCleanupAsync(CancellationToken ct)
    {
        for (var i = 0; i < 120 && await PendingIndexGhostsAsync(ct) > 0; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
    }

    private Task InsertPendingAsync(int rows, CancellationToken ct) =>
        ExecuteAsync(
            $"""
            INSERT INTO dbo.Notifications (PartnerId, Kinds, CreatedAt)
            SELECT TOP ({rows}) {PartnerId}, 3, SYSUTCDATETIME() FROM sys.all_objects
            """,
            ct
        );

    /// <summary>This database's plans only (not the server's).</summary>
    private Task ClearPlanCacheAsync(CancellationToken ct) =>
        ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE", ct);

    /// <summary>The operators of the cached plan of the publisher's SELECT, e.g. "Clustered Index Scan PK_…".</summary>
    private async Task<string> PlanOperatorsAsync(CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand(
            """
            WITH XMLNAMESPACES (DEFAULT 'http://schemas.microsoft.com/sqlserver/2004/07/showplan'),
            poll AS (
                SELECT TOP 1 qp.query_plan
                FROM sys.dm_exec_query_stats AS qs
                CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) AS st
                CROSS APPLY sys.dm_exec_query_plan(qs.plan_handle) AS qp
                CROSS APPLY (SELECT CAST(value AS int) AS dbid FROM sys.dm_exec_plan_attributes(qs.plan_handle)
                             WHERE attribute = 'dbid') AS pa
                WHERE pa.dbid = DB_ID()
                  AND st.text LIKE '%SELECT TOP(@p) _n_._Id_, _n_._PartnerId_, _n_._Kinds_%'
                  AND st.text NOT LIKE '%XMLNAMESPACES%'
                ORDER BY qs.last_execution_time DESC
            )
            SELECT STRING_AGG(op, ' + ') WITHIN GROUP (ORDER BY op)
            FROM (
                SELECT DISTINCT r.value('@PhysicalOp', 'nvarchar(60)') + ' ' + o.value('@Index', 'nvarchar(128)') AS op
                FROM poll
                CROSS APPLY query_plan.nodes('//RelOp') AS a(r)
                CROSS APPLY r.nodes('./*/Object') AS b(o)
            ) AS ops
            """,
            connection
        );
        return await command.ExecuteScalarAsync(ct) as string ?? "(not in the plan cache)";
    }

    private async Task ExecuteAsync(string sql, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 600 };
        await command.ExecuteNonQueryAsync(ct);
    }
}
