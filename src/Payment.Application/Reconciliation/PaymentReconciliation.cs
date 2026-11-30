using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Payment.Application.Abstractions;
using Payment.Application.Payments;
using Payment.Domain.Payments;

namespace Payment.Application.Reconciliation;

public sealed class ReconciliationOptions
{
    public const string SectionName = "Reconciliation";

    /// <summary>Cron schedule of the reconciliation job (default: every minute).</summary>
    public string Schedule { get; set; } = "* * * * *";

    /// <summary>
    /// One run stops starting new checks after this long, so it finishes before the next scheduled run
    /// (each check can take up to the provider pipeline's total timeout).
    /// </summary>
    public TimeSpan RunBudget { get; set; } = TimeSpan.FromSeconds(40);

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

    /// <summary>The provider could not be asked; try again later.</summary>
    ProviderUnavailable,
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

    public void Record(ReconciliationOutcome outcome, DateTimeOffset now, TimeSpan baseDelay, TimeSpan maxDelay)
    {
        Checks++;
        LastCheckedAt = now;
        LastOutcome = outcome.ToString();
        var delay = TimeSpan.FromTicks(Math.Min(baseDelay.Ticks * (1L << Math.Min(Checks - 1, 30)), maxDelay.Ticks));
        NextCheckAt = now + delay;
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
        var outcome = await CheckAsync(paymentId, cancellationToken);
        await RecordAsync(paymentId, outcome, cancellationToken);
        return outcome;
    }

    private async Task<ReconciliationOutcome> CheckAsync(Guid paymentId, CancellationToken cancellationToken)
    {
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
                return await FailIfNeverReceivedAsync(paymentId, cancellationToken);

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
    /// The provider has no record. Fail the payment only if nothing can still reach the provider: decided
    /// inside one transaction under the obligation's lock, reading the outbox <em>before</em> the payment, so
    /// a submission that is being accepted right now is seen either as still open or as already Processing.
    /// </summary>
    private async Task<ReconciliationOutcome> FailIfNeverReceivedAsync(
        Guid paymentId,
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
            .Where(m => m.PaymentId == paymentId)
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

        // Processing means the provider accepted it once: "not found" now is an anomaly, not a failure.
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
}
