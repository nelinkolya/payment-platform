using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;

namespace Payment.LargeDataset;

/// <summary>
/// What index maintenance costs the hot write path: the rows one settled payment adds to the three busiest
/// append-only tables (dbo.Payments, dbo.InboxMessages, dbo.LedgerEntries), each insert measured on its own:
/// SQL Server's logical reads and writes of the statement (sys.dm_exec_query_stats) and wall time. Every round runs in a
/// transaction that is rolled back, so the data is the same for every round and for a later run on another schema.
/// Fills the inbox and the ledger first (one row per seeded payment, as the API would have), so their indexes have
/// the depth of a database with a million payments.
/// </summary>
internal sealed class WritesMeasurer(string connectionString)
{
    private const int Rounds = 3;
    private const int PaymentsPerRound = 1_000;
    private const int PartnerId = 1;

    private static readonly string[] Tables = ["Payments", "InboxMessages", "LedgerEntries"];

    public async Task<string> MeasureAsync(TextWriter log, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await FillAsync(connection, log, ct);
        var template = await TemplateAsync(connection, ct);

        // Per table, per round: the average per insert, as SQL Server counts it for the statement
        // (sys.dm_exec_query_stats; each INSERT is tagged, so it is found by its tag).
        var results = Tables.ToDictionary(t => t, _ => new List<(double Reads, double Writes, double Micros)>());
        for (var round = 0; round < Rounds; round++)
        {
            var ticks = Tables.ToDictionary(t => t, _ => 0L);
            var before = await QueryStatsAsync(connection, ct);
            await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct))
            {
                for (var i = 0; i < PaymentsPerRound; i++)
                {
                    var paymentId = Guid.CreateVersion7(DateTimeOffset.UtcNow);
                    foreach (var table in Tables)
                    {
                        await using var insert = Insert(table, paymentId, template, connection, transaction);
                        var watch = Stopwatch.StartNew();
                        await insert.ExecuteNonQueryAsync(ct);
                        ticks[table] += watch.ElapsedTicks;
                    }
                }

                await transaction.RollbackAsync(ct);
            }

            var after = await QueryStatsAsync(connection, ct);
            foreach (var table in Tables)
            {
                var runs = after.GetValueOrDefault(table).Executions - before.GetValueOrDefault(table).Executions;
                if (runs != PaymentsPerRound)
                {
                    throw new InvalidOperationException(
                        $"{table}: {runs} executions in the plan cache, expected {PaymentsPerRound}."
                    );
                }

                results[table]
                    .Add(
                        (
                            (double)(after.GetValueOrDefault(table).Reads - before.GetValueOrDefault(table).Reads)
                                / runs,
                            (double)(after.GetValueOrDefault(table).Writes - before.GetValueOrDefault(table).Writes)
                                / runs,
                            ticks[table] * 1_000_000.0 / Stopwatch.Frequency / runs
                        )
                    );
            }

            log.WriteLine($"Round {round + 1} of {Rounds} done");
        }

        var report = new StringBuilder();
        report.AppendLine(
            CultureInfo.InvariantCulture,
            $"{Rounds} rounds of {PaymentsPerRound:N0} settled payments, each round rolled back. Per insert: logical reads and writes (the round's average; the rounds' range in brackets), median of the rounds' average µs."
        );
        report.AppendLine();
        report.AppendLine("| Insert into | Rows in table | Nonclustered indexes | Logical reads | Writes | µs |");
        report.AppendLine("|---|---:|---:|---:|---:|---:|");
        foreach (var table in Tables)
        {
            var r = results[table];
            var (rows, indexes) = await TableShapeAsync(connection, table, ct);
            report.AppendLine(
                CultureInfo.InvariantCulture,
                $"| {table} | {rows:N0} | {indexes} | {Range(r.Select(x => x.Reads))} | {Range(r.Select(x => x.Writes))} | {r.Select(x => x.Micros).Order().ElementAt(Rounds / 2):N0} |"
            );
        }

        report.AppendLine();
        report.AppendLine("| Index | Pages | MB |");
        report.AppendLine("|---|---:|---:|");
        foreach (var (index, pages) in await IndexSizesAsync(connection, ct))
        {
            report.AppendLine(CultureInfo.InvariantCulture, $"| {index} | {pages:N0} | {pages * 8 / 1024.0:N1} |");
        }

        return report.ToString();
    }

    private static string Range(IEnumerable<double> values)
    {
        var list = values.Order().ToList();
        return string.Create(CultureInfo.InvariantCulture, $"{list[list.Count / 2]:N1} [{list[0]:N1}–{list[^1]:N1}]");
    }

    private static SqlCommand Insert(
        string table,
        Guid paymentId,
        Template template,
        SqlConnection connection,
        SqlTransaction transaction
    )
    {
        // The columns EF Core writes for these rows (see the API's command log), as single-row INSERTs.
        var command = table switch
        {
            "Payments" => new SqlCommand(
                """
                -- measure-writes:Payments
                INSERT INTO dbo.Payments (Id, Amount, CreatedAt, CreatedByOperatorId, Currency, FailureReason, Faster,
                    InstalmentId, MandateId, ObligationId, PartnerId, ProviderPaymentId, Status, UpdatedAt)
                VALUES (@id, 25.00, SYSUTCDATETIME(), @operator, 'USD', NULL, 0, NULL, NULL, @obligation, @partner,
                    @provider, 'Succeeded', SYSUTCDATETIME())
                """
            ),
            "InboxMessages" => new SqlCommand(
                """
                -- measure-writes:InboxMessages
                INSERT INTO dbo.InboxMessages (EventId, OccurredAt, Outcome, PaymentId, ReceivedAt, Type)
                VALUES (@event, SYSUTCDATETIME(), N'Succeeded', @id, SYSUTCDATETIME(), 'payment.succeeded')
                """
            ),
            _ => new SqlCommand(
                """
                -- measure-writes:LedgerEntries
                INSERT INTO dbo.LedgerEntries (Amount, CreatedAt, Currency, ObligationId, PartnerId, PaymentId, RefundId, Type)
                VALUES (25.00, SYSUTCDATETIME(), 'USD', @obligation, @partner, @id, NULL, N'PaymentSettled')
                """
            ),
        };
        command.Connection = connection;
        command.Transaction = transaction;
        command.Parameters.Add("@id", System.Data.SqlDbType.UniqueIdentifier).Value = paymentId;
        command.Parameters.Add("@operator", System.Data.SqlDbType.Int).Value = template.OperatorId;
        command.Parameters.Add("@obligation", System.Data.SqlDbType.Int).Value = template.ObligationId;
        command.Parameters.Add("@partner", System.Data.SqlDbType.Int).Value = PartnerId;
        command.Parameters.Add("@provider", System.Data.SqlDbType.NVarChar, 100).Value = $"pp_{paymentId:N}";
        command.Parameters.Add("@event", System.Data.SqlDbType.VarChar, 200).Value = $"evt_{paymentId:N}";
        return command;
    }

    private sealed record Template(int ObligationId, int OperatorId);

    private static async Task<Template> TemplateAsync(SqlConnection connection, CancellationToken ct)
    {
        await using var pick = new SqlCommand(
            $"""
            SELECT TOP 1 o.Id, op.Id FROM dbo.Obligations AS o
            JOIN dbo.Operators AS op ON op.PartnerId = o.PartnerId AND op.Code <> N'system'
            WHERE o.PartnerId = {PartnerId} ORDER BY o.Id
            """,
            connection
        );
        await using var reader = await pick.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            throw new InvalidOperationException(
                $"Partner {PartnerId} needs an obligation and an operator: seed first."
            );
        }

        return new Template(reader.GetInt32(0), reader.GetInt32(1));
    }

    /// <summary>Totals of the tagged INSERTs so far, by table.</summary>
    private static async Task<Dictionary<string, (long Executions, long Reads, long Writes)>> QueryStatsAsync(
        SqlConnection connection,
        CancellationToken ct
    )
    {
        await using var command = new SqlCommand(
            """
            SELECT SUBSTRING(st.text, CHARINDEX('measure-writes:', st.text) + 15,
                             CHARINDEX(CHAR(10), st.text, CHARINDEX('measure-writes:', st.text)) - CHARINDEX('measure-writes:', st.text) - 15),
                   SUM(qs.execution_count), SUM(qs.total_logical_reads), SUM(qs.total_logical_writes)
            FROM sys.dm_exec_query_stats AS qs
            CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) AS st
            CROSS APPLY (SELECT CAST(value AS int) AS dbid FROM sys.dm_exec_plan_attributes(qs.plan_handle)
                         WHERE attribute = 'dbid') AS pa
            WHERE pa.dbid = DB_ID() AND st.text LIKE '%-- measure-writes:%' AND st.text NOT LIKE '%dm_exec_query_stats%'
            GROUP BY SUBSTRING(st.text, CHARINDEX('measure-writes:', st.text) + 15,
                               CHARINDEX(CHAR(10), st.text, CHARINDEX('measure-writes:', st.text)) - CHARINDEX('measure-writes:', st.text) - 15)
            """,
            connection
        );
        var stats = new Dictionary<string, (long, long, long)>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            stats[reader.GetString(0).Trim()] = (reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
        }

        return stats;
    }

    /// <summary>
    /// One inbox event per finished payment and one ledger entry per settled one, for those that have none yet: in
    /// one transaction, so an interrupted fill leaves nothing half done and a rerun only adds what is missing.
    /// </summary>
    private static async Task FillAsync(SqlConnection connection, TextWriter log, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);
        await using var fill = new SqlCommand(
            """
            INSERT INTO dbo.InboxMessages (EventId, OccurredAt, Outcome, PaymentId, ReceivedAt, Type)
            SELECT 'evt_' + REPLACE(CONVERT(varchar(36), p.Id), '-', ''), p.UpdatedAt, p.Status, p.Id, p.UpdatedAt,
                   CASE p.Status WHEN 'Succeeded' THEN 'payment.succeeded' ELSE 'payment.failed' END
            FROM dbo.Payments AS p
            WHERE p.Status IN ('Succeeded', 'Failed')
              AND NOT EXISTS (SELECT 1 FROM dbo.InboxMessages AS m WHERE m.PaymentId = p.Id)
            ORDER BY p.UpdatedAt;
            DECLARE @inbox int = @@ROWCOUNT;

            INSERT INTO dbo.LedgerEntries (Amount, CreatedAt, Currency, ObligationId, PartnerId, PaymentId, RefundId, Type)
            SELECT p.Amount, p.UpdatedAt, p.Currency, p.ObligationId, p.PartnerId, p.Id, NULL, N'PaymentSettled'
            FROM dbo.Payments AS p
            WHERE p.Status = 'Succeeded'
              AND NOT EXISTS (SELECT 1 FROM dbo.LedgerEntries AS e WHERE e.PaymentId = p.Id AND e.Type = N'PaymentSettled')
            ORDER BY p.UpdatedAt;
            SELECT @inbox, @@ROWCOUNT;
            """,
            connection,
            transaction
        )
        {
            CommandTimeout = 1_800,
        };
        long inbox,
            ledger;
        await using (var reader = await fill.ExecuteReaderAsync(ct))
        {
            await reader.ReadAsync(ct);
            (inbox, ledger) = (reader.GetInt32(0), reader.GetInt32(1));
        }

        await transaction.CommitAsync(ct);
        if (inbox + ledger > 0)
        {
            log.WriteLine(
                $"Filled {inbox:N0} inbox events and {ledger:N0} ledger entries in {watch.Elapsed.TotalSeconds:N0} s"
            );
        }
    }

    private static async Task<(long Rows, int Indexes)> TableShapeAsync(
        SqlConnection connection,
        string table,
        CancellationToken ct
    )
    {
        await using var command = new SqlCommand(
            """
            SELECT (SELECT SUM(row_count) FROM sys.dm_db_partition_stats WHERE object_id = OBJECT_ID(@table) AND index_id IN (0, 1)),
                   (SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(@table) AND type = 2)
            """,
            connection
        );
        command.Parameters.AddWithValue("@table", "dbo." + table);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return (reader.GetInt64(0), reader.GetInt32(1));
    }

    /// <summary>Every index of the three tables, with its size.</summary>
    private static async Task<List<(string Index, long Pages)>> IndexSizesAsync(
        SqlConnection connection,
        CancellationToken ct
    )
    {
        await using var command = new SqlCommand(
            """
            SELECT OBJECT_NAME(i.object_id) + '.' + i.name, SUM(ps.used_page_count)
            FROM sys.indexes AS i
            JOIN sys.dm_db_partition_stats AS ps ON ps.object_id = i.object_id AND ps.index_id = i.index_id
            WHERE i.object_id IN (OBJECT_ID('dbo.Payments'), OBJECT_ID('dbo.InboxMessages'), OBJECT_ID('dbo.LedgerEntries'))
            GROUP BY i.object_id, i.name
            ORDER BY OBJECT_NAME(i.object_id), i.name
            """,
            connection
        );
        var sizes = new List<(string, long)>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            sizes.Add((reader.GetString(0), reader.GetInt64(1)));
        }

        return sizes;
    }
}
