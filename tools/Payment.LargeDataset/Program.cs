using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Payments;
using Payment.LargeDataset;

// Phase 5b (docs/scenarios/large-lists.md):
//   dotnet run --project tools/Payment.LargeDataset -- seed    --connection "<…;Database=PaymentDbLarge;…>" [--payments 1000000]
//   dotnet run --project tools/Payment.LargeDataset -- measure --connection "<…>" [--out report.md]
//   dotnet run --project tools/Payment.LargeDataset -- reset   --connection "<…>"
//   dotnet run --project tools/Payment.LargeDataset -- measure-writes --connection "<…>" [--out report.md]
//   dotnet run --project tools/Payment.LargeDataset -- measure-notifications --connection "<…>" [--sizes 10000,100000] [--out report.md]
if (args.Length == 0 || Option(args, "--connection") is not { } connectionString)
{
    Console.Error.WriteLine(
        "Usage: seed|measure|measure-writes|measure-notifications|reset --connection \"<connection string to a …Large database>\""
    );
    return 1;
}

var database = new SqlConnectionStringBuilder(connectionString).InitialCatalog;
if (!database.EndsWith("Large", StringComparison.Ordinal))
{
    // A guard against pointing this at the dev or test database: it bulk-inserts a million rows.
    Console.Error.WriteLine($"Refusing to touch '{database}': the database name must end with 'Large'.");
    return 1;
}

using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancel.Cancel();
};

switch (args[0])
{
    case "reset":
        var master = new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master" }.ConnectionString;
        await using (var connection = new SqlConnection(master))
        {
            await connection.OpenAsync(cancel.Token);
            // The name is a parameter for DB_ID and a quoted identifier for the DDL: whatever it contains, it
            // cannot add statements (and so cannot get around the "…Large" guard).
            var quoted = new SqlCommandBuilder().QuoteIdentifier(database);
            await using var drop = new SqlCommand(
                $"IF DB_ID(@name) IS NOT NULL BEGIN ALTER DATABASE {quoted} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {quoted}; END",
                connection
            );
            drop.Parameters.AddWithValue("@name", database);
            await drop.ExecuteNonQueryAsync(cancel.Token);
        }

        Console.WriteLine($"Dropped {database}.");
        return 0;

    case "seed":
        var payments = int.Parse(
            Option(args, "--payments") ?? "1000000",
            System.Globalization.CultureInfo.InvariantCulture
        );
        await new Seeder(connectionString, Console.Out).SeedAsync(
            payments,
            customers: Math.Max(1_000, payments / 50),
            obligations: Math.Max(2_000, payments / 10),
            cancel.Token
        );
        return 0;

    case "measure":
        await MigrateAsync(connectionString, cancel.Token);
        var report = await new Measurer(connectionString, partnerId: 1).MeasureAsync(
            await Scenarios.ForAsync(connectionString, cancel.Token),
            cancel.Token
        );
        Console.WriteLine(report);
        if (Option(args, "--out") is { } path)
        {
            await File.WriteAllTextAsync(path, report, cancel.Token);
        }

        return 0;

    case "measure-notifications":
        await MigrateAsync(connectionString, cancel.Token);
        var sizes = (Option(args, "--sizes") ?? "10000,100000,1000000")
            .Split(',')
            .Select(size => int.Parse(size, System.Globalization.CultureInfo.InvariantCulture))
            .ToList();
        var notificationsReport = await new NotificationsMeasurer(connectionString).MeasureAsync(
            sizes,
            Console.Out,
            cancel.Token
        );
        Console.WriteLine(notificationsReport);
        if (Option(args, "--out") is { } notificationsPath)
        {
            await File.WriteAllTextAsync(notificationsPath, notificationsReport, cancel.Token);
        }

        return 0;

    case "measure-writes":
        await MigrateAsync(connectionString, cancel.Token);
        var writesReport = await new WritesMeasurer(connectionString).MeasureAsync(Console.Out, cancel.Token);
        Console.WriteLine(writesReport);
        if (Option(args, "--out") is { } writesPath)
        {
            await File.WriteAllTextAsync(writesPath, writesReport, cancel.Token);
        }

        return 0;

    default:
        Console.Error.WriteLine($"Unknown command '{args[0]}'.");
        return 1;
}

// The schema of this branch (e.g. new indexes) before measuring it.
static async Task MigrateAsync(string connectionString, CancellationToken cancellationToken)
{
    await using var db = new Payment.Application.Persistence.PaymentsDbContext(
        new DbContextOptionsBuilder<Payment.Application.Persistence.PaymentsDbContext>()
            .UseSqlServer(connectionString, sql => sql.CommandTimeout(600))
            .Options
    );
    await db.Database.MigrateAsync(cancellationToken);
}

static string? Option(string[] args, string name)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}

/// <summary>The requests the payments page makes, as the API runs them.</summary>
internal static class Scenarios
{
    public static async Task<IReadOnlyList<Scenario>> ForAsync(string connectionString, CancellationToken ct)
    {
        // A real payment id and its provider id from the middle of the data, for the transaction-number search.
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var pick = new SqlCommand(
            """
            SELECT CONVERT(nvarchar(36), Id), ProviderPaymentId FROM dbo.Payments
            WHERE PartnerId = 1 AND ProviderPaymentId IS NOT NULL
            ORDER BY CreatedAt OFFSET 400000 ROWS FETCH NEXT 1 ROWS ONLY
            """,
            connection
        );
        await using var reader = await pick.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        var paymentId = reader.GetString(0);
        var providerId = reader.GetString(1);
        await reader.CloseAsync();

        // The obligation with the most payments, for the obligation-reference search.
        await using var busiest = new SqlCommand(
            """
            SELECT TOP 1 o.Reference FROM dbo.Payments p JOIN dbo.Obligations o ON o.Id = p.ObligationId
            WHERE p.PartnerId = 1 GROUP BY o.Reference ORDER BY COUNT(*) DESC, o.Reference
            """,
            connection
        );
        var reference = (string)(await busiest.ExecuteScalarAsync(ct))!;

        // Keyset cursors at the same depths as the OFFSET pages: the (CreatedAt, Id) of the row just before.
        async Task<string> CursorAtAsync(int offset, string? status)
        {
            await using var at = new SqlCommand(
                $"""
                SELECT CreatedAt, Id FROM dbo.Payments
                WHERE PartnerId = 1 AND (@status IS NULL OR Status = @status)
                ORDER BY CreatedAt DESC, Id DESC OFFSET {offset - 1} ROWS FETCH NEXT 1 ROWS ONLY
                """,
                connection
            );
            at.Parameters.AddWithValue("@status", (object?)status ?? DBNull.Value);
            await using var row = await at.ExecuteReaderAsync(ct);
            await row.ReadAsync(ct);
            return PaymentCursor.Encode(row.GetDateTimeOffset(0), row.GetGuid(1));
        }

        // "After row N" = OFFSET N: the same depth as page N / 20 + 1.
        var cursor20k = await CursorAtAsync(20_000, null);
        var cursor500k = await CursorAtAsync(500_000, null);
        var cursorFailed40k = await CursorAtAsync(40_000, "Failed");

        Scenario List(string name, ListPaymentsQuery query) =>
            new(name, async (sp, token) =>
                (await sp.GetRequiredService<PaymentQueries>().ListAsync(query, token)).Items.Count
            );

        Scenario Scroll(string name, ScrollPaymentsQuery query) =>
            new(name, async (sp, token) =>
                (await sp.GetRequiredService<PaymentQueries>().ScrollAsync(query, token)).Items.Count
            );

        return
        [
            List("Page 1, all (OFFSET 0)", new(null, 1, 20)),
            List("Page 1 001, all (OFFSET 20 000)", new(null, 1_001, 20)),
            List("Page 25 001, all (OFFSET 500 000)", new(null, 25_001, 20)),
            List("Page 1, status Failed", new(Payment.Domain.Payments.PaymentStatus.Failed, 1, 20)),
            List(
                "Page 2 001, status Failed (OFFSET 40 000)",
                new(Payment.Domain.Payments.PaymentStatus.Failed, 2_001, 20)
            ),
            List("Search name \"lopez\", page 1", new(null, 1, 20, "lopez")),
            List("Search name \"zzz\" (no match)", new(null, 1, 20, "zzz")),
            List("Search our payment id", new(null, 1, 20, paymentId)),
            List("Search provider payment id", new(null, 1, 20, providerId)),
            List("Search obligation reference (busiest obligation), page 1", new(null, 1, 20, reference)),
            List(
                "Search obligation reference, status Failed",
                new(Payment.Domain.Payments.PaymentStatus.Failed, 1, 20, reference)
            ),
            Scroll("Keyset: search obligation reference, first slice", new(null, reference, null, 20)),
            Scroll("Keyset: first slice, all", new(null, null, null, 20)),
            Scroll("Keyset: after row 20 000, all", new(null, null, cursor20k, 20)),
            Scroll("Keyset: after row 500 000, all", new(null, null, cursor500k, 20)),
            Scroll(
                "Keyset: after row 40 000, status Failed",
                new(Payment.Domain.Payments.PaymentStatus.Failed, null, cursorFailed40k, 20)
            ),
            Scroll("Keyset: search \"lopez\", first slice", new(null, "lopez", null, 20)),
            // A rare term with matches (a few customers), and a broad one (most customers): the two plans.
            List("Search name \"mary hill\" (few customers), page 1", new(null, 1, 20, "mary hill")),
            Scroll("Keyset: search \"mary hill\", first slice", new(null, "mary hill", null, 20)),
            List("Search name \"a\" (most customers), page 1", new(null, 1, 20, "a")),
            Scroll("Keyset: search \"a\", first slice", new(null, "a", null, 20)),
            new("Stats (GROUP BY)", async (sp, token) =>
            {
                await sp.GetRequiredService<PaymentQueries>().GetStatsAsync(token);
                return 1;
            }),
        ];
    }
}
