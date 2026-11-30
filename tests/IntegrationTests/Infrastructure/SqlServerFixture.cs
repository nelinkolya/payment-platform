using Testcontainers.MsSql;

namespace Payment.IntegrationTests.Infrastructure;

/// <summary>
/// One real SQL Server container per test collection. Never EF InMemory: the point of these
/// tests is SQL Server's actual behaviour (locks, isolation, constraints, error codes).
/// </summary>
/// <remarks>
/// The image matches docker-compose.yml. Testcontainers honours DOCKER_HOST, so the same
/// tests run against a local daemon in CI and against a remote daemon on a dev machine.
/// </remarks>
public sealed class SqlServerFixture : IAsyncLifetime
{
    public const string Image = "mcr.microsoft.com/mssql/server:2022-latest";

    private readonly MsSqlContainer _container = new MsSqlBuilder(Image).Build();

    /// <summary>Connection string to a database dedicated to the given test class.</summary>
    public string GetConnectionString(string database) =>
        new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(_container.GetConnectionString())
        {
            InitialCatalog = database,
        }.ConnectionString;

    public async ValueTask InitializeAsync() => await _container.StartAsync();

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();
}

[CollectionDefinition(Name)]
public sealed class SqlServerTestGroup : ICollectionFixture<SqlServerFixture>
{
    public const string Name = "SQL Server";
}
