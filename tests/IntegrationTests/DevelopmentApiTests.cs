using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Payment.TestInfrastructure;

namespace Payment.IntegrationTests;

/// <summary>
/// The development API (E2E setup, demo tools) exists only in Development; the Testing environment gets it only
/// when a test switches it on (DevelopmentApi:Enabled). Without the switch none of its routes is mapped.
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class DevelopmentApiTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    [Fact]
    public async Task Without_the_switch_no_development_route_is_mapped()
    {
        using var client = ClientFor(); // starts the host, so its endpoints are built

        var routes = Factory
            .Services.GetRequiredService<EndpointDataSource>()
            .Endpoints.OfType<RouteEndpoint>()
            .Select(e => e.RoutePattern.RawText ?? "")
            .ToList();

        Assert.Contains(routes, r => r.StartsWith("/api/payments", StringComparison.Ordinal)); // the API is there
        Assert.DoesNotContain(routes, r => r.StartsWith("/api/dev", StringComparison.Ordinal));
        await Task.CompletedTask;
    }
}
