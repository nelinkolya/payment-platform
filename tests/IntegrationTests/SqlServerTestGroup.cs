using Payment.TestInfrastructure;

namespace Payment.IntegrationTests;

/// <summary>All SQL Server tests in this assembly share one container (xUnit requires the definition here).</summary>
[CollectionDefinition(Name)]
public sealed class SqlServerTestGroup : ICollectionFixture<SqlServerFixture>
{
    public const string Name = "SQL Server";
}
