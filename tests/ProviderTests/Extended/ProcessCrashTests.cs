using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using Microsoft.Data.SqlClient;
using MockPaymentProvider.Simulation;
using Payment.Application.Abstractions;
using Payment.TestInfrastructure;

namespace Payment.ProviderTests.Extended;

/// <summary>
/// The key scenario of phase 4 with a real crash (phase 8): the provider charged the customer and the Payment
/// API process is killed before it records the answer. After a restart the outbox retries with the same key, the
/// provider replays the same charge, the payment succeeds, and there is one charge and one ledger entry. Phase 4
/// simulated the crash inside one process (CrashRecoveryTests); here the API is its own OS process, killed with
/// SIGKILL.
/// </summary>
/// <remarks>
/// Explicit and in the extended pipeline only (docs/adr/0019-test-pipelines.md): it starts processes and waits
/// on real timers. It asserts that the crash window really happened (charged, answer not recorded) rather than
/// trusting the timing.
/// </remarks>
[Collection(SqlServerTestGroup.Name)]
[Trait("Category", "Extended")]
public sealed class ProcessCrashTests(SqlServerFixture sqlServer) : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(120);
    private const int ObligationId = 1; // seeded LN-1001 (1000.00) in this test's own database

    private readonly int _apiPort = FreePort();
    private readonly ConcurrentQueue<string> _apiOutput = new();
    private ProviderHost _provider = null!;
    private Process? _api;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string PaymentsConnectionString => sqlServer.GetConnectionString("ProcessCrashPayments");

    private Uri ApiUrl => new($"http://127.0.0.1:{_apiPort}/");

    public ValueTask InitializeAsync()
    {
        _provider = new ProviderHost(
            sqlServer.GetConnectionString("ProcessCrashProvider"),
            new Uri(ApiUrl, "api/webhooks/provider")
        );
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            Kill();
        }
        finally
        {
            await _provider.DisposeAsync();
        }
    }

    [Fact(Explicit = true)]
    public async Task Killing_the_api_after_the_provider_charged_ends_with_one_charge_and_one_ledger_entry()
    {
        // The provider takes the money, then its answer hangs. It decides (and sends the webhook) 40 s after the
        // charge: well after the API has been killed and restarted, since it delivers each webhook only once.
        await _provider.SimulateAsync(
            new SimulationSettings
            {
                TimeoutNextRequests = 1,
                TimeoutMode = TimeoutMode.AfterCharge,
                HangMs = 90_000,
                ProcessingDelayMs = 40_000,
            }
        );
        // A long lease: the first process's own outbox worker must not take the hanging message over (with the
        // same key it would get the answer and record it, and the crash would miss its window).
        await StartApiAsync(lease: "00:01:00");

        using var client = new HttpClient { BaseAddress = ApiUrl };
        client.DefaultRequestHeaders.Add("X-Partner-Id", "acme");
        client.DefaultRequestHeaders.Add("X-Operator-Id", "alice");
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/payments")
        {
            Content = JsonContent.Create(
                new
                {
                    obligationId = ObligationId,
                    amount = 25m,
                    currency = "USD",
                }
            ),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var post = client.SendAsync(request, Ct); // never answers: the API dies while waiting on the provider

        var paymentId = await WaitForAsync("the payment row", SinglePaymentIdAsync);
        var providerClient = _provider.CreatePaymentApiClient();
        await WaitForAsync("the provider's charge", async () =>
            (await providerClient.LookupAsync(paymentId, Ct)).Count == 1 ? true : (bool?)null
        );
        Kill();
        await Assert.ThrowsAnyAsync<Exception>(() => post); // the connection died with the process

        // The crash window really happened: charged at the provider, nothing recorded here.
        Assert.Equal(
            ("Reserved", (string?)null),
            await ReadAsync($"SELECT Status, ProviderPaymentId FROM dbo.Payments WHERE Id = '{paymentId}'", r =>
                (r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1))
            )
        );
        Assert.Equal(
            (true, false),
            await ReadAsync($"SELECT SentAt, ProcessedAt FROM dbo.OutboxMessages WHERE PaymentId = '{paymentId}'", r =>
                (!r.IsDBNull(0), !r.IsDBNull(1))
            )
        );

        // The dead process's lease would expire by itself; release it instead of waiting a minute.
        await ExecuteAsync($"UPDATE dbo.OutboxMessages SET LockedUntil = NULL WHERE PaymentId = '{paymentId}'");
        await StartApiAsync(lease: "00:00:30");

        // The restarted worker retries with the same key: the provider replays the charge (no second one).
        await WaitForAsync("the provider's replay", async () =>
            (await _provider.ReadSimulationAsync()).Stats.Replayed >= 1 ? true : (bool?)null
        );
        var status = await WaitForTextAsync("the payment to succeed (the provider's webhook)", async () =>
        {
            using var response = await client.GetAsync($"api/payments/{paymentId}", Ct);
            var payment = await response.Content.ReadFromJsonAsync<PaymentView>(Ct);
            return payment?.Status == "Succeeded" ? payment.Status : null;
        });

        Assert.Equal("Succeeded", status);
        var charges = await providerClient.LookupAsync(paymentId, Ct);
        Assert.Equal(ProviderChargeState.Succeeded, Assert.Single(charges).State); // charged once
        Assert.Equal(
            1,
            await ReadAsync($"SELECT COUNT(*) FROM dbo.LedgerEntries WHERE PaymentId = '{paymentId}'", r =>
                r.GetInt32(0)
            )
        );
        Assert.Equal(
            (975m, 0m),
            await ReadAsync(
                $"SELECT OutstandingAmount, ReservedAmount FROM dbo.Obligations WHERE Id = {ObligationId}",
                r => (r.GetDecimal(0), r.GetDecimal(1))
            )
        );
        Assert.Equal(
            (true, (string?)null),
            await ReadAsync(
                $"SELECT ProcessedAt, LastError FROM dbo.OutboxMessages WHERE PaymentId = '{paymentId}'",
                r => (!r.IsDBNull(0), r.IsDBNull(1) ? null : r.GetString(1))
            )
        );
    }

    private sealed record PaymentView(Guid Id, string Status);

    private async Task StartApiAsync(string lease)
    {
        var dll = ApiAssemblyPath();
        // The same dotnet as the test host, not whichever is first on PATH.
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        var start = new ProcessStartInfo(dotnet, $"\"{dll}\"")
        {
            WorkingDirectory = Path.Combine(RepositoryRoot(), "src", "Payment.Api"),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        var env = start.Environment;
        env["ASPNETCORE_ENVIRONMENT"] = "Testing";
        env["ASPNETCORE_URLS"] = ApiUrl.ToString().TrimEnd('/');
        env["ConnectionStrings__Payments"] = PaymentsConnectionString;
        env["Database__MigrateOnStartup"] = "true";
        env["Hangfire__Enabled"] = "false";
        env["OTEL_EXPORTER_OTLP_ENDPOINT"] = "";
        env["Provider__BaseUrl"] = _provider.BaseAddress.ToString();
        // One long attempt: the hanging provider call is still in flight when the process is killed.
        env["Provider__Resilience__AttemptTimeout"] = "00:02:00";
        env["Provider__Resilience__TotalTimeout"] = "00:03:00";
        env["Outbox__Lease"] = lease;
        env["Outbox__InlineGrace"] = "00:00:01";
        env["Outbox__PollInterval"] = "00:00:00.200";

        _api = Process.Start(start) ?? throw new InvalidOperationException("Could not start the Payment API.");
        _api.OutputDataReceived += (_, e) => Keep(e.Data);
        _api.ErrorDataReceived += (_, e) => Keep(e.Data);
        _api.BeginOutputReadLine();
        _api.BeginErrorReadLine();

        using var probe = new HttpClient { BaseAddress = ApiUrl, Timeout = TimeSpan.FromSeconds(2) };
        await WaitForAsync("the API to be ready", async () =>
        {
            if (_api.HasExited)
            {
                throw new InvalidOperationException(
                    $"The API exited with {_api.ExitCode} while starting:\n{string.Join('\n', _apiOutput)}"
                );
            }

            try
            {
                using var ready = await probe.GetAsync("health/ready", Ct);
                return ready.StatusCode == HttpStatusCode.OK ? true : (bool?)null;
            }
            catch (HttpRequestException)
            {
                return null;
            }
            catch (TaskCanceledException) when (!Ct.IsCancellationRequested)
            {
                return null;
            }
        });
    }

    /// <summary>The last lines the API wrote, for the failure message (drained, so a full pipe never blocks it).</summary>
    private void Keep(string? line)
    {
        if (line is null)
        {
            return;
        }

        _apiOutput.Enqueue(line);
        while (_apiOutput.Count > 200 && _apiOutput.TryDequeue(out _)) { }
    }

    private void Kill()
    {
        if (_api is { HasExited: false })
        {
            _api.Kill(entireProcessTree: true); // SIGKILL: no graceful shutdown, no flushing
            _api.WaitForExit(TimeSpan.FromSeconds(30));
        }

        _api?.Dispose();
        _api = null;
    }

    private async Task<Guid?> SinglePaymentIdAsync()
    {
        try
        {
            return await ReadAsync($"SELECT TOP (1) Id FROM dbo.Payments WHERE ObligationId = {ObligationId}", r =>
                (Guid?)r.GetGuid(0)
            );
        }
        catch (SqlException)
        {
            return null; // the table is not there yet
        }
    }

    private async Task<T> ReadAsync<T>(string sql, Func<SqlDataReader, T> map)
    {
        await using var connection = new SqlConnection(PaymentsConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        return await reader.ReadAsync(Ct) ? map(reader) : default!;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqlConnection(PaymentsConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private async Task<T> WaitForAsync<T>(string what, Func<Task<T?>> probe)
        where T : struct => (T)(await WaitForObjectAsync(what, async () => (object?)await probe()))!;

    private async Task<string> WaitForTextAsync(string what, Func<Task<string?>> probe) =>
        (string)(await WaitForObjectAsync(what, async () => await probe()))!;

    /// <summary>Polls a state produced by another process, which the test cannot await.</summary>
    private async Task<object?> WaitForObjectAsync(string what, Func<Task<object?>> probe)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (DateTime.UtcNow < deadline)
        {
            if (await probe() is { } value)
            {
                return value;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);
        }

        throw new TimeoutException(
            $"Timed out after {Wait.TotalSeconds:0} s waiting for {what}. API output:\n{string.Join('\n', _apiOutput)}"
        );
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "global.json")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root (global.json) not found.");
    }

    /// <summary>
    /// The API built in the same configuration as these tests (Debug locally, Release in CI). The project
    /// references Payment.Api without its assembly (both apps define Program), so building the tests builds it.
    /// </summary>
    private static string ApiAssemblyPath()
    {
        var configuration = AppContext.BaseDirectory.Contains(
            $"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}",
            StringComparison.Ordinal
        )
            ? "Release"
            : "Debug";
        var dll = Path.Combine(
            RepositoryRoot(),
            "src",
            "Payment.Api",
            "bin",
            configuration,
            "net11.0",
            "Payment.Api.dll"
        );
        return File.Exists(dll)
            ? dll
            : throw new InvalidOperationException($"{dll} is missing: build the solution first (dotnet build).");
    }
}
