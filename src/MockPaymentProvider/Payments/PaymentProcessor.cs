using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MockPaymentProvider.Simulation;

namespace MockPaymentProvider.Payments;

/// <summary>Queue of payments waiting to be processed or to have their webhook delivered.</summary>
public sealed class PendingPayments
{
    private readonly Channel<Guid> _channel = Channel.CreateUnbounded<Guid>();

    /// <summary>Never blocks and never fails: the channel is unbounded.</summary>
    public void Enqueue(Guid paymentId) => _channel.Writer.TryWrite(paymentId);

    public IAsyncEnumerable<Guid> ReadAllAsync(CancellationToken cancellationToken) =>
        _channel.Reader.ReadAllAsync(cancellationToken);
}

/// <summary>Queue of refunds waiting to be processed or to have their webhook delivered.</summary>
public sealed class PendingRefunds
{
    private readonly Channel<Guid> _channel = Channel.CreateUnbounded<Guid>();

    public void Enqueue(Guid refundId) => _channel.Writer.TryWrite(refundId);

    public IAsyncEnumerable<Guid> ReadAllAsync(CancellationToken cancellationToken) =>
        _channel.Reader.ReadAllAsync(cancellationToken);
}

/// <summary>
/// Decides each payment's outcome after a delay, stores it, then notifies the merchant by webhook.
/// </summary>
/// <remarks>
/// Work is resumable from the database: on startup every payment that is still pending, or final but
/// with an undelivered webhook, is queued again. So a crash between "decided" and "notified" delays
/// the webhook instead of losing it. Phase 1 still makes one delivery attempt per run, without
/// signature or backoff (phase 4).
/// </remarks>
/// <summary>The provider's own traces of background work (ADR 0010).</summary>
public static class ProviderTelemetry
{
    public static readonly ActivitySource Source = new("MockPaymentProvider.Processing");

    /// <summary>A child of the merchant's stored trace, so the webhook it sends carries that trace back.</summary>
    public static Activity? Continue(string name, string? traceParent) =>
        ActivityContext.TryParse(traceParent, null, isRemote: true, out var parent)
            ? Source.StartActivity(name, ActivityKind.Internal, parent)
            : Source.StartActivity(name, ActivityKind.Internal);
}

public sealed partial class PaymentProcessor(
    PendingPayments queue,
    PendingRefunds refunds,
    IServiceScopeFactory scopes,
    IHttpClientFactory httpClients,
    IOptions<SimulationOptions> options,
    SimulationState simulation,
    TimeProvider time,
    ILogger<PaymentProcessor> logger
) : BackgroundService
{
    public const string WebhookClientName = "webhooks";

    private readonly ConcurrentDictionary<Task, byte> _inFlight = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RequeueUnfinishedAsync(stoppingToken);

        await Task.WhenAll(
            ConsumeAsync(queue.ReadAllAsync(stoppingToken), ProcessAsync, stoppingToken),
            ConsumeAsync(refunds.ReadAllAsync(stoppingToken), ProcessRefundAsync, stoppingToken)
        );
    }

    private async Task ConsumeAsync(
        IAsyncEnumerable<Guid> items,
        Func<Guid, CancellationToken, Task> process,
        CancellationToken stoppingToken
    )
    {
        await foreach (var id in items)
        {
            // Each item is processed independently so that one slow webhook does not delay the rest.
            var task = process(id, stoppingToken);
            _inFlight.TryAdd(task, 0);
            _ = task.ContinueWith(t => _inFlight.TryRemove(t, out _), TaskScheduler.Default);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        // Let in-flight work observe cancellation and finish (its catch blocks log everything).
        await Task.WhenAll(_inFlight.Keys)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private async Task RequeueUnfinishedAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ProviderDbContext>();
        var unfinished = await db
            .Payments.Where(p => p.Status == ProviderPaymentStatus.Pending || p.WebhookDeliveredAt == null)
            .Select(p => p.Id)
            .ToListAsync(cancellationToken);
        foreach (var id in unfinished)
        {
            queue.Enqueue(id);
        }

        var unfinishedRefunds = await db
            .Refunds.Where(r => r.Status == ProviderRefundStatus.Pending || r.WebhookDeliveredAt == null)
            .Select(r => r.Id)
            .ToListAsync(cancellationToken);
        foreach (var id in unfinishedRefunds)
        {
            refunds.Enqueue(id);
        }
    }

    private async Task ProcessRefundAsync(Guid refundId, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Yield(); // run off the reader loop
            var settings = simulation.Settings;

            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ProviderDbContext>();
            var refund = await db.Refunds.SingleAsync(r => r.Id == refundId, cancellationToken);
            using var activity = ProviderTelemetry.Continue("process refund", refund.TraceParent);

            if (refund.Status == ProviderRefundStatus.Pending)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(settings.ProcessingDelayMs), time, cancellationToken);
                refund.Complete(time.GetUtcNow());
                await db.SaveChangesAsync(cancellationToken);
            }

            if (refund.WebhookDeliveredAt is not null)
            {
                return;
            }

            // One event: the outcome. Stable id, so a redelivery is recognisable as a duplicate.
            var webhook = new Webhook(
                $"{refund.Id:N}:refund.succeeded",
                "refund.succeeded",
                refund.CompletedAt ?? time.GetUtcNow(),
                refund.PaymentId.ToString(),
                refund.MerchantReference,
                null,
                refund.Id.ToString()
            );

            var delivered = true;
            for (var copy = 0; copy <= settings.DuplicateWebhooks; copy++)
            {
                delivered &= await DeliverAsync(options.Value.WebhookUrl, webhook, refundId, cancellationToken);
            }

            if (delivered)
            {
                refund.MarkWebhookDelivered(time.GetUtcNow());
                await db.SaveChangesAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutting down; unfinished refunds are queued again on the next start.
        }
#pragma warning disable CA1031 // A background worker must log every failure instead of failing silently.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogProcessingFailed(logger, ex, refundId);
        }
    }

    private async Task ProcessAsync(Guid paymentId, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Yield(); // run off the reader loop
            var settings = simulation.Settings;
            var webhookUrl = options.Value.WebhookUrl;

            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ProviderDbContext>();
            var payment = await db.Payments.SingleAsync(p => p.Id == paymentId, cancellationToken);
            using var activity = ProviderTelemetry.Continue("process payment", payment.TraceParent);

            if (payment.Status == ProviderPaymentStatus.Pending)
            {
                // Faster payments are decided at once; the standard route waits for the processing delay.
                if (!payment.Faster)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(settings.ProcessingDelayMs), time, cancellationToken);
                }

                var decline = settings.ShouldDecline(payment.Amount);
                payment.Complete(!decline, decline ? "insufficient_funds" : null, time.GetUtcNow());
                await db.SaveChangesAsync(cancellationToken);
            }

            if (payment.WebhookDeliveredAt is not null)
            {
                return;
            }

            // Two events per payment: processing, then the outcome. Event ids are stable, so a redelivery
            // (a duplicate) carries the same id and the merchant can recognise it (docs/api-contracts/mock-provider.md).
            var processing = Event(payment, "payment.processing", payment.CreatedAt);
            var outcome = Event(
                payment,
                payment.Status == ProviderPaymentStatus.Succeeded ? "payment.succeeded" : "payment.declined",
                payment.CompletedAt ?? time.GetUtcNow()
            );
            var ordered = settings.OutOfOrderWebhooks ? new[] { outcome, processing } : [processing, outcome];

            var delivered = true;
            foreach (var webhook in ordered)
            {
                for (var copy = 0; copy <= settings.DuplicateWebhooks; copy++)
                {
                    delivered &= await DeliverAsync(webhookUrl, webhook, paymentId, cancellationToken);
                }
            }

            if (delivered)
            {
                payment.MarkWebhookDelivered(time.GetUtcNow());
                await db.SaveChangesAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutting down; unfinished payments are queued again on the next start.
        }
#pragma warning disable CA1031 // A background worker must log every failure instead of failing silently.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogProcessingFailed(logger, ex, paymentId);
        }
    }

    private async Task<bool> DeliverAsync(Uri url, Webhook webhook, Guid paymentId, CancellationToken ct)
    {
        var http = httpClients.CreateClient(WebhookClientName);
        using var response = await http.PostAsJsonAsync(url, webhook, ct);
        if (response.IsSuccessStatusCode)
        {
            return true;
        }

        LogWebhookRejected(logger, paymentId, (int)response.StatusCode);
        return false;
    }

    private static Webhook Event(ProviderPayment payment, string type, DateTimeOffset occurredAt) =>
        new(
            $"{payment.Id:N}:{type}",
            type,
            occurredAt,
            payment.Id.ToString(),
            payment.MerchantReference,
            type == "payment.declined" ? payment.DeclineReason : null,
            null
        );

    /// <summary>A provider event, as delivered to the merchant's webhook URL.</summary>
    private sealed record Webhook(
        string EventId,
        string Type,
        DateTimeOffset OccurredAt,
        string ProviderPaymentId,
        string MerchantReference,
        string? DeclineReason,
        string? ProviderRefundId
    );

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Webhook for payment {PaymentId} was rejected with {StatusCode}"
    )]
    private static partial void LogWebhookRejected(ILogger logger, Guid paymentId, int statusCode);

    [LoggerMessage(Level = LogLevel.Error, Message = "Processing payment or refund {PaymentId} failed")]
    private static partial void LogProcessingFailed(ILogger logger, Exception exception, Guid paymentId);
}
