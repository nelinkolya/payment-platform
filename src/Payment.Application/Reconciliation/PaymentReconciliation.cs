using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Payment.Application.Abstractions;
using Payment.Application.Common;
using Payment.Application.Messaging;
using Payment.Application.Payments;
using Payment.Domain.Payments;

namespace Payment.Application.Reconciliation;

public sealed class ReconciliationOptions
{
    public const string SectionName = "Reconciliation";

    /// <summary>Cron schedule of the reconciliation job (default: every minute).</summary>
    public string Schedule { get; set; } = "* * * * *";

    /// <summary>
    /// One run stops starting new checks after this long. A check already started can still take up to the
    /// provider pipeline's total timeout (20 s), so budget + that timeout stays inside the one-minute schedule.
    /// </summary>
    public TimeSpan RunBudget { get; set; } = TimeSpan.FromSeconds(35);

    /// <summary>An Unknown payment is checked once it has been Unknown this long (outbox retries come first).</summary>
    public TimeSpan UnknownAfter { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>A Processing payment with no outcome after this long probably lost its webhook.</summary>
    public TimeSpan ProcessingStaleAfter { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>A Reserved payment still not submitted after this long is checked too.</summary>
    public TimeSpan ReservedStaleAfter { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// "The provider has never heard of it" turns into Failed only after the last submission attempt ended at
    /// least this long ago and no submission is pending: a very late request must not land after we released
    /// the reservation.
    /// </summary>
    public TimeSpan NotFoundFailAfter { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>After an inconclusive check, the payment is checked again after this delay, doubling each time.</summary>
    public TimeSpan RecheckDelay { get; set; } = TimeSpan.FromMinutes(1);

    public TimeSpan MaxRecheckDelay { get; set; } = TimeSpan.FromHours(1);

    public int BatchSize { get; set; } = 50;
}

public enum ReconciliationOutcome
{
    /// <summary>The provider's state was applied (as a provider event).</summary>
    Applied,

    /// <summary>The provider had no record and nothing is pending: Failed, reservation released.</summary>
    FailedNotFound,

    /// <summary>Nothing to change yet (pending at the provider, submission still in progress, too recent).</summary>
    Unchanged,

    /// <summary>The provider's records are ambiguous (several charges): nothing changed, needs a human.</summary>
    NeedsAttention,

    /// <summary>The provider could not be asked; try again after the base delay (no growing backoff).</summary>
    ProviderUnavailable,

    /// <summary>The check itself failed unexpectedly (logged by the job); backs off like an inconclusive check.</summary>
    Error,
}

/// <summary>
/// When a payment was last reconciled and when to look again: inconclusive payments back off instead of
/// occupying the head of every run (no starvation of the others).
/// </summary>
public sealed class ReconciliationCheck
{
    private ReconciliationCheck() { }

    public ReconciliationCheck(Guid paymentId) => PaymentId = paymentId;

    public Guid PaymentId { get; private set; }

    public int Checks { get; private set; }

    public DateTimeOffset LastCheckedAt { get; private set; }

    public DateTimeOffset NextCheckAt { get; private set; }

    public string LastOutcome { get; private set; } = null!;

    /// <summary>
    /// Backoff grows only while the same inconclusive outcome repeats; a different outcome starts over. An
    /// unreachable provider is retried after the base delay every time, so the payment converges within a
    /// run or two once the provider answers again (ADR 0007).
    /// </summary>
    public void Record(ReconciliationOutcome outcome, DateTimeOffset now, TimeSpan baseDelay, TimeSpan maxDelay)
    {
        var name = outcome.ToString();
        Checks = name == LastOutcome ? Checks + 1 : 1;
        LastCheckedAt = now;
        LastOutcome = name;
        NextCheckAt = now + Backoff(outcome, Checks, baseDelay, maxDelay);
    }

    /// <summary>The delay before the next check, shared by payment and refund checks.</summary>
    public static TimeSpan Backoff(ReconciliationOutcome outcome, int checks, TimeSpan baseDelay, TimeSpan maxDelay)
    {
        // In double: base × 2^n would overflow long for a large base delay.
        var growth = outcome == ReconciliationOutcome.ProviderUnavailable ? 1d : Math.Pow(2, Math.Min(checks - 1, 30));
        return TimeSpan.FromTicks((long)Math.Min(baseDelay.Ticks * growth, maxDelay.Ticks));
    }
}

/// <summary>The same as <see cref="ReconciliationCheck"/>, for a refund (ADR 0009).</summary>
public sealed class RefundReconciliationCheck
{
    private RefundReconciliationCheck() { }

    public RefundReconciliationCheck(Guid refundId) => RefundId = refundId;

    public Guid RefundId { get; private set; }

    public int Checks { get; private set; }

    public DateTimeOffset LastCheckedAt { get; private set; }

    public DateTimeOffset NextCheckAt { get; private set; }

    public string LastOutcome { get; private set; } = null!;

    public void Record(ReconciliationOutcome outcome, DateTimeOffset now, TimeSpan baseDelay, TimeSpan maxDelay)
    {
        var name = outcome.ToString();
        Checks = name == LastOutcome ? Checks + 1 : 1;
        LastCheckedAt = now;
        LastOutcome = name;
        NextCheckAt = now + ReconciliationCheck.Backoff(outcome, Checks, baseDelay, maxDelay);
    }
}

/// <summary>
/// Finds payments whose true state we do not know and asks the provider (ADR 0007). The provider's answer is
/// applied as the provider event it corresponds to, with the provider's own event id, through the inbox: so a
/// webhook that arrives later is a duplicate, and the state machine still guards every transition.
/// </summary>
public sealed partial class PaymentReconciliation(
    IApplicationDbContext db,
    IPaymentProviderClient provider,
    IObligationBalances balances,
    CompletePaymentFromWebhookHandler events,
    PaymentCompletion completion,
    IOptions<ReconciliationOptions> options,
    TimeProvider time,
    ILogger<PaymentReconciliation> logger
)
{
    public const string NotFoundReason = "not_found_at_provider";

    public async Task<IReadOnlyList<Guid>> FindCandidatesAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var o = options.Value;
        var unknownBefore = now - o.UnknownAfter;
        var processingBefore = now - o.ProcessingStaleAfter;
        var reservedBefore = now - o.ReservedStaleAfter;

        return await (
            from p in db.Payments.AsNoTracking()
            where
                (p.Status == PaymentStatus.Unknown && p.UpdatedAt <= unknownBefore)
                || (p.Status == PaymentStatus.Processing && p.UpdatedAt <= processingBefore)
                || (p.Status == PaymentStatus.Reserved && p.CreatedAt <= reservedBefore)
            join c in db.ReconciliationChecks on p.Id equals c.PaymentId into checks
            from c in checks.DefaultIfEmpty()
            where c == null || c.NextCheckAt <= now
            // Never checked first, then the longest-waiting: every candidate gets its turn.
            orderby c == null ? 0 : 1, c == null ? p.UpdatedAt : c.NextCheckAt
            select p.Id
        )
            .Take(o.BatchSize)
            .ToListAsync(cancellationToken);
    }

    /// <summary>Checks one payment with the provider and records when to look at it again.</summary>
    public async Task<ReconciliationOutcome> ReconcileAsync(Guid paymentId, CancellationToken cancellationToken)
    {
        // Part of the payment's own trace (the request that created it), linked to this reconciliation run.
        var traceParent = await db
            .OutboxMessages.Where(m => m.PaymentId == paymentId && m.Type == OutboxMessage.SubmitPayment)
            .Select(m => m.TraceParent)
            .FirstOrDefaultAsync(cancellationToken);
        using var activity = PaymentTelemetry.StartContinuation("reconcile payment", traceParent);
        activity?.SetTag("payment.id", paymentId);

        ReconciliationOutcome outcome;
        try
        {
            outcome = await CheckAsync(paymentId, cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Still recorded, so a payment that keeps failing backs off instead of heading every run.
            await RecordAsync(paymentId, ReconciliationOutcome.Error, CancellationToken.None);
            throw;
        }

        await RecordAsync(paymentId, outcome, cancellationToken);
        activity?.SetTag("reconciliation.outcome", outcome.ToString());
        return outcome;
    }

    private async Task<ReconciliationOutcome> CheckAsync(Guid paymentId, CancellationToken cancellationToken)
    {
        // Anything that reached the provider before this moment must be in its answer.
        var askedAt = time.GetUtcNow();
        IReadOnlyList<ProviderCharge> charges;
        try
        {
            charges = await provider.LookupAsync(paymentId, cancellationToken);
        }
        catch (ProviderUnavailableException ex)
        {
            LogLookupFailed(logger, ex, paymentId);
            return ReconciliationOutcome.ProviderUnavailable;
        }

        switch (charges.Count)
        {
            case 0:
                return await FailIfNeverReceivedAsync(paymentId, askedAt, cancellationToken);

            case > 1:
                // Should not happen with idempotent submissions. Any choice could release a reservation the
                // provider holds money for, so nothing is changed: this needs a human.
                LogSeveralCharges(logger, paymentId, charges.Count);
                return ReconciliationOutcome.NeedsAttention;
        }

        var charge = charges[0];
        var type = charge.State switch
        {
            ProviderChargeState.Succeeded => CompletePaymentFromWebhookHandler.Succeeded,
            ProviderChargeState.Declined => CompletePaymentFromWebhookHandler.Declined,
            _ => CompletePaymentFromWebhookHandler.Processing,
        };

        // The same event id the provider uses ("{provider payment id:N}:{type}"), so the real webhook, if it
        // ever arrives, is recognised as a duplicate.
        var eventId =
            (
                Guid.TryParse(charge.ProviderPaymentId, out var providerId)
                    ? providerId.ToString("N")
                    : charge.ProviderPaymentId
            )
            + ":"
            + type;
        var result = await events.HandleAsync(
            new ProviderWebhook(
                eventId,
                type,
                time.GetUtcNow(),
                charge.ProviderPaymentId,
                paymentId,
                charge.DeclineReason
            ),
            cancellationToken
        );
        return result == ProviderEventResult.Applied ? ReconciliationOutcome.Applied : ReconciliationOutcome.Unchanged;
    }

    /// <summary>
    /// The provider has no record (as of <paramref name="askedAt"/>). Fail the payment only if nothing can
    /// still reach the provider: decided
    /// inside one transaction under the obligation's lock, reading the outbox <em>before</em> the payment, so
    /// a submission that is being accepted right now is seen either as still open or as already Processing.
    /// </summary>
    private async Task<ReconciliationOutcome> FailIfNeverReceivedAsync(
        Guid paymentId,
        DateTimeOffset askedAt,
        CancellationToken cancellationToken
    )
    {
        db.ChangeTracker.Clear();
        var obligationId = await db
            .Payments.Where(p => p.Id == paymentId)
            .Select(p => p.ObligationId)
            .SingleAsync(cancellationToken);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await balances.LockAsync(obligationId, cancellationToken); // completions of this obligation wait

        // 1. The outbox first: a dispatcher marks its message processed only after it moved the payment.
        var messages = await db
            .OutboxMessages.AsNoTracking()
            .Where(m => m.PaymentId == paymentId && m.Type == OutboxMessage.SubmitPayment)
            .Select(m => new { m.ProcessedAt })
            .ToListAsync(cancellationToken);
        // 2. Then the payment.
        var payment = await db
            .Payments.AsNoTracking()
            .Where(p => p.Id == paymentId)
            .Select(p => new { p.Status, p.UpdatedAt })
            .SingleAsync(cancellationToken);

        // Quiet since the last thing that could have reached the provider: the last submission attempt or the
        // last status change. Retries do not change the payment's UpdatedAt (Unknown → Unknown is no transition).
        var lastActivity = messages
            .Select(m => m.ProcessedAt ?? DateTimeOffset.MaxValue)
            .Append(payment.UpdatedAt)
            .Max();
        var quiet = lastActivity <= time.GetUtcNow() - options.Value.NotFoundFailAfter;

        // Accepted by the provider before we asked, yet unknown to it: an anomaly, not a failure. Money may
        // have moved, so the reservation stays and a human looks. (Accepted after we asked is just a lookup
        // that came too early: the next run sees the charge.)
        if (payment.Status == PaymentStatus.Processing && payment.UpdatedAt < askedAt)
        {
            await transaction.RollbackAsync(cancellationToken);
            LogProcessingNotFound(logger, paymentId);
            return ReconciliationOutcome.NeedsAttention;
        }

        if (payment.Status is not (PaymentStatus.Unknown or PaymentStatus.Reserved) || !quiet)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ReconciliationOutcome.Unchanged;
        }

        // Every submission attempt has ended long ago and the provider has no record: no money moved.
        var changed = await completion.CompleteAsync(paymentId, false, null, NotFoundReason, cancellationToken);
        await transaction.CommitAsync(CancellationToken.None);
        return changed ? ReconciliationOutcome.FailedNotFound : ReconciliationOutcome.Unchanged;
    }

    private async Task RecordAsync(Guid paymentId, ReconciliationOutcome outcome, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        var check = await db.ReconciliationChecks.SingleOrDefaultAsync(
            c => c.PaymentId == paymentId,
            cancellationToken
        );
        if (check is null)
        {
            check = new ReconciliationCheck(paymentId);
            db.ReconciliationChecks.Add(check);
        }

        check.Record(outcome, time.GetUtcNow(), options.Value.RecheckDelay, options.Value.MaxRecheckDelay);
        await db.SaveChangesAsync(cancellationToken);
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Reconciliation could not ask the provider about payment {PaymentId}"
    )]
    private static partial void LogLookupFailed(ILogger logger, Exception exception, Guid paymentId);

    [LoggerMessage(
        Level = LogLevel.Critical,
        Message = "Provider has {Count} charges for payment {PaymentId}; nothing changed, needs attention"
    )]
    private static partial void LogSeveralCharges(ILogger logger, Guid paymentId, int count);

    [LoggerMessage(
        Level = LogLevel.Critical,
        Message = "Provider has no record of payment {PaymentId}, which it accepted earlier; nothing changed, needs attention"
    )]
    private static partial void LogProcessingNotFound(ILogger logger, Guid paymentId);
}
