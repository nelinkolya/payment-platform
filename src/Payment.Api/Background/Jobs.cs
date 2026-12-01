using Hangfire;
using Microsoft.Extensions.Options;
using Payment.Application.Reconciliation;

namespace Payment.Api.Background;

/// <summary>
/// Hangfire recurring job: reconcile payments whose state we do not know (ADR 0007). One scope per payment,
/// so one failure cannot poison the others. Never runs twice at once across instances.
/// </summary>
public sealed partial class ReconciliationJob(
    IServiceScopeFactory scopes,
    IOptions<ReconciliationOptions> options,
    TimeProvider time,
    ILogger<ReconciliationJob> logger
)
{
    public const string Id = "reconcile-payments";

    // A run ends within RunBudget + one provider timeout, inside the schedule; the lock only guards a run that
    // overlaps anyway (a manual trigger, a slow database), and a skipped run is harmless: the next comes in a minute.
    [DisableConcurrentExecution(timeoutInSeconds: 5)]
    [AutomaticRetry(Attempts = 0)] // the next scheduled run is the retry
    public async Task<Dictionary<ReconciliationOutcome, int>> RunAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<Guid> candidates;
        await using (var scope = scopes.CreateAsyncScope())
        {
            candidates = await scope
                .ServiceProvider.GetRequiredService<PaymentReconciliation>()
                .FindCandidatesAsync(cancellationToken);
        }

        var outcomes = new Dictionary<ReconciliationOutcome, int>();
        var deadline = time.GetUtcNow() + options.Value.RunBudget;
        foreach (var paymentId in candidates)
        {
            if (time.GetUtcNow() >= deadline)
            {
                break; // the rest wait for the next run; they keep their place (never-checked / longest-waiting first)
            }

            await using var scope = scopes.CreateAsyncScope();
            ReconciliationOutcome outcome;
            try
            {
                outcome = await scope
                    .ServiceProvider.GetRequiredService<PaymentReconciliation>()
                    .ReconcileAsync(paymentId, cancellationToken);
            }
#pragma warning disable CA1031 // One payment's failure must not stop the run.
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
            {
                LogFailed(logger, ex, paymentId);
                continue;
            }

            outcomes[outcome] = outcomes.GetValueOrDefault(outcome) + 1;
        }

        if (candidates.Count > 0)
        {
            var summary = string.Join(", ", outcomes.Select(o => $"{o.Key}: {o.Value}"));
            LogRun(logger, candidates.Count, summary);
        }

        return outcomes;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Reconciling payment {PaymentId} failed")]
    private static partial void LogFailed(ILogger logger, Exception exception, Guid paymentId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Reconciled {Count} payments: {Outcomes}")]
    private static partial void LogRun(ILogger logger, int count, string outcomes);
}

/// <summary>Hangfire recurring job: delete expired keys, old outbox / inbox rows and finished checks.</summary>
public sealed class CleanupJob(MaintenanceCleanup cleanup)
{
    public const string Id = "cleanup";

    [DisableConcurrentExecution(timeoutInSeconds: 300)]
    [AutomaticRetry(Attempts = 0)] // no hidden retries: the next daily run is the retry
    public Task<CleanupResult> RunAsync(CancellationToken cancellationToken) => cleanup.RunAsync(cancellationToken);
}
