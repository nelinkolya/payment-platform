using System.Net;
using Payment.IntegrationTests.Infrastructure;

namespace Payment.IntegrationTests;

[Collection(SqlServerTestGroup.Name)]
public sealed class HealthCheckTests(SqlServerFixture sqlServer)
{
    [Fact]
    public async Task Ready_is_healthy_when_the_payments_database_is_reachable()
    {
        await using var factory = new PaymentApiFactory(sqlServer.GetConnectionString("HealthCheckTests"));
        using var client = factory.CreateClient();

        var response = await client.GetAsync(
            new Uri("/health/ready", UriKind.Relative),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Ready_is_unhealthy_but_live_is_healthy_when_the_database_does_not_exist()
    {
        await using var factory = new PaymentApiFactory(
            sqlServer.GetConnectionString("DatabaseThatWasNeverCreated"),
            migrateOnStartup: false
        );
        using var client = factory.CreateClient();

        var ready = await client.GetAsync(
            new Uri("/health/ready", UriKind.Relative),
            TestContext.Current.CancellationToken
        );
        var live = await client.GetAsync(
            new Uri("/health/live", UriKind.Relative),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
    }
}
