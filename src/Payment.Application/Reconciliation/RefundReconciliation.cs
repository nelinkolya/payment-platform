using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Payment.Application.Abstractions;
using Payment.Application.Common;
using Payment.Application.Messaging;
using Payment.Application.Payments;
using Payment.Application.Refunds;
using Payment.Domain.Refunds;

namespace Payment.Application.Reconciliation;

/// <summary>
/// Reconciliation of refunds whose true state we do not know (ADR 0007 applied to refunds, ADR 0009). The same
/// rules as for payments: a succeeded refund is applied as the provider's own event through the inbox (a later
/// webhook is a duplicate); "the provider has no record" fails the refund only when nothing can still reach the
/// provider, decided under the obligation lock with the outbox read before the refund.
/// </summary>
public sealed partial class RefundReconciliation(
    IApplicationDbContext db,
    IPaymentProviderClient provider,
    IObligationBalances balances,
    CompletePaymentFromWebhookHandler events,
    RefundCompletion completion,
    IOptions<ReconciliationOptions> options,
    TimeProvider time,
    ILogger<RefundReconciliation> logger
)
{
    public async Task<IReadOnlyList<Guid>> FindCandidatesAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var o = options.Value;
        var unknownBefore = now - o.UnknownAfter;
        var processingBefore = now - o.ProcessingStaleAfter;
        var requestedBefore = now - o.ReservedStaleAfter;

        return await (
            from r in db.Refunds.AsNoTracking()
            where
                (r.Status == RefundStatus.Unknown && r.UpdatedAt <= unknownBefore)
                || (r.Status == RefundStatus.Processing && r.UpdatedAt <= processingBefore)
                || (r.Status == RefundStatus.Requested && r.CreatedAt <= requestedBefore)
            join c in db.RefundReconciliationChecks on r.Id equals c.RefundId into checks
            from c in checks.DefaultIfEmpty()
            where c == null || c.NextCheckAt <= now
            orderby c == null ? 0 : 1, c == null ? r.UpdatedAt : c.NextCheckAt
            select r.Id
        )
            .Take(o.BatchSize)
            .ToListAsync(cancellationToken);
    }

    public async Task<ReconciliationOutcome> ReconcileAsync(Guid refundId, CancellationToken cancellationToken)
    {
        var traceParent = await db
            .OutboxMessages.Where(m => m.RefundId == refundId)
            .Select(m => m.TraceParent)
            .FirstOrDefaultAsync(cancellationToken);
        using var activity = PaymentTelemetry.StartContinuation("reconcile refund", traceParent);
        activity?.SetTag("refund.id", refundId);

        ReconciliationOutcome outcome;
        try
        {
            outcome = await CheckAsync(refundId, cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            await RecordAsync(refundId, ReconciliationOutcome.Error, CancellationToken.None);
            throw;
        }

        await RecordAsync(refundId, outcome, cancellationToken);
        activity?.SetTag("reconciliation.outcome", outcome.ToString());
        return outcome;
    }

    private async Task<ReconciliationOutcome> CheckAsync(Guid refundId, CancellationToken cancellationToken)
    {
        var askedAt = time.GetUtcNow();
        IReadOnlyList<ProviderCharge> refunds;
        try
        {
            refunds = await provider.LookupRefundsAsync(refundId, cancellationToken);
        }
        catch (ProviderUnavailableException ex)
        {
            LogLookupFailed(logger, ex, refundId);
            return ReconciliationOutcome.ProviderUnavailable;
        }

        switch (refunds.Count)
        {
            case 0:
                return await FailIfNeverReceivedAsync(refundId, askedAt, cancellationToken);

            case > 1:
                LogSeveralRefunds(logger, refundId, refunds.Count);
                return ReconciliationOutcome.NeedsAttention;
        }

        var found = refunds[0];
        if (found.State != ProviderChargeState.Succeeded)
        {
            // Still pending at the provider: the provider sends no "processing" event for refunds, so this is a
            // plain conditional status change (no money moves).
            return
                await RefundStatusChanges.MoveAsync(
                    db,
                    refundId,
                    RefundStatus.Processing,
                    time.GetUtcNow(),
                    found.ProviderPaymentId
                ) == 1
                ? ReconciliationOutcome.Applied
                : ReconciliationOutcome.Unchanged;
        }

        // The provider's own event id ("{provider refund id:N}:refund.succeeded"): the real webhook, whenever it
        // comes, is a duplicate.
        var eventId =
            (Guid.TryParse(found.ProviderPaymentId, out var id) ? id.ToString("N") : found.ProviderPaymentId)
            + ":"
            + CompletePaymentFromWebhookHandler.RefundSucceeded;
        var providerPaymentId = await db
            .Refunds.Where(r => r.Id == refundId)
            .Select(r => db.Payments.Where(p => p.Id == r.PaymentId).Select(p => p.ProviderPaymentId).Single())
            .SingleAsync(cancellationToken);
        var result = await events.HandleAsync(
            new ProviderWebhook(
                eventId,
                CompletePaymentFromWebhookHandler.RefundSucceeded,
                found.CreatedAt,
                providerPaymentId,
                refundId,
                null,
                found.ProviderPaymentId
            ),
            cancellationToken
        );
        return result == ProviderEventResult.Applied ? ReconciliationOutcome.Applied : ReconciliationOutcome.Unchanged;
    }

    /// <summary>
    /// The provider has no record (as of <paramref name="askedAt"/>). Fail the refund only if nothing can still
    /// reach the provider: the same transaction, lock and read order as for payments (ADR 0007 §4).
    /// </summary>
    private async Task<ReconciliationOutcome> FailIfNeverReceivedAsync(
        Guid refundId,
        DateTimeOffset askedAt,
        CancellationToken cancellationToken
    )
    {
        db.ChangeTracker.Clear();
        var obligationId = await db
            .Refunds.Where(r => r.Id == refundId)
            .Select(r => r.ObligationId)
            .SingleAsync(cancellationToken);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await balances.LockAsync(obligationId, cancellationToken);

        // 1. The outbox first: the dispatcher marks its message processed only after it moved the refund.
        var messages = await db
            .OutboxMessages.AsNoTracking()
            .Where(m => m.RefundId == refundId)
            .Select(m => new { m.ProcessedAt })
            .ToListAsync(cancellationToken);
        // 2. Then the refund.
        var refund = await db
            .Refunds.AsNoTracking()
            .Where(r => r.Id == refundId)
            .Select(r => new { r.Status, r.UpdatedAt })
            .SingleAsync(cancellationToken);

        var lastActivity = messages
            .Select(m => m.ProcessedAt ?? DateTimeOffset.MaxValue)
            .Append(refund.UpdatedAt)
            .Max();
        var quiet = lastActivity <= time.GetUtcNow() - options.Value.NotFoundFailAfter;

        if (refund.Status == RefundStatus.Processing && refund.UpdatedAt < askedAt)
        {
            await transaction.RollbackAsync(cancellationToken);
            LogProcessingNotFound(logger, refundId);
            return ReconciliationOutcome.NeedsAttention;
        }

        if (refund.Status is not (RefundStatus.Requested or RefundStatus.Unknown) || !quiet)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReconciliationOutcome.Unchanged;
        }

        var changed = await completion.CompleteAsync(
            refundId,
            false,
            null,
            PaymentReconciliation.NotFoundReason,
            cancellationToken
        );
        await transaction.CommitAsync(CancellationToken.None);
        return changed ? ReconciliationOutcome.FailedNotFound : ReconciliationOutcome.Unchanged;
    }

    private async Task RecordAsync(Guid refundId, ReconciliationOutcome outcome, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        var check = await db.RefundReconciliationChecks.SingleOrDefaultAsync(
            c => c.RefundId == refundId,
            cancellationToken
        );
        if (check is null)
        {
            check = new RefundReconciliationCheck(refundId);
            db.RefundReconciliationChecks.Add(check);
        }

        check.Record(outcome, time.GetUtcNow(), options.Value.RecheckDelay, options.Value.MaxRecheckDelay);
        await db.SaveChangesAsync(cancellationToken);
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Reconciliation could not ask the provider about refund {RefundId}"
    )]
    private static partial void LogLookupFailed(ILogger logger, Exception exception, Guid refundId);

    [LoggerMessage(
        Level = LogLevel.Critical,
        Message = "Provider has {Count} refunds for refund {RefundId}; nothing changed, needs attention"
    )]
    private static partial void LogSeveralRefunds(ILogger logger, Guid refundId, int count);

    [LoggerMessage(
        Level = LogLevel.Critical,
        Message = "Provider has no record of refund {RefundId}, which it accepted earlier; nothing changed, needs attention"
    )]
    private static partial void LogProcessingNotFound(ILogger logger, Guid refundId);
}
