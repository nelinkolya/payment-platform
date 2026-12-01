using Hangfire;
using Microsoft.Extensions.Options;
using Payment.Application.Common;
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
        // One trace per run; each payment's check joins that payment's own trace and links back to this run.
        using var run = PaymentTelemetry.Source.StartActivity(Id, System.Diagnostics.ActivityKind.Internal);
        var outcomes = new Dictionary<ReconciliationOutcome, int>();
        var deadline = time.GetUtcNow() + options.Value.RunBudget;

        // Payments first, then refunds, within one budget. One scope per item: one failure cannot poison the rest.
        IReadOnlyList<Guid> payments;
        IReadOnlyList<Guid> refunds;
        await using (var scope = scopes.CreateAsyncScope())
        {
            payments = await scope
                .ServiceProvider.GetRequiredService<PaymentReconciliation>()
                .FindCandidatesAsync(cancellationToken);
            refunds = await scope
                .ServiceProvider.GetRequiredService<RefundReconciliation>()
                .FindCandidatesAsync(cancellationToken);
        }

        await RunAsync(
            payments,
            (sp, id, ct) => sp.GetRequiredService<PaymentReconciliation>().ReconcileAsync(id, ct),
            outcomes,
            deadline,
            cancellationToken
        );
        await RunAsync(
            refunds,
            (sp, id, ct) => sp.GetRequiredService<RefundReconciliation>().ReconcileAsync(id, ct),
            outcomes,
            deadline,
            cancellationToken
        );

        if (payments.Count + refunds.Count > 0)
        {
            var summary = string.Join(", ", outcomes.Select(o => $"{o.Key}: {o.Value}"));
            LogRun(logger, payments.Count, refunds.Count, summary);
        }

        return outcomes;
    }

    private async Task RunAsync(
        IReadOnlyList<Guid> candidates,
        Func<IServiceProvider, Guid, CancellationToken, Task<ReconciliationOutcome>> reconcile,
        Dictionary<ReconciliationOutcome, int> outcomes,
        DateTimeOffset deadline,
        CancellationToken cancellationToken
    )
    {
        foreach (var id in candidates)
        {
            if (time.GetUtcNow() >= deadline)
            {
                return; // the rest wait for the next run; they keep their place (never-checked / longest-waiting first)
            }

            await using var scope = scopes.CreateAsyncScope();
            ReconciliationOutcome outcome;
            try
            {
                outcome = await reconcile(scope.ServiceProvider, id, cancellationToken);
            }
#pragma warning disable CA1031 // One item's failure must not stop the run.
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
            {
                LogFailed(logger, ex, id);
                continue;
            }

            outcomes[outcome] = outcomes.GetValueOrDefault(outcome) + 1;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Reconciling payment or refund {Id} failed")]
    private static partial void LogFailed(ILogger logger, Exception exception, Guid id);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Reconciled {Payments} payments and {Refunds} refunds: {Outcomes}"
    )]
    private static partial void LogRun(ILogger logger, int payments, int refunds, string outcomes);
}

/// <summary>Hangfire recurring job: delete expired keys, old outbox / inbox rows and finished checks.</summary>
public sealed class CleanupJob(MaintenanceCleanup cleanup)
{
    public const string Id = "cleanup";

    [DisableConcurrentExecution(timeoutInSeconds: 300)]
    [AutomaticRetry(Attempts = 0)] // no hidden retries: the next daily run is the retry
    public Task<CleanupResult> RunAsync(CancellationToken cancellationToken) => cleanup.RunAsync(cancellationToken);
}
