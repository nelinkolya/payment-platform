using Microsoft.Extensions.Options;
using Payment.Application.Abstractions;
using Payment.Application.Messaging;
using Payment.Application.Payments;

namespace Payment.Api.Background;

/// <summary>
/// Sweeps the outbox: submits payments whose inline dispatch never happened (crash after commit), failed
/// (provider down: retried with backoff), or was abandoned (expired lease). Several instances can run at
/// once; claiming with READPAST keeps them off each other's messages (ADR 0006).
/// </summary>
internal sealed partial class OutboxWorker(
    IServiceScopeFactory scopes,
    IOptions<OutboxOptions> options,
    TimeProvider time,
    ILogger<OutboxWorker> logger
) : BackgroundService
{
    private const int BatchSize = 20;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SweepOnceAsync(stoppingToken);
                await Task.Delay(options.Value.PollInterval, time, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // A background worker logs and keeps going.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogSweepFailed(logger, ex);
                await Task.Delay(options.Value.PollInterval, time, stoppingToken);
            }
        }
    }

    private async Task SweepOnceAsync(CancellationToken stoppingToken)
    {
        // One message per claim, so each provider call runs inside a fresh lease of its own.
        for (var i = 0; i < BatchSize && !stoppingToken.IsCancellationRequested; i++)
        {
            await using var scope = scopes.CreateAsyncScope();
            var claim = await scope
                .ServiceProvider.GetRequiredService<IOutboxStore>()
                .ClaimNextDueAsync(options.Value.Lease, stoppingToken);
            if (claim is not { } claimed)
            {
                return;
            }

            // PaymentSubmission records any failure as an attempt; nothing here stops the rest of the sweep.
            await scope
                .ServiceProvider.GetRequiredService<PaymentSubmission>()
                .ProcessClaimedAsync(claimed.Id, claimed.Token, stoppingToken);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Outbox sweep failed")]
    private static partial void LogSweepFailed(ILogger logger, Exception exception);
}
