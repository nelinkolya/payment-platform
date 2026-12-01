using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Payment.Application.Abstractions;
using Payment.Application.Common;
using Payment.Application.Mandates;
using Payment.Application.Payments;
using Payment.Application.Persistence;
using Payment.Application.Refunds;
using Payment.Domain.Mandates;
using Payment.Domain.Payments;
using Payment.Domain.Refunds;

namespace Payment.Application.Messaging;

/// <summary>
/// Dispatches the outbox: <c>submit-payment</c> sends a payment to the provider, <c>submit-refund</c> a refund
/// (ADR 0009), <c>register-mandate</c> / <c>revoke-mandate</c> a direct-debit mandate (ADR 0015), and records
/// what came back. All share the claim, the lease, the retries and "gave up".
/// Run inline right after the creating transaction commits, and by the background worker for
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
public sealed partial class OutboxDispatcher(
    PaymentsDbContext db,
    OutboxStore outbox,
    IPaymentProviderClient provider,
    PaymentCompletion completion,
    RefundCompletion refundCompletion,
    IOptions<OutboxOptions> options,
    TimeProvider time,
    ILogger<OutboxDispatcher> logger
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
        activity?.SetTag("mandate.id", message.MandateId);
        activity?.SetTag("outbox.attempt", message.Attempts + 1);
        try
        {
            switch (message.Type)
            {
                case OutboxMessage.SubmitRefund:
                    await SubmitRefundAsync(message, token);
                    break;
                case OutboxMessage.RegisterMandate:
                    await RegisterMandateAsync(message, token);
                    break;
                case OutboxMessage.RevokeMandate:
                    await RevokeMandateAsync(message, token);
                    break;
                default:
                    await SubmitAsync(message, token, cancellationToken);
                    break;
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
            LogUnexpected(logger, ex, message.Type, message.SubjectId);
            await ScheduleRetryAsync(message, token, ex.Message);
        }
    }

    private async Task SubmitAsync(OutboxMessage message, Guid token, CancellationToken cancellationToken)
    {
        var paymentId = message.PaymentId
            ?? throw new InvalidOperationException($"Message {message.Id} has no payment.");
        var payment = await db
            .Payments.Where(p => p.Id == paymentId)
            .Select(p => new
            {
                p.Status,
                p.Amount,
                p.Faster,
                ProviderMandateId = db
                    .Mandates.Where(m => m.Id == p.MandateId)
                    .Select(m => m.ProviderMandateId)
                    .FirstOrDefault(),
            })
            .SingleOrDefaultAsync(cancellationToken);

        if (payment?.Status is not (PaymentStatus.Reserved or PaymentStatus.Unknown))
        {
            // Already accepted, already final, or gone: nothing left to submit.
            await MarkProcessedAsync(message.Id, token, error: null);
            return;
        }

        try
        {
            var routing = new PaymentRouting(payment.ProviderMandateId, payment.Faster);
            await MarkSentAsync(message.Id, token);
            switch (await provider.SubmitAsync(paymentId, payment.Amount, routing, CancellationToken.None))
            {
                case ProviderSubmission.Accepted accepted:
                    await PaymentStatusChanges.MoveAsync(
                        db,
                        paymentId,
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
                    when message.IsFirstDelivery && payment.Status == PaymentStatus.Reserved:
                    await completion.CompleteAsync(paymentId, false, null, rejected.Reason, CancellationToken.None);
                    await MarkProcessedAsync(message.Id, token, error: null);
                    break;

                case ProviderSubmission.Rejected rejected:
                    await PaymentStatusChanges.MoveAsync(db, paymentId, PaymentStatus.Unknown, time.GetUtcNow());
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
            LogProviderUnavailable(logger, ex, message.Type, paymentId, message.Attempts + 1);
            await PaymentStatusChanges.MoveAsync(db, paymentId, PaymentStatus.Unknown, time.GetUtcNow());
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
            await MarkSentAsync(message.Id, token);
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
                    when message.IsFirstDelivery && refund.Status == RefundStatus.Requested:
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
            LogProviderUnavailable(logger, ex, message.Type, message.SubjectId, message.Attempts + 1);
            await RefundStatusChanges.MoveAsync(db, refundId, RefundStatus.Unknown, time.GetUtcNow());
            await ScheduleRetryAsync(message, token, ex.Message);
        }
    }

    /// <summary>
    /// Registers a pending mandate. The provider's answer is final (no webhook): accepted → Active, an outright
    /// refusal on a first attempt → Failed. No definite answer leaves it Pending and retries with the same key,
    /// which either finds the registration that went through or makes it.
    /// </summary>
    private async Task RegisterMandateAsync(OutboxMessage message, Guid token)
    {
        var mandateId = message.MandateId
            ?? throw new InvalidOperationException($"Message {message.Id} has no mandate.");
        var mandate = await db
            .Mandates.AsNoTracking()
            .Where(m => m.Id == mandateId)
            .Select(m => new { m.Status, m.AccountLast4 })
            .SingleOrDefaultAsync(CancellationToken.None);
        if (mandate?.Status is not MandateStatus.Pending)
        {
            await MarkProcessedAsync(message.Id, token, error: null); // decided already, or gone
            return;
        }

        try
        {
            await MarkSentAsync(message.Id, token);
            switch (await provider.RegisterMandateAsync(mandateId, mandate.AccountLast4, CancellationToken.None))
            {
                case ProviderSubmission.Accepted accepted:
                    await MandateStatusChanges.ActivateAsync(
                        db,
                        mandateId,
                        accepted.ProviderPaymentId,
                        time.GetUtcNow()
                    );
                    await MarkProcessedAsync(message.Id, token, error: null);
                    break;

                case ProviderSubmission.Rejected rejected:
                    var found = await provider.LookupMandatesAsync(mandateId, CancellationToken.None);
                    if (found.Count > 0)
                    {
                        await MandateStatusChanges.ActivateAsync(db, mandateId, found[0], time.GetUtcNow());
                    }
                    else
                    {
                        await MandateStatusChanges.FailAsync(db, mandateId, rejected.Reason, time.GetUtcNow());
                    }

                    await MarkProcessedAsync(message.Id, token, error: null);
                    break;
            }
        }
        catch (ProviderUnavailableException ex)
        {
            LogProviderUnavailable(logger, ex, message.Type, mandateId, message.Attempts + 1);
            // Before giving up, ask once more whether an earlier attempt got through: a registration that did
            // should not stay Pending for good because its last answer was lost.
            if (message.Attempts + 1 >= options.Value.MaxAttempts && await FoundAtProviderAsync(mandateId) is { } found)
            {
                await MandateStatusChanges.ActivateAsync(db, mandateId, found, time.GetUtcNow());
                await MarkProcessedAsync(message.Id, token, error: null);
                return;
            }

            await ScheduleRetryAsync(message, token, ex.Message);
        }
    }

    /// <summary>The provider's mandate for ours, or null if it has none or does not answer.</summary>
    private async Task<string?> FoundAtProviderAsync(Guid mandateId)
    {
        try
        {
            var found = await provider.LookupMandatesAsync(mandateId, CancellationToken.None);
            return found.Count > 0 ? found[0] : null;
        }
        catch (ProviderUnavailableException)
        {
            return null;
        }
    }

    /// <summary>
    /// Tells the provider about a revocation that already took effect here. Done when the provider confirms it
    /// or has no such mandate; retried while it does not answer.
    /// </summary>
    private async Task RevokeMandateAsync(OutboxMessage message, Guid token)
    {
        var mandateId = message.MandateId
            ?? throw new InvalidOperationException($"Message {message.Id} has no mandate.");
        var mandate = await db
            .Mandates.AsNoTracking()
            .Where(m => m.Id == mandateId)
            .Select(m => new { m.ProviderMandateId, m.ProviderRevokedAt })
            .SingleOrDefaultAsync(CancellationToken.None);
        if (mandate is null || mandate.ProviderRevokedAt is not null || mandate.ProviderMandateId is null)
        {
            await MarkProcessedAsync(message.Id, token, error: null);
            return;
        }

        try
        {
            // Accepted (revoked) and Rejected (the provider has no such mandate) both leave nothing to debit with.
            await provider.RevokeMandateAsync(mandate.ProviderMandateId, CancellationToken.None);
            await MandateStatusChanges.ConfirmRevokedAsync(db, mandateId, time.GetUtcNow());
            await MarkProcessedAsync(message.Id, token, error: null);
        }
        catch (ProviderUnavailableException ex)
        {
            LogProviderUnavailable(logger, ex, message.Type, mandateId, message.Attempts + 1);
            await ScheduleRetryAsync(message, token, ex.Message);
        }
    }

    private IQueryable<OutboxMessage> Owned(long messageId, Guid token) =>
        db.OutboxMessages.Where(m => m.Id == messageId && m.ClaimToken == token && m.ProcessedAt == null);

    /// <summary>
    /// Recorded before every provider call: if this process dies after the provider accepted but before the answer
    /// is recorded, the next claim knows an attempt went out (<see cref="OutboxMessage.IsFirstDelivery"/>).
    /// </summary>
    private Task<int> MarkSentAsync(long messageId, Guid token) =>
        Owned(messageId, token).ExecuteUpdateAsync(s => s.SetProperty(m => m.SentAt, time.GetUtcNow()));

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
            LogGaveUp(logger, message.Type, message.SubjectId, attempts);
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
        Message = "Provider gave no definite answer to {MessageType} for {SubjectId} (attempt {Attempt}); will retry"
    )]
    private static partial void LogProviderUnavailable(
        ILogger logger,
        Exception exception,
        string messageType,
        Guid subjectId,
        int attempt
    );

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "{MessageType} for {SubjectId} failed unexpectedly; counted as an attempt"
    )]
    private static partial void LogUnexpected(ILogger logger, Exception exception, string messageType, Guid subjectId);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Gave up {MessageType} for {SubjectId} after {Attempts} attempts; a payment or refund stays Unknown for reconciliation, a mandate stays Pending"
    )]
    private static partial void LogGaveUp(ILogger logger, string messageType, Guid subjectId, int attempts);
}
