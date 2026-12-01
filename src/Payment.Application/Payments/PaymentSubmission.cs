using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Payment.Application.Abstractions;
using Payment.Application.Common;
using Payment.Application.Messaging;
using Payment.Application.Refunds;
using Payment.Domain.Payments;
using Payment.Domain.Refunds;

namespace Payment.Application.Payments;

/// <summary>
/// Dispatches the outbox: <c>submit-payment</c> sends a payment to the provider, <c>submit-refund</c> a refund
/// (ADR 0009), and records what came back. Both share the claim, the lease, the retries and "gave up". Run inline right after the creating transaction commits, and by the background worker for
/// anything left over (a crash after commit, a provider that was down, an expired lease).
/// </summary>
/// <remarks>
/// <para>
/// Safe to run more than once for the same payment: every submission carries Idempotency-Key = payment id
/// (ADR 0005), so the provider never charges twice, and status changes are conditional on the transition
/// being allowed.
/// </para>
/// <para>
/// Every claim has its own token, and every update of the message is conditioned on still holding it: a
/// dispatcher whose lease expired (slow provider call) and was taken over cannot clear the new owner's lease
/// or overwrite its attempt count.
/// </para>
/// </remarks>
public sealed partial class PaymentSubmission(
    IApplicationDbContext db,
    IOutboxStore outbox,
    IPaymentProviderClient provider,
    PaymentCompletion completion,
    RefundCompletion refundCompletion,
    IOptions<OutboxOptions> options,
    TimeProvider time,
    ILogger<PaymentSubmission> logger
)
{
    /// <summary>Dispatches one message if it can be claimed (nobody else is working on it).</summary>
    public async Task DispatchAsync(long messageId, CancellationToken cancellationToken)
    {
        if (await outbox.TryClaimAsync(messageId, options.Value.Lease, cancellationToken) is { } token)
        {
            await ProcessClaimedAsync(messageId, token, cancellationToken);
        }
    }

    /// <summary>Processes a message this dispatcher holds the claim <paramref name="token"/> for.</summary>
    public async Task ProcessClaimedAsync(long messageId, Guid token, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        var message = await db.OutboxMessages.AsNoTracking().SingleAsync(m => m.Id == messageId, cancellationToken);

        // Continue the trace of the request that wrote the message (ADR 0010): the provider call below carries it.
        using var activity = PaymentTelemetry.StartContinuation("outbox " + message.Type, message.TraceParent);
        activity?.SetTag("payment.id", message.PaymentId);
        activity?.SetTag("refund.id", message.RefundId);
        activity?.SetTag("outbox.attempt", message.Attempts + 1);
        try
        {
            if (message.Type == OutboxMessage.SubmitRefund)
            {
                await SubmitRefundAsync(message, token);
            }
            else
            {
                await SubmitAsync(message, token, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Any other failure (database, unexpected client error) counts as an attempt,
        // so a message that keeps failing reaches "gave up" instead of being retried every lease forever.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogUnexpected(logger, ex, message.PaymentId);
            await ScheduleRetryAsync(message, token, ex.Message);
        }
    }

    private async Task SubmitAsync(OutboxMessage message, Guid token, CancellationToken cancellationToken)
    {
        var payment = await db
            .Payments.Where(p => p.Id == message.PaymentId)
            .Select(p => new { p.Status, p.Amount })
            .SingleOrDefaultAsync(cancellationToken);

        if (payment?.Status is not (PaymentStatus.Reserved or PaymentStatus.Unknown))
        {
            // Already accepted, already final, or gone: nothing left to submit.
            await MarkProcessedAsync(message.Id, token, error: null);
            return;
        }

        try
        {
            switch (await provider.SubmitAsync(message.PaymentId, payment.Amount, CancellationToken.None))
            {
                case ProviderSubmission.Accepted accepted:
                    await PaymentStatusChanges.MoveAsync(
                        db,
                        message.PaymentId,
                        PaymentStatus.Processing,
                        time.GetUtcNow(),
                        accepted.ProviderPaymentId
                    );
                    await MarkProcessedAsync(message.Id, token, error: null);
                    break;

                // A refusal proves nothing was charged only if no earlier attempt could have charged. After an
                // ambiguous attempt (the payment is Unknown, or this is a retry), the money may already have
                // moved: failing the payment now would release a reservation the provider is holding money for.
                case ProviderSubmission.Rejected rejected
                    when message.Attempts == 0 && payment.Status == PaymentStatus.Reserved:
                    await completion.CompleteAsync(
                        message.PaymentId,
                        false,
                        null,
                        rejected.Reason,
                        CancellationToken.None
                    );
                    await MarkProcessedAsync(message.Id, token, error: null);
                    break;

                case ProviderSubmission.Rejected rejected:
                    await PaymentStatusChanges.MoveAsync(
                        db,
                        message.PaymentId,
                        PaymentStatus.Unknown,
                        time.GetUtcNow()
                    );
                    await ScheduleRetryAsync(
                        message,
                        token,
                        $"refused ({rejected.Reason}) after an earlier ambiguous attempt"
                    );
                    break;
            }
        }
        catch (ProviderUnavailableException ex)
        {
            // Timeout ≠ failure: the provider may have taken the money. Unknown now, and try again later with
            // the same key; the retry either finds the charge or makes it.
            LogProviderUnavailable(logger, ex, message.PaymentId, message.Attempts + 1);
            await PaymentStatusChanges.MoveAsync(db, message.PaymentId, PaymentStatus.Unknown, time.GetUtcNow());
            await ScheduleRetryAsync(message, token, ex.Message);
        }
    }

    /// <summary>
    /// The refund counterpart of <see cref="SubmitAsync"/>, with the same rules: an outright refusal fails the
    /// refund only on a first, unambiguous attempt; no definite answer is Unknown and a retry with the same key.
    /// </summary>
    private async Task SubmitRefundAsync(OutboxMessage message, Guid token)
    {
        var refundId = message.RefundId ?? throw new InvalidOperationException($"Message {message.Id} has no refund.");
        var refund = await db
            .Refunds.Where(r => r.Id == refundId)
            .Select(r => new
            {
                r.Status,
                r.Amount,
                ProviderPaymentId = db
                    .Payments.Where(p => p.Id == r.PaymentId)
                    .Select(p => p.ProviderPaymentId)
                    .Single(),
            })
            .SingleOrDefaultAsync(CancellationToken.None);

        if (refund?.Status is not (RefundStatus.Requested or RefundStatus.Unknown))
        {
            await MarkProcessedAsync(message.Id, token, error: null); // accepted, final, or gone
            return;
        }

        if (refund.ProviderPaymentId is null)
        {
            // A succeeded payment the provider never told us its id for: nothing to refund at the provider.
            await refundCompletion.CompleteAsync(
                refundId,
                false,
                null,
                "provider_payment_unknown",
                CancellationToken.None
            );
            await MarkProcessedAsync(message.Id, token, error: null);
            return;
        }

        try
        {
            switch (
                await provider.RefundAsync(refundId, refund.ProviderPaymentId, refund.Amount, CancellationToken.None)
            )
            {
                case ProviderSubmission.Accepted accepted:
                    await RefundStatusChanges.MoveAsync(
                        db,
                        refundId,
                        RefundStatus.Processing,
                        time.GetUtcNow(),
                        accepted.ProviderPaymentId
                    );
                    await MarkProcessedAsync(message.Id, token, error: null);
                    break;

                case ProviderSubmission.Rejected rejected
                    when message.Attempts == 0 && refund.Status == RefundStatus.Requested:
                    await refundCompletion.CompleteAsync(
                        refundId,
                        false,
                        null,
                        rejected.Reason,
                        CancellationToken.None
                    );
                    await MarkProcessedAsync(message.Id, token, error: null);
                    break;

                case ProviderSubmission.Rejected rejected:
                    await RefundStatusChanges.MoveAsync(db, refundId, RefundStatus.Unknown, time.GetUtcNow());
                    await ScheduleRetryAsync(
                        message,
                        token,
                        $"refused ({rejected.Reason}) after an earlier ambiguous attempt"
                    );
                    break;
            }
        }
        catch (ProviderUnavailableException ex)
        {
            LogProviderUnavailable(logger, ex, message.PaymentId, message.Attempts + 1);
            await RefundStatusChanges.MoveAsync(db, refundId, RefundStatus.Unknown, time.GetUtcNow());
            await ScheduleRetryAsync(message, token, ex.Message);
        }
    }

    private IQueryable<OutboxMessage> Owned(long messageId, Guid token) =>
        db.OutboxMessages.Where(m => m.Id == messageId && m.ClaimToken == token && m.ProcessedAt == null);

    private Task<int> MarkProcessedAsync(long messageId, Guid token, string? error) =>
        Owned(messageId, token)
            .ExecuteUpdateAsync(s =>
                s.SetProperty(m => m.ProcessedAt, time.GetUtcNow())
                    .SetProperty(m => m.LockedUntil, (DateTimeOffset?)null)
                    .SetProperty(m => m.ClaimToken, (Guid?)null)
                    .SetProperty(m => m.LastError, error)
            );

    private async Task ScheduleRetryAsync(OutboxMessage message, Guid token, string error)
    {
        // message.Attempts is the value at claim time; while we hold the token nobody else can change it.
        var attempts = message.Attempts + 1;
        var trimmed = error.Length > OutboxMessage.MaxErrorLength ? error[..OutboxMessage.MaxErrorLength] : error;
        if (attempts >= options.Value.MaxAttempts)
        {
            // Given up: the payment stays Unknown and reconciliation finds out what happened.
            LogGaveUp(logger, message.PaymentId, attempts);
            var reason = "gave up: " + trimmed;
            await Owned(message.Id, token)
                .ExecuteUpdateAsync(s =>
                    s.SetProperty(m => m.Attempts, attempts)
                        .SetProperty(m => m.ProcessedAt, time.GetUtcNow())
                        .SetProperty(m => m.LockedUntil, (DateTimeOffset?)null)
                        .SetProperty(m => m.ClaimToken, (Guid?)null)
                        .SetProperty(
                            m => m.LastError,
                            reason.Length > OutboxMessage.MaxErrorLength
                                ? reason[..OutboxMessage.MaxErrorLength]
                                : reason
                        )
                );
            return;
        }

        var delay = TimeSpan.FromTicks(
            Math.Min(
                options.Value.RetryDelay.Ticks * (long)Math.Pow(2, attempts - 1),
                options.Value.MaxRetryDelay.Ticks
            )
        );
        await Owned(message.Id, token)
            .ExecuteUpdateAsync(s =>
                s.SetProperty(m => m.Attempts, attempts)
                    .SetProperty(m => m.NextAttemptAt, time.GetUtcNow() + delay)
                    .SetProperty(m => m.LockedUntil, (DateTimeOffset?)null)
                    .SetProperty(m => m.ClaimToken, (Guid?)null)
                    .SetProperty(m => m.LastError, trimmed)
            );
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Provider gave no definite answer for payment {PaymentId} (attempt {Attempt}); Unknown, will retry"
    )]
    private static partial void LogProviderUnavailable(
        ILogger logger,
        Exception exception,
        Guid paymentId,
        int attempt
    );

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Submitting payment {PaymentId} failed unexpectedly; counted as an attempt"
    )]
    private static partial void LogUnexpected(ILogger logger, Exception exception, Guid paymentId);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Gave up submitting payment {PaymentId} after {Attempts} attempts; left Unknown for reconciliation"
    )]
    private static partial void LogGaveUp(ILogger logger, Guid paymentId, int attempts);
}

/// <summary>Conditional status changes that respect the allowed transitions (spec §4).</summary>
public static class PaymentStatusChanges
{
    /// <summary>
    /// Moves the payment to <paramref name="to"/> only from a status that allows it; one statement, so a
    /// concurrent change (a webhook) is never overwritten by a stale decision. Returns rows changed (0 or 1).
    /// </summary>
    public static Task<int> MoveAsync(
        IApplicationDbContext db,
        Guid paymentId,
        PaymentStatus to,
        DateTimeOffset now,
        string? providerPaymentId = null
    )
    {
        ArgumentNullException.ThrowIfNull(db);
        var sources = to.AllowedSources();
        return db
            .Payments.Where(p => p.Id == paymentId && sources.Contains(p.Status))
            .ExecuteUpdateAsync(s =>
                s.SetProperty(p => p.Status, to)
                    .SetProperty(p => p.ProviderPaymentId, p => providerPaymentId ?? p.ProviderPaymentId)
                    .SetProperty(p => p.UpdatedAt, now)
            );
    }

    public static string Describe(PaymentStatus from, PaymentStatus to) =>
        string.Create(CultureInfo.InvariantCulture, $"{from} → {to}");
}
