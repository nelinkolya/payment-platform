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
/// API process is killed before it records the answer. After a restart there is exactly one charge at the
/// provider, the payment succeeds, and the ledger has one entry. Phase 4 simulated the crash inside one process
/// (CrashRecoveryTests); here the API runs as its own OS process and is killed with SIGKILL.
/// </summary>
/// <remarks>
/// Explicit and in the extended pipeline only (docs/adr/0019-test-pipelines.md): it starts processes and waits
/// on real timers.
/// </remarks>
[Collection(SqlServerTestGroup.Name)]
[Trait("Category", "Extended")]
public sealed class ProcessCrashTests(SqlServerFixture sqlServer) : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(90);
    private const int ObligationId = 1; // seeded LN-1001 (1000.00) in this test's own database

    private readonly int _apiPort = FreePort();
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
        Kill();
        await _provider.DisposeAsync();
    }

    [Fact(Explicit = true)]
    public async Task Killing_the_api_after_the_provider_charged_ends_with_one_charge_and_one_ledger_entry()
    {
        // The provider takes the money, then its answer hangs; the decision and webhook come 10 s after the
        // charge, by when the API has been killed and restarted.
        await _provider.SimulateAsync(
            new SimulationSettings
            {
                TimeoutNextRequests = 1,
                TimeoutMode = TimeoutMode.AfterCharge,
                HangMs = 60_000,
                ProcessingDelayMs = 10_000,
            }
        );
        await StartApiAsync();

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

        // The payment is committed and the provider has charged it: kill the API right then.
        var paymentId = await WaitForAsync(() => SinglePaymentIdAsync());
        var providerClient = _provider.CreatePaymentApiClient();
        await WaitForAsync(async () =>
            (await providerClient.LookupAsync(paymentId, Ct)).Count == 1 ? true : (bool?)null
        );
        Kill();
        await Assert.ThrowsAnyAsync<Exception>(() => post); // the connection died with the process

        // Restart: the outbox retries with the same key, the provider replays the same charge, and its webhook
        // (after the processing delay) settles the payment.
        await StartApiAsync();
        var status = await WaitForAsync(async () =>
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
            await ScalarAsync<int>($"SELECT COUNT(*) FROM dbo.LedgerEntries WHERE PaymentId = '{paymentId}'")
        );
        Assert.Equal(
            975m,
            await ScalarAsync<decimal>($"SELECT OutstandingAmount FROM dbo.Obligations WHERE Id = {ObligationId}")
        );
        Assert.Equal(
            0m,
            await ScalarAsync<decimal>($"SELECT ReservedAmount FROM dbo.Obligations WHERE Id = {ObligationId}")
        );
    }

    private sealed record PaymentView(Guid Id, string Status);

    private async Task StartApiAsync()
    {
        var dll = ApiAssemblyPath();
        var start = new ProcessStartInfo("dotnet", $"\"{dll}\"")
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
        env["Provider__Resilience__AttemptTimeout"] = "00:01:00";
        env["Provider__Resilience__TotalTimeout"] = "00:02:00";
        // After the restart the killed dispatcher's lease must expire soon, and the worker must look often.
        env["Outbox__Lease"] = "00:00:02";
        env["Outbox__InlineGrace"] = "00:00:01";
        env["Outbox__PollInterval"] = "00:00:00.200";

        _api = Process.Start(start) ?? throw new InvalidOperationException("Could not start the Payment API.");
        _api.OutputDataReceived += (_, _) => { }; // drain, so a full pipe never blocks the process
        _api.ErrorDataReceived += (_, _) => { };
        _api.BeginOutputReadLine();
        _api.BeginErrorReadLine();

        using var probe = new HttpClient { BaseAddress = ApiUrl, Timeout = TimeSpan.FromSeconds(2) };
        await WaitForAsync(async () =>
        {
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

    private void Kill()
    {
        if (_api is { HasExited: false })
        {
            _api.Kill(entireProcessTree: true); // SIGKILL: no graceful shutdown, no flushing
            _api.WaitForExit();
        }

        _api?.Dispose();
        _api = null;
    }

    private async Task<Guid?> SinglePaymentIdAsync()
    {
        try
        {
            var id = await ScalarAsync<Guid?>(
                $"SELECT TOP (1) Id FROM dbo.Payments WHERE ObligationId = {ObligationId}"
            );
            return id;
        }
        catch (SqlException)
        {
            return null; // the table is not there yet
        }
    }

    private async Task<T> ScalarAsync<T>(string sql)
    {
        await using var connection = new SqlConnection(PaymentsConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand(sql, connection);
        var value = await command.ExecuteScalarAsync(Ct);
        return value is null or DBNull ? default! : (T)value;
    }

    private static async Task<T> WaitForAsync<T>(Func<Task<T?>> probe)
        where T : struct => (await WaitForObjectAsync(async () => (object?)await probe()) as T?)!.Value;

    private static async Task<string> WaitForAsync(Func<Task<string?>> probe) =>
        (string)(await WaitForObjectAsync(async () => await probe()))!;

    /// <summary>Polls a state produced by another process, which the test cannot await.</summary>
    private static async Task<object?> WaitForObjectAsync(Func<Task<object?>> probe)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(Wait);
        while (true)
        {
            if (await probe() is { } value)
            {
                return value;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
        }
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

    /// <summary>The API built in the same configuration as these tests (Debug locally, Release in CI).</summary>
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
