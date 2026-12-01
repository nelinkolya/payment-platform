using Microsoft.Data.SqlClient;
using Payment.TestInfrastructure;

namespace Payment.ProviderTests;

/// <summary>
/// ProviderDb runs with READ COMMITTED SNAPSHOT too (spec §7, ADR 0004): EF Core 11 turns it on for databases it
/// creates, docker-compose for the ones its script creates. Pinned here so it cannot silently change.
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class ProviderDatabaseTests(SqlServerFixture sqlServer)
{
    [Fact]
    public async Task The_provider_database_runs_with_read_committed_snapshot()
    {
        var connectionString = sqlServer.GetConnectionString(nameof(ProviderDatabaseTests));
        await using var host = new ProviderHost(connectionString);
        using (host.CreateClient()) { } // starts the provider: creates and migrates its database

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new SqlCommand(
            "SELECT is_read_committed_snapshot_on FROM sys.databases WHERE database_id = DB_ID()",
            connection
        );

        Assert.True((bool)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!);
    }
}
