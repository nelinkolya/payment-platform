using System.Net;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Persistence;
using Payment.TestInfrastructure;

namespace Payment.IntegrationTests.Live;

/// <summary>
/// Live updates (phase 7b, ADR 0018): a change writes a notification in its own transaction; the publisher
/// sends it after the commit to that partner's dashboards only, as a refetch hint.
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class LiveUpdateTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer)
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    protected override IReadOnlyDictionary<string, string?> Settings =>
        new Dictionary<string, string?> { ["Notifications:PollInterval"] = "00:00:00.050" };

    public sealed record Changed(string[] Kinds);

    [Fact]
    public async Task A_new_payment_tells_its_partners_dashboards_and_no_one_else()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var (acme, acmeHints) = await ConnectAsync("acme");
        var (globex, globexHints) = await ConnectAsync("globex");
        await using (acme)
        await using (globex)
        {
            await CreatePaymentAsync(obligationId, 100m);

            var hint = await acmeHints.Reader.ReadAsync(Ct).AsTask().WaitAsync(Wait, Ct);
            Assert.Contains("payments", hint.Kinds);
            Assert.Contains("obligations", hint.Kinds);
            await DrainAsync(); // everything committed so far has been published
            Assert.False(globexHints.Reader.TryRead(out _));
        }
    }

    [Fact]
    public async Task A_status_change_by_the_provider_reaches_the_dashboard_too()
    {
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await CreatePaymentAsync(obligationId, 100m);
        await DrainAsync();
        var (acme, hints) = await ConnectAsync("acme");
        await using (acme)
        {
            using (var succeeded = await SendWebhookAsync(payment.Id, "succeeded"))
            {
                Assert.Equal(HttpStatusCode.NoContent, succeeded.StatusCode);
            }

            var hint = await hints.Reader.ReadAsync(Ct).AsTask().WaitAsync(Wait, Ct);
            Assert.Contains("payments", hint.Kinds);
        }
    }

    [Fact]
    public async Task A_change_that_rolls_back_takes_its_notification_with_it()
    {
        // A second schedule for one obligation: its notification is added, then the unique index refuses the
        // insert and the transaction rolls back (409).
        var obligationId = await CreateObligationAsync(1000m);
        await CreateScheduleAsync(obligationId, 4, DateOnly.FromDateTime(DateTime.UtcNow.AddMonths(2)));
        await DrainAsync();
        var before = await NotificationCountAsync();

        using var second = await PostScheduleAsync(
            obligationId,
            3,
            DateOnly.FromDateTime(DateTime.UtcNow.AddMonths(2))
        );

        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal(before, await NotificationCountAsync());
    }

    [Fact]
    public async Task A_status_change_made_by_one_update_is_notified_in_its_own_transaction_or_the_callers()
    {
        var obligationId = await CreateObligationAsync(1000m);
        Provider.BeUnavailable();
        var before = await NotificationCountAsync();

        // The dispatcher moves the payment to Unknown (own transaction: the UPDATE and its INSERT).
        var payment = await CreatePaymentAsync(obligationId, 100m);
        Assert.Equal(before + 2, await NotificationCountAsync()); // created; moved to Unknown

        // The provider's "processing" event moves it to Processing inside the inbox's transaction.
        using (var processing = await SendWebhookAsync(payment.Id, "processing"))
        {
            Assert.Equal(HttpStatusCode.NoContent, processing.StatusCode);
        }

        Assert.Equal(before + 3, await NotificationCountAsync());
    }

    [Fact]
    public async Task A_connection_hears_ready_once_it_has_joined_its_partner()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = Build("acme");
        connection.On("ready", () => ready.TrySetResult());
        await using (connection)
        {
            await connection.StartAsync(Ct);

            await ready.Task.WaitAsync(Wait, Ct);
        }
    }

    [Fact]
    public async Task An_unknown_partner_is_not_connected()
    {
        var connection = Build("nobody");
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Closed += _ =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };

        await using (connection)
        {
            try
            {
                await connection.StartAsync(Ct);
            }
            catch (HttpRequestException)
            {
                return; // refused outright: also fine
            }

            await closed.Task.WaitAsync(Wait, Ct);
            Assert.Equal(HubConnectionState.Disconnected, connection.State);
        }
    }

    private HubConnection Build(string partner) =>
        new HubConnectionBuilder()
            .WithUrl(new Uri(Factory.Server.BaseAddress, $"hubs/notifications?partner={partner}"), options =>
            {
                options.HttpMessageHandlerFactory = _ => Factory.Server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling; // what TestServer can carry
            })
            .Build();

    private async Task<(HubConnection Connection, Channel<Changed> Hints)> ConnectAsync(string partner)
    {
        var hints = Channel.CreateUnbounded<Changed>();
        var connection = Build(partner);
        connection.On<Changed>("changed", hint => hints.Writer.TryWrite(hint));
        await connection.StartAsync(Ct);
        return (connection, hints);
    }

    /// <summary>Waits until nothing committed is left unpublished (the publisher runs every 50 ms).</summary>
    private async Task DrainAsync()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(Wait);
        while (await PendingCountAsync() > 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(25), timeout.Token);
        }
    }

    private async Task<int> PendingCountAsync()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await scope
            .ServiceProvider.GetRequiredService<PaymentsDbContext>()
            .Notifications.CountAsync(n => n.PublishedAt == null, Ct);
    }

    private async Task<int> NotificationCountAsync()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PaymentsDbContext>().Notifications.CountAsync(Ct);
    }
}
