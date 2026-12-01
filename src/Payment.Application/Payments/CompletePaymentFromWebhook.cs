using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Payment.Application.Abstractions;
using Payment.Application.Common;
using Payment.Application.Messaging;
using Payment.Application.Refunds;
using Payment.Domain.Payments;

namespace Payment.Application.Payments;

/// <summary>A provider event (docs/api-contracts/mock-provider.md).</summary>
/// <param name="EventId">Stable across redeliveries: the same event always has the same id.</param>
/// <param name="Type">
/// <c>payment.processing</c>, <c>payment.succeeded</c>, <c>payment.declined</c> or <c>refund.succeeded</c>.
/// </param>
/// <param name="MerchantReference">Our id as we sent it to the provider: the payment's, or the refund's.</param>
/// <param name="ProviderRefundId">The provider's refund id, for refund events.</param>
public sealed record ProviderWebhook(
    string? EventId,
    string? Type,
    DateTimeOffset OccurredAt,
    string? ProviderPaymentId,
    Guid MerchantReference,
    string? DeclineReason,
    string? ProviderRefundId = null
);

public enum ProviderEventResult
{
    Applied,

    /// <summary>Already consumed (same event id): nothing done.</summary>
    Duplicate,

    /// <summary>Consumed, but the transition was not allowed (out of order, or a second outcome).</summary>
    Ignored,
}

/// <summary>
/// POST /api/webhooks/provider. Inbox + state machine: each event id is consumed exactly once (unique key),
/// and an event is applied only if its transition is allowed, so duplicates and out-of-order events change
/// nothing. Recording the event and applying it are one transaction.
/// </summary>
public sealed partial class CompletePaymentFromWebhookHandler(
    IApplicationDbContext db,
    IDatabaseErrors databaseErrors,
    PaymentCompletion completion,
    RefundCompletion refundCompletion,
    TimeProvider time,
    ILogger<CompletePaymentFromWebhookHandler> logger
)
{
    public const string Processing = "payment.processing";
    public const string Succeeded = "payment.succeeded";
    public const string Declined = "payment.declined";
    public const string RefundSucceeded = "refund.succeeded";

    public async Task<ProviderEventResult> HandleAsync(ProviderWebhook webhook, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(webhook);
        Validate(webhook);

        // The payment the event is about: our payment id, or for a refund event the refunded payment.
        var paymentId =
            webhook.Type == RefundSucceeded
                ? await db
                    .Refunds.Where(r => r.Id == webhook.MerchantReference)
                    .Select(r => (Guid?)r.PaymentId)
                    .SingleOrDefaultAsync(cancellationToken)
                : await db
                    .Payments.Where(p => p.Id == webhook.MerchantReference)
                    .Select(p => (Guid?)p.Id)
                    .SingleOrDefaultAsync(cancellationToken);
        if (paymentId is null)
        {
            // Not stored in the inbox: the provider retries, and the event applies once the payment exists.
            throw new NotFoundException($"Payment or refund {webhook.MerchantReference} was not found.");
        }

        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // 1. Consume the event id. A duplicate delivery hits the unique key (after waiting for the first one's
        //    transaction), and does nothing.
        db.InboxMessages.Add(
            new InboxMessage(webhook.EventId!, webhook.Type!, paymentId.Value, webhook.OccurredAt, time.GetUtcNow())
        );
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (databaseErrors.IsUniqueKeyViolation(ex))
        {
            await transaction.RollbackAsync(cancellationToken);
            LogDuplicate(logger, webhook.EventId!);
            return ProviderEventResult.Duplicate;
        }

        // 2. Apply it, if the state machine allows (in the same transaction).
        var outcome = webhook.Type switch
        {
            Processing => await ApplyProcessingAsync(webhook, cancellationToken),
            RefundSucceeded => await refundCompletion.CompleteAsync(
                webhook.MerchantReference,
                true,
                webhook.ProviderRefundId,
                null,
                cancellationToken
            )
                ? Applied
                : "ignored: refund already final",
            _ => await completion.CompleteAsync(
                webhook.MerchantReference,
                webhook.Type == Succeeded,
                webhook.ProviderPaymentId,
                webhook.DeclineReason,
                cancellationToken
            )
                ? Applied
                : "ignored: payment already final",
        };

        await db
            .InboxMessages.Where(m => m.EventId == webhook.EventId)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Outcome, outcome), cancellationToken);
        await transaction.CommitAsync(CancellationToken.None);

        if (outcome != Applied)
        {
            LogIgnored(logger, webhook.EventId!, outcome);
            return ProviderEventResult.Ignored;
        }

        return ProviderEventResult.Applied;
    }

    private const string Applied = "applied";

    private async Task<string> ApplyProcessingAsync(ProviderWebhook webhook, CancellationToken cancellationToken)
    {
        var changed = await PaymentStatusChanges.MoveAsync(
            db,
            webhook.MerchantReference,
            PaymentStatus.Processing,
            time.GetUtcNow(),
            webhook.ProviderPaymentId
        );
        if (changed == 1)
        {
            return Applied;
        }

        var current = await db
            .Payments.Where(p => p.Id == webhook.MerchantReference)
            .Select(p => p.Status)
            .SingleAsync(cancellationToken);
        return current == PaymentStatus.Processing
            ? "ignored: already Processing"
            : "ignored: " + PaymentStatusChanges.Describe(current, PaymentStatus.Processing);
    }

    private static void Validate(ProviderWebhook webhook)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(webhook.EventId) || webhook.EventId.Length > InboxMessage.MaxEventIdLength)
        {
            errors["eventId"] = [$"Required, at most {InboxMessage.MaxEventIdLength} characters."];
        }

        if (webhook.Type is not (Processing or Succeeded or Declined or RefundSucceeded))
        {
            errors["type"] = [$"Expected '{Processing}', '{Succeeded}', '{Declined}' or '{RefundSucceeded}'."];
        }

        if (errors.Count > 0)
        {
            throw new RequestValidationException(errors);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Duplicate provider event {EventId}: already consumed")]
    private static partial void LogDuplicate(ILogger logger, string eventId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Provider event {EventId} not applied: {Outcome}")]
    private static partial void LogIgnored(ILogger logger, string eventId, string outcome);
}
