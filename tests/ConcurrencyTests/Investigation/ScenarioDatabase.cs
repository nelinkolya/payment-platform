using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Payment.Infrastructure.Persistence;
using Payment.Infrastructure.Persistence.Configurations;
using Payment.TestInfrastructure;

namespace Payment.ConcurrencyTests.Investigation;

/// <summary>A database with the production schema, adjusted to one approach's settings.</summary>
public sealed class ScenarioDatabase
{
    private ScenarioDatabase(string connectionString) => ConnectionString = connectionString;

    public string ConnectionString { get; }

    public static async Task<ScenarioDatabase> CreateAsync(
        SqlServerFixture sqlServer,
        string name,
        DatabaseSettings settings,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(sqlServer);
        ArgumentNullException.ThrowIfNull(settings);
        var database = "Investigation_" + name.Replace('-', '_');
        var connectionString = sqlServer.GetConnectionString(database);

        await using (var db = NewPaymentsContext(connectionString))
        {
            await db.Database.MigrateAsync(cancellationToken); // EF Core 11 creates it with RCSI ON
        }

        await ExecuteAsync(
            sqlServer.GetConnectionString("master"),
            $"""
            ALTER DATABASE [{database}] SET READ_COMMITTED_SNAPSHOT {(
                settings.ReadCommittedSnapshot ? "ON" : "OFF"
            )} WITH ROLLBACK IMMEDIATE;
            ALTER DATABASE [{database}] SET ALLOW_SNAPSHOT_ISOLATION {(settings.AllowSnapshot ? "ON" : "OFF")};
            """,
            cancellationToken
        );

        var schema = "ALTER TABLE dbo.Obligations ADD RowVersion rowversion NOT NULL;";
        if (!settings.CheckConstraints)
        {
            schema += $"""
                ALTER TABLE dbo.Obligations DROP CONSTRAINT {ObligationConfiguration.CheckOutstandingNonNegative};
                ALTER TABLE dbo.Obligations DROP CONSTRAINT {ObligationConfiguration.CheckReservedWithinOutstanding};
                """;
        }

        await ExecuteAsync(connectionString, schema, cancellationToken);
        SqlConnection.ClearAllPools();
        return new ScenarioDatabase(connectionString);
    }

    public PaymentsDbContext NewPaymentsContext() => NewPaymentsContext(ConnectionString);

    public Task ExecuteAsync(string sql, CancellationToken cancellationToken) =>
        ExecuteAsync(ConnectionString, sql, cancellationToken);

    public async Task<int> CreateObligationAsync(decimal principal, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO dbo.Obligations (PartnerId, CustomerId, Reference, PrincipalAmount, OutstandingAmount, ReservedAmount, Status, CreatedAt)
            OUTPUT inserted.Id
            VALUES (1, 1, CONCAT('INV-', NEWID()), @p, @p, 0, 'Active', SYSUTCDATETIME());
            """;
        command.Parameters.Add(
            new SqlParameter("@p", System.Data.SqlDbType.Decimal)
            {
                Precision = 19,
                Scale = 2,
                Value = principal,
            }
        );
        return (int)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static PaymentsDbContext NewPaymentsContext(string connectionString) =>
        new(new DbContextOptionsBuilder<PaymentsDbContext>().UseSqlServer(connectionString).Options);

    private static async Task ExecuteAsync(string connectionString, string sql, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
