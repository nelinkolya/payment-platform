using Microsoft.Data.SqlClient;
using Payment.TestInfrastructure;

namespace Payment.IntegrationTests;

/// <summary>
/// The isolation the code relies on (spec §7, ADR 0004): READ COMMITTED SNAPSHOT. EF Core 11 turns it on for the
/// databases it creates (the test databases too); docker-compose does it for the ones its script creates. This
/// pins the assumption: several reads depend on one statement seeing one snapshot.
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class DatabaseSettingsTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    [Fact]
    public async Task The_payments_database_runs_with_read_committed_snapshot()
    {
        await using var connection = new SqlConnection(SqlServer.GetConnectionString(nameof(DatabaseSettingsTests)));
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand(
            "SELECT is_read_committed_snapshot_on FROM sys.databases WHERE database_id = DB_ID()",
            connection
        );

        Assert.True((bool)(await command.ExecuteScalarAsync(Ct))!);
    }
}
