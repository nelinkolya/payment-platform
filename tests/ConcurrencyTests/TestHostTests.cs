using Payment.TestInfrastructure;

namespace Payment.ConcurrencyTests;

/// <summary>
/// The test host itself under concurrency (a stress regression: the gate fixes when the calls start, not how
/// they interleave, but 50 × 64 creations lost entries in every run without the fix). WebApplicationFactory keeps every client it creates in a plain list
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

        // The factory's own record of them: every client exactly once, no holes from racing Adds. Reads a private
        // field of Mvc.Testing: if a package update renames it, this says so instead of failing like the bug.
        var field = typeof(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>).GetField(
            "_clients",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
        );
        Assert.True(field is not null, "Mvc.Testing internals changed (no _clients field): revisit this test.");
        var tracked = Assert.IsAssignableFrom<System.Collections.IList>(field.GetValue(Factory));
        Assert.Equal(created, tracked.Count);
        Assert.DoesNotContain(null, tracked.Cast<object?>());
        Assert.Equal(created, tracked.Cast<object>().Distinct().Count());

        // Stopping the host disposes every client it handed out; it must not trip over the list.
        await Factory.DisposeAsync();
    }
}
