using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application;
using Payment.Application.Abstractions;
using Payment.Application.Persistence;

namespace Payment.LargeDataset;

/// <summary>One measured call: what the API does for one request (all its SQL statements together).</summary>
internal sealed record Scenario(string Name, Func<IServiceProvider, CancellationToken, Task<int>> Run);

/// <summary>
/// Measures scenarios through the application itself (the same query code and SQL the API runs), on a seeded
/// <c>…Large</c> database: median wall time of several warm runs, SQL Server logical reads (sys.dm_exec_sessions) and
/// rows returned. Logical reads are the stable number: they do not depend on network or machine load.
/// </summary>
internal sealed class Measurer(string connectionString, int partnerId)
{
    private const int Runs = 5;

    public async Task<string> MeasureAsync(IReadOnlyList<Scenario> scenarios, CancellationToken cancellationToken)
    {
        var reads = new ReadCounter();
        await using var provider = CreateServices(connectionString, partnerId, reads);

        var report = new StringBuilder();
        report.AppendLine("| Scenario | Median ms | Logical reads | Rows |");
        report.AppendLine("|---|---:|---:|---:|");
        foreach (var scenario in scenarios)
        {
            await RunOnceAsync(provider, scenario, reads, cancellationToken); // warm-up: plan cache, buffer pool
            var times = new List<double>();
            long logicalReads = 0;
            var rows = 0;
            for (var i = 0; i < Runs; i++)
            {
                (var ms, logicalReads, rows) = await RunOnceAsync(provider, scenario, reads, cancellationToken);
                times.Add(ms);
            }

            times.Sort();
            report.AppendLine(
                CultureInfo.InvariantCulture,
                $"| {scenario.Name} | {times[Runs / 2]:N1} | {logicalReads:N0} | {rows:N0} |"
            );
        }

        return report.ToString();
    }

    /// <summary>The application's services (the same query code and SQL the API runs), counting logical reads.</summary>
    public static ServiceProvider CreateServices(string connectionString, int partnerId, ReadCounter reads)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?> { ["ConnectionStrings:Payments"] = connectionString }
            )
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(configuration);
        services.AddApplication(configuration);
        services.AddScoped<ICurrentIdentity>(_ => new FixedIdentity(partnerId));
        services.ConfigureDbContext<PaymentsDbContext>(options => options.AddInterceptors(reads));
        return services.BuildServiceProvider();
    }

    private static async Task<(double Ms, long Reads, int Rows)> RunOnceAsync(
        IServiceProvider provider,
        Scenario scenario,
        ReadCounter reads,
        CancellationToken cancellationToken
    )
    {
        await using var scope = provider.CreateAsyncScope();
        reads.Reset();
        var watch = Stopwatch.StartNew();
        var rows = await scenario.Run(scope.ServiceProvider, cancellationToken);
        watch.Stop();
        return (watch.Elapsed.TotalMilliseconds, reads.Total, rows);
    }

    private sealed class FixedIdentity(int partnerId) : ICurrentIdentity
    {
        public int PartnerId => partnerId;

        public int? OperatorId => null;
    }
}

/// <summary>
/// Scenarios run one at a time with one connection in use at a time: the counter keeps a single "opened at"
/// value, so it is not meant for concurrent work.
/// Adds up the logical reads of each EF connection use: the session's counter in sys.dm_exec_sessions, read
/// when EF opens the connection and again before it closes it. (SET STATISTICS IO messages would be simpler,
/// but SqlClient drops the ones that trail a result set read through an async data reader, which is how EF
/// reads.)
/// </summary>
internal sealed class ReadCounter : DbConnectionInterceptor
{
    private const string SessionReads = "SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID";
    private long _total;
    private long _openedAt;

    public long Total => Interlocked.Read(ref _total);

    public void Reset() => Interlocked.Exchange(ref _total, 0);

    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default
    ) => _openedAt = await ReadAsync(connection, cancellationToken);

    public override async ValueTask<InterceptionResult> ConnectionClosingAsync(
        DbConnection connection,
        ConnectionEventData eventData,
        InterceptionResult result
    )
    {
        Interlocked.Add(ref _total, await ReadAsync(connection, CancellationToken.None) - _openedAt);
        return result;
    }

    private static async Task<long> ReadAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = SessionReads;
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }
}
