using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Payment.Application.Notifications;

namespace Payment.Api.Live;

/// <summary>
/// Publishes committed notifications to the partners' dashboards (ADR 0018): the relay of a transactional
/// outbox whose message is a refetch hint. Polls often (the delay a dashboard sees); a failure leaves the rows
/// unpublished for the next round. Sends are bounded by a timeout, so one slow client cannot hold up the rest.
/// </summary>
public sealed partial class NotificationPublisher(
    IServiceScopeFactory scopes,
    IHubContext<NotificationsHub> hub,
    IOptions<NotificationOptions> options,
    TimeProvider time,
    ILogger<NotificationPublisher> logger
) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // A full batch means more are waiting (a burst: the debit job, a reconciliation sweep): go again
                // at once instead of adding one poll interval of delay per batch.
                while (await PublishOnceAsync(stoppingToken) >= options.Value.BatchSize) { }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // A failed round is retried by the next one; the publisher must keep running.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogFailed(logger, ex);
            }

            try
            {
                await Task.Delay(options.Value.PollInterval, time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>One round: publishes what is pending. Also called by tests directly.</summary>
    public async Task<int> PublishOnceAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<NotificationStore>();
        return await store.PublishPendingAsync(
            options.Value.BatchSize,
            (partnerId, kinds) =>
                hub
                    .Clients.Group(NotificationsHub.GroupOf(partnerId))
                    .SendAsync(NotificationsHub.ChangedMethod, NotificationsHub.Payload(kinds), cancellationToken),
            cancellationToken
        );
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Publishing dashboard notifications failed; retrying")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
