using System.Data;
using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Payment.Application.Persistence;

namespace Payment.LargeDataset;

/// <summary>
/// Fills a <c>…Large</c> database with the production schema and a lot of payments, for list measurements only
/// (phase 5b). Bulk inserts, no domain logic: obligation balances are not reconciled with the payments, so the
/// ledger/balance invariants do not hold here and this data must never be used for money tests.
/// </summary>
internal sealed class Seeder(string connectionString, TextWriter log)
{
    private static readonly string[] FirstNames =
    [
        "James",
        "Mary",
        "Robert",
        "Patricia",
        "John",
        "Jennifer",
        "Michael",
        "Linda",
        "David",
        "Elizabeth",
        "William",
        "Barbara",
        "Richard",
        "Susan",
        "Joseph",
        "Jessica",
        "Thomas",
        "Sarah",
        "Carlos",
        "Karen",
        "Daniel",
        "Nancy",
        "Matthew",
        "Lisa",
        "Anthony",
        "Betty",
        "Mark",
        "Margaret",
        "Donald",
        "Sandra",
        "Steven",
        "Ashley",
        "Paul",
        "Kimberly",
        "Andrew",
        "Emily",
        "Joshua",
        "Donna",
        "Kenneth",
        "Michelle",
    ];

    private static readonly string[] LastNames =
    [
        "Smith",
        "Johnson",
        "Williams",
        "Brown",
        "Jones",
        "Garcia",
        "Miller",
        "Davis",
        "Rodriguez",
        "Martinez",
        "Hernandez",
        "Lopez",
        "Gonzalez",
        "Wilson",
        "Anderson",
        "Thomas",
        "Taylor",
        "Moore",
        "Jackson",
        "Martin",
        "Lee",
        "Perez",
        "Thompson",
        "White",
        "Harris",
        "Sanchez",
        "Clark",
        "Ramirez",
        "Lewis",
        "Robinson",
        "Walker",
        "Young",
        "Allen",
        "King",
        "Wright",
        "Scott",
        "Torres",
        "Nguyen",
        "Hill",
        "Flores",
    ];

    public async Task SeedAsync(int payments, int customers, int obligations, CancellationToken cancellationToken)
    {
        var total = Stopwatch.StartNew();
        await using (var db = NewContext())
        {
            await db.Database.MigrateAsync(cancellationToken);
        }

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        if (await ScalarAsync<int>(connection, "SELECT COUNT(*) FROM dbo.Payments", cancellationToken) > 1_000)
        {
            throw new InvalidOperationException("The database already has payments; run 'reset' first.");
        }

        var random = new Random(20261201); // reproducible: the same data on every run
        // Dashboard operators only: the system operator authors scheduled debits (ADR 0016), not seeded payments.
        var operators = await ReadPairsAsync(
            connection,
            "SELECT Id, PartnerId FROM dbo.Operators WHERE Code <> 'system'",
            cancellationToken
        );

        // Customers: 90 % acme (partner 1), 10 % globex (partner 2), so one partner has most of the data.
        var customerTable = new DataTable();
        customerTable.Columns.Add("PartnerId", typeof(int));
        customerTable.Columns.Add("FullName", typeof(string));
        customerTable.Columns.Add("Email", typeof(string));
        for (var i = 0; i < customers; i++)
        {
            var first = FirstNames[random.Next(FirstNames.Length)];
            var last = LastNames[random.Next(LastNames.Length)];
            customerTable.Rows.Add(
                i % 10 == 9 ? 2 : 1,
                $"{first} {last}",
                $"{first}.{last}.{i}@example.com".ToLowerInvariant()
            );
        }

        await BulkAsync(connection, "dbo.Customers", customerTable, cancellationToken);
        var customerIds = await ReadPairsAsync(
            connection,
            "SELECT Id, PartnerId FROM dbo.Customers WHERE Email LIKE '%@example.com' AND Id >= 1000",
            cancellationToken
        );
        log.WriteLine($"{customerIds.Count:N0} customers");

        var now = DateTimeOffset.UtcNow;
        var obligationTable = new DataTable();
        foreach (
            var (name, type) in new[]
            {
                ("PartnerId", typeof(int)),
                ("CustomerId", typeof(int)),
                ("Reference", typeof(string)),
                ("PrincipalAmount", typeof(decimal)),
                ("OutstandingAmount", typeof(decimal)),
                ("ReservedAmount", typeof(decimal)),
                ("Status", typeof(string)),
                ("CreatedAt", typeof(DateTimeOffset)),
            }
        )
        {
            obligationTable.Columns.Add(name, type);
        }

        for (var i = 0; i < obligations; i++)
        {
            var (customerId, partnerId) = customerIds[random.Next(customerIds.Count)];
            obligationTable.Rows.Add(
                partnerId,
                customerId,
                $"LG-{i:D7}",
                1_000_000m,
                1_000_000m,
                0m,
                "Active",
                now.AddDays(-800)
            );
        }

        await BulkAsync(connection, "dbo.Obligations", obligationTable, cancellationToken);
        var obligationIds = await ReadPairsAsync(
            connection,
            "SELECT Id, PartnerId FROM dbo.Obligations WHERE Reference LIKE 'LG-%'",
            cancellationToken
        );
        log.WriteLine($"{obligationIds.Count:N0} obligations");

        // Payments, in batches: UUIDv7 ids from their own CreatedAt (time-ordered, as the domain makes them),
        // spread over two years; statuses roughly as a busy system would have them.
        const int batch = 100_000;
        var written = 0;
        while (written < payments)
        {
            var table = PaymentsTable();
            var count = Math.Min(batch, payments - written);
            for (var i = 0; i < count; i++)
            {
                var (obligationId, partnerId) = obligationIds[random.Next(obligationIds.Count)];
                var createdAt = now.AddSeconds(-random.NextDouble() * 730 * 24 * 3600);
                var status = random.Next(100) switch
                {
                    < 80 => "Succeeded",
                    < 90 => "Failed",
                    < 96 => "Processing",
                    < 99 => "Unknown",
                    _ => "Reserved",
                };
                var id = Guid.CreateVersion7(createdAt);
                var amount = Math.Round((decimal)(random.NextDouble() * 990 + 10), 2);
                var operatorId = operators.First(o => o.Second == partnerId).First;
                table.Rows.Add(
                    id,
                    partnerId,
                    obligationId,
                    operatorId,
                    amount,
                    "USD",
                    status,
                    status is "Reserved" or "Unknown" ? null : Guid.NewGuid().ToString("D"),
                    status == "Failed" ? "insufficient_funds" : null,
                    createdAt,
                    createdAt.AddSeconds(2)
                );
            }

            await BulkAsync(connection, "dbo.Payments", table, cancellationToken);
            written += count;
            log.WriteLine($"{written:N0} / {payments:N0} payments ({total.Elapsed.TotalSeconds:N0} s)");
        }

        await using (var stats = new SqlCommand("UPDATE STATISTICS dbo.Payments WITH FULLSCAN", connection))
        {
            stats.CommandTimeout = 600;
            await stats.ExecuteNonQueryAsync(cancellationToken);
        }

        log.WriteLine($"Done in {total.Elapsed.TotalSeconds:N0} s.");
    }

    private static DataTable PaymentsTable()
    {
        var table = new DataTable();
        foreach (
            var (name, type) in new[]
            {
                ("Id", typeof(Guid)),
                ("PartnerId", typeof(int)),
                ("ObligationId", typeof(int)),
                ("CreatedByOperatorId", typeof(int)),
                ("Amount", typeof(decimal)),
                ("Currency", typeof(string)),
                ("Status", typeof(string)),
                ("ProviderPaymentId", typeof(string)),
                ("FailureReason", typeof(string)),
                ("CreatedAt", typeof(DateTimeOffset)),
                ("UpdatedAt", typeof(DateTimeOffset)),
            }
        )
        {
            table.Columns.Add(name, type);
        }

        return table;
    }

    private PaymentsDbContext NewContext() =>
        new(new DbContextOptionsBuilder<PaymentsDbContext>().UseSqlServer(connectionString).Options);

    private static async Task BulkAsync(SqlConnection connection, string table, DataTable rows, CancellationToken ct)
    {
        using var bulk = new SqlBulkCopy(connection, SqlBulkCopyOptions.CheckConstraints, null)
        {
            DestinationTableName = table,
            BatchSize = 20_000,
            BulkCopyTimeout = 600,
        };
        foreach (DataColumn column in rows.Columns)
        {
            bulk.ColumnMappings.Add(column.ColumnName, column.ColumnName);
        }

        await bulk.WriteToServerAsync(rows, ct);
    }

    private static async Task<List<(int First, int Second)>> ReadPairsAsync(
        SqlConnection connection,
        string sql,
        CancellationToken ct
    )
    {
        var pairs = new List<(int, int)>();
        await using var command = new SqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            pairs.Add((reader.GetInt32(0), reader.GetInt32(1)));
        }

        return pairs;
    }

    private static async Task<T> ScalarAsync<T>(SqlConnection connection, string sql, CancellationToken ct)
    {
        await using var command = new SqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync(ct))!;
    }
}
