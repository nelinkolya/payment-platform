using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Payment.Application.Abstractions;
using Payment.Application.Common;
using Payment.Application.Messaging;
using Payment.Application.Persistence;

namespace Payment.Application.Reconciliation;

/// <summary>
/// Finds out the true state of something we sent the provider (a payment or a refund) when we do not know it
/// (ADR 0007, ADR 0009). The flow is the same for both subjects; the subclasses say how to read, look up,
/// apply and fail their subject:
/// <list type="bullet">
/// <item>no answer from the provider → <see cref="ReconciliationOutcome.ProviderUnavailable"/>;</item>
/// <item>several records → nothing changed, a human looks;</item>
/// <item>one record → applied as the provider's own event through the inbox, so a later webhook is a duplicate;</item>
/// <item>no record → failed only if nothing can still reach the provider (<see cref="FailIfNeverReceivedAsync"/>).</item>
/// </list>
/// Every check is recorded, so inconclusive subjects back off.
/// </summary>
public abstract class ProviderReconciliation<TCheck>(
    PaymentsDbContext db,
    ObligationBalances balances,
    IOptions<ReconciliationOptions> options,
    TimeProvider time,
    ILogger logger
)
    where TCheck : ReconciliationCheckBase
{
    public const string NotFoundReason = "not_found_at_provider";

    /// <summary>"payment" or "refund": trace names, tags and logs.</summary>
    protected abstract string Subject { get; }

    protected ReconciliationOptions Options => options.Value;

    protected PaymentsDbContext Db => db;

    protected TimeProvider Time => time;

    /// <summary>The subjects due for a check, never-checked first, then the longest-waiting.</summary>
    public abstract Task<IReadOnlyList<Guid>> FindCandidatesAsync(CancellationToken cancellationToken);

    /// <summary>The outbox messages that submit this subject to the provider.</summary>
    protected abstract IQueryable<OutboxMessage> SubmissionsOf(Guid id);

    /// <summary>What the provider has for this subject; throws <see cref="ProviderUnavailableException"/>.</summary>
    protected abstract Task<IReadOnlyList<ProviderCharge>> LookupAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Applies the provider's single record of this subject.</summary>
    protected abstract Task<ReconciliationOutcome> ApplyAsync(
        Guid id,
        ProviderCharge found,
        CancellationToken cancellationToken
    );

    protected abstract Task<int> ObligationOfAsync(Guid id, CancellationToken cancellationToken);

    protected abstract Task<SubjectState> ReadStateAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Fails the subject through its completion (money and ledger); false if it was already final.</summary>
    protected abstract Task<bool> FailNotFoundAsync(Guid id, CancellationToken cancellationToken);

    protected abstract DbSet<TCheck> Checks { get; }

    protected abstract TCheck NewCheck(Guid id);

    /// <summary>Checks one subject with the provider and records when to look at it again.</summary>
    public async Task<ReconciliationOutcome> ReconcileAsync(Guid id, CancellationToken cancellationToken)
    {
        // Part of the subject's own trace (the request that created it), linked to this reconciliation run.
        var traceParent = await SubmissionsOf(id).Select(m => m.TraceParent).FirstOrDefaultAsync(cancellationToken);
        using var activity = PaymentTelemetry.StartContinuation("reconcile " + Subject, traceParent);
        activity?.SetTag(Subject + ".id", id);

        ReconciliationOutcome outcome;
        try
        {
            outcome = await CheckAsync(id, cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Still recorded, so a subject that keeps failing backs off instead of heading every run.
            await RecordAsync(id, ReconciliationOutcome.Error, CancellationToken.None);
            throw;
        }

        await RecordAsync(id, outcome, cancellationToken);
        activity?.SetTag("reconciliation.outcome", outcome.ToString());
        return outcome;
    }

    private async Task<ReconciliationOutcome> CheckAsync(Guid id, CancellationToken cancellationToken)
    {
        // Anything that reached the provider before this moment must be in its answer.
        var askedAt = time.GetUtcNow();
        IReadOnlyList<ProviderCharge> found;
        try
        {
            found = await LookupAsync(id, cancellationToken);
        }
        catch (ProviderUnavailableException ex)
        {
            ReconciliationLog.LookupFailed(logger, ex, Subject, id);
            return ReconciliationOutcome.ProviderUnavailable;
        }

        switch (found.Count)
        {
            case 0:
                return await FailIfNeverReceivedAsync(id, askedAt, cancellationToken);

            case > 1:
                // Should not happen with idempotent submissions. Any choice could release money the provider
                // holds, so nothing is changed: this needs a human.
                ReconciliationLog.SeveralRecords(logger, found.Count, Subject, id);
                return ReconciliationOutcome.NeedsAttention;
        }

        return await ApplyAsync(id, found[0], cancellationToken);
    }

    /// <summary>
    /// The provider has no record (as of <paramref name="askedAt"/>). Fail the subject only if nothing can still
    /// reach the provider: decided inside one transaction under the obligation's lock, reading the outbox
    /// <em>before</em> the subject, so a submission that is being accepted right now is seen either as still open
    /// or as already Processing (ADR 0007 §4).
    /// </summary>
    private async Task<ReconciliationOutcome> FailIfNeverReceivedAsync(
        Guid id,
        DateTimeOffset askedAt,
        CancellationToken cancellationToken
    )
    {
        db.ChangeTracker.Clear();
        var obligationId = await ObligationOfAsync(id, cancellationToken);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await balances.LockAsync(obligationId, cancellationToken); // completions of this obligation wait

        // 1. The outbox first: a dispatcher marks its message processed only after it moved the subject.
        var processedAt = await SubmissionsOf(id)
            .AsNoTracking()
            .Select(m => m.ProcessedAt)
            .ToListAsync(cancellationToken);
        // 2. Then the subject.
        var state = await ReadStateAsync(id, cancellationToken);

        // Quiet since the last thing that could have reached the provider: the last submission attempt or the
        // last status change. Retries do not change UpdatedAt (Unknown → Unknown is no transition).
        var lastActivity = processedAt.Select(p => p ?? DateTimeOffset.MaxValue).Append(state.UpdatedAt).Max();
        var quiet = lastActivity <= time.GetUtcNow() - Options.NotFoundFailAfter;

        // Accepted by the provider before we asked, yet unknown to it: an anomaly, not a failure. Money may
        // have moved, so nothing is released and a human looks. (Accepted after we asked is just a lookup that
        // came too early: the next run sees the record.)
        if (state.AcceptedByProvider && state.UpdatedAt < askedAt)
        {
            await transaction.RollbackAsync(cancellationToken);
            ReconciliationLog.ProcessingNotFound(logger, Subject, id);
            return ReconciliationOutcome.NeedsAttention;
        }

        if (!state.NotYetAccepted || !quiet)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReconciliationOutcome.Unchanged;
        }

        // Every submission attempt has ended long ago and the provider has no record: no money moved.
        var changed = await FailNotFoundAsync(id, cancellationToken);
        await transaction.CommitAsync(CancellationToken.None);
        return changed ? ReconciliationOutcome.FailedNotFound : ReconciliationOutcome.Unchanged;
    }

    private async Task RecordAsync(Guid id, ReconciliationOutcome outcome, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        var check = await Checks.FindAsync([id], cancellationToken);
        if (check is null)
        {
            check = NewCheck(id);
            Checks.Add(check);
        }

        check.Record(outcome, time.GetUtcNow(), Options.RecheckDelay, Options.MaxRecheckDelay);
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <param name="AcceptedByProvider">Processing: the provider accepted it.</param>
    /// <param name="NotYetAccepted">Still waiting to be accepted (Reserved/Requested, or Unknown).</param>
    /// <param name="UpdatedAt">The last status change.</param>
    protected sealed record SubjectState(bool AcceptedByProvider, bool NotYetAccepted, DateTimeOffset UpdatedAt);
}

internal static partial class ReconciliationLog
{
    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Reconciliation could not ask the provider about {Subject} {Id}"
    )]
    public static partial void LookupFailed(ILogger logger, Exception exception, string subject, Guid id);

    [LoggerMessage(
        Level = LogLevel.Critical,
        Message = "Provider has {Count} records for {Subject} {Id}; nothing changed, needs attention"
    )]
    public static partial void SeveralRecords(ILogger logger, int count, string subject, Guid id);

    [LoggerMessage(
        Level = LogLevel.Critical,
        Message = "Provider has no record of {Subject} {Id}, which it accepted earlier; nothing changed, needs attention"
    )]
    public static partial void ProcessingNotFound(ILogger logger, string subject, Guid id);
}
