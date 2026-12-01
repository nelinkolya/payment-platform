using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MockPaymentProvider.Simulation;
using Payment.Application;
using Payment.Application.Abstractions;
using Payment.TestInfrastructure;

namespace Payment.ProviderTests;

[CollectionDefinition(Name)]
public sealed class SqlServerTestGroup : ICollectionFixture<SqlServerFixture>
{
    public const string Name = "SQL Server";
}

/// <summary>
/// The real MockPaymentProvider, in-process on real Kestrel (loopback sockets, not TestServer), on its own
/// database. Real sockets matter here: timeouts and aborted requests must surface exactly as they would in
/// production for the retry pipeline to be tested honestly.
/// </summary>
public sealed class ProviderHost : WebApplicationFactory<Program>
{
    private readonly string _connectionString;
    private readonly Uri? _webhookUrl;
    private readonly List<ServiceProvider> _clientProviders = [];

    /// <param name="webhookUrl">Where the provider delivers webhooks; by default nowhere (unreachable).</param>
    public ProviderHost(string connectionString, Uri? webhookUrl = null)
    {
        _connectionString = connectionString;
        _webhookUrl = webhookUrl;
        UseKestrel(0);
        StartServer();
        BaseAddress = new Uri(
            Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()
        );
    }

    public Uri BaseAddress { get; }

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Provider", _connectionString);
        builder.UseSetting("Database:MigrateOnStartup", "true");
        // Payments stay pending: these tests are about the request path, not about webhooks.
        builder.UseSetting("Simulation:ProcessingDelay", "01:00:00");
        builder.UseSetting("Simulation:WebhookUrl", _webhookUrl?.ToString() ?? "http://127.0.0.1:9/unreachable");
    }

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

    public async Task<SimulationView> SimulateAsync(SimulationSettings settings)
    {
        using var client = CreateClient();
        using var response = await client.PutAsJsonAsync("/simulation/settings", settings, Json, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<SimulationView>(Json, Ct))!;
    }

    public async Task<SimulationView> ReadSimulationAsync()
    {
        using var client = CreateClient();
        return (await client.GetFromJsonAsync<SimulationView>("/simulation/settings", Json, Ct))!;
    }

    /// <summary>
    /// The Payment API's real provider client (typed HttpClient + resilience pipeline from AddInfrastructure),
    /// wired to this in-process provider. A new service provider each call: fresh circuit breaker state.
    /// </summary>
    public IPaymentProviderClient CreatePaymentApiClient(IDictionary<string, string?>? overrides = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Payments"] = "Server=unused;Database=unused",
            ["Provider:BaseUrl"] = BaseAddress.ToString(),
            ["Provider:Resilience:TotalTimeout"] = "00:00:20",
            ["Provider:Resilience:AttemptTimeout"] = "00:00:01",
            ["Provider:Resilience:MaxRetryAttempts"] = "3",
            ["Provider:Resilience:BaseDelay"] = "00:00:00.010",
            ["Provider:Resilience:MaxDelay"] = "00:00:02",
            ["Provider:Resilience:MinimumThroughput"] = "100",
        };
        foreach (var (key, value) in overrides ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(configuration);
        var provider = services.BuildServiceProvider();
        _clientProviders.Add(provider);
        return provider.GetRequiredService<IPaymentProviderClient>();
    }

    public override async ValueTask DisposeAsync()
    {
        foreach (var provider in _clientProviders)
        {
            await provider.DisposeAsync();
        }

        await base.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
}
