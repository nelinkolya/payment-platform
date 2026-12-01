using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Abstractions;
using Payment.Application.Persistence;

namespace Payment.TestInfrastructure;

/// <summary>
/// Hosts Payment.Api in-process against a real SQL Server database, with a fake payment provider.
/// </summary>
public sealed class PaymentApiFactory(
    string paymentsConnectionString,
    bool migrateOnStartup = true,
    IReadOnlyDictionary<string, string?>? settings = null,
    TimeProvider? time = null
) : WebApplicationFactory<Program>
{
    public FakePaymentProvider Provider { get; } = new();

    /// <summary>Lets a test stop a DbContext right before a chosen command (deterministic interleavings).</summary>
    public CommandGate Commands { get; } = new();

    /// <summary>What the host logged (all levels), for assertions such as "nothing was logged as an error".</summary>
    public CapturedLogs Logs { get; } = new();

    private readonly System.Threading.Lock _clientsLock = new();

    /// <summary>
    /// Hides <see cref="WebApplicationFactory{TEntryPoint}.CreateClient()"/> with a thread-safe version: the base
    /// records every client in a plain List that it disposes on shutdown, and clients created from many threads
    /// at once (concurrency tests) lose entries and leave null holes, so stopping the host throws a
    /// NullReferenceException (docs/scenarios/outbox-inbox.md).
    /// </summary>
    public new HttpClient CreateClient()
    {
        lock (_clientsLock)
        {
            return base.CreateClient();
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Payments", paymentsConnectionString);
        builder.UseSetting("Database:MigrateOnStartup", migrateOnStartup ? "true" : "false");
        // Jobs are run explicitly by the tests that need them, not on a schedule.
        builder.UseSetting("Hangfire:Enabled", "false");
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            builder.UseSetting(key, value);
        }
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPaymentProviderClient>();
            services.AddSingleton<IPaymentProviderClient>(Provider);
            services.ConfigureDbContext<PaymentsDbContext>(options => options.AddInterceptors(Commands));
            services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(Logs);
            if (time is not null)
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton(time);
            }
        });
    }
}

internal static class ServiceCollectionTestExtensions
{
    public static void RemoveAll<T>(this IServiceCollection services)
    {
        foreach (var descriptor in services.Where(d => d.ServiceType == typeof(T)).ToList())
        {
            services.Remove(descriptor);
        }
    }
}
