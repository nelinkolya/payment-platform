using Payment.TestInfrastructure;

namespace Payment.ConcurrencyTests;

/// <summary>
/// The test host itself under concurrency. WebApplicationFactory keeps every client it creates in a plain list
/// and disposes them on shutdown; clients created from many threads at once (a concurrency test's requests) can
/// corrupt that list, and stopping the host then threw a NullReferenceException (docs/scenarios/outbox-inbox.md).
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class TestHostTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    [Fact]
    public async Task Clients_created_from_many_threads_at_once_do_not_break_stopping_the_host()
    {
        var created = 0;
        for (var round = 0; round < 50; round++)
        {
            var clients = await Concurrently.RunAsync(64, _ => Task.FromResult(ClientFor()));
            created += clients.Length;
            foreach (var client in clients)
            {
                client.Dispose();
            }
        }

        // The factory's own record of them: every client exactly once, no holes from racing Adds.
        var tracked = (System.Collections.IList)
            typeof(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>)
                .GetField(
                    "_clients",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
                )!
                .GetValue(Factory)!;
        Assert.Equal(created, tracked.Count);
        Assert.DoesNotContain(null, tracked.Cast<object?>());

        // Stopping the host disposes every client it handed out; it must not trip over the list.
        await Factory.DisposeAsync();
    }
}
