using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Payment.Application.Abstractions;
using Payment.Application.Common;

namespace Payment.Application.Payments;

/// <summary>A provider webhook: the final result of a payment.</summary>
/// <param name="MerchantReference">Our payment id, as we sent it to the provider.</param>
/// <param name="Status"><c>succeeded</c> or <c>declined</c>.</param>
public sealed record ProviderWebhook(
    string? ProviderPaymentId,
    Guid MerchantReference,
    string? Status,
    string? DeclineReason
);

/// <summary>
/// POST /api/webhooks/provider. Duplicate or late webhooks for a final payment are ignored.
/// </summary>
/// <remarks>
/// Phase 1: no inbox, no signature, no ordering guarantees — phase 4. The obligation is updated by
/// read → modify → SaveChanges, the same naive pattern as payment creation (phase 2).
/// </remarks>
public sealed partial class CompletePaymentFromWebhookHandler(
    IApplicationDbContext db,
    TimeProvider time,
    ILogger<CompletePaymentFromWebhookHandler> logger
)
{
    public const string Succeeded = "succeeded";
    public const string Declined = "declined";

    public async Task HandleAsync(ProviderWebhook webhook, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(webhook);

        var succeeded = webhook.Status switch
        {
            Succeeded => true,
            Declined => false,
            _ => throw new RequestValidationException(
                new Dictionary<string, string[]> { ["status"] = [$"Expected '{Succeeded}' or '{Declined}'."] }
            ),
        };

        var payment = await db.Payments.SingleOrDefaultAsync(p => p.Id == webhook.MerchantReference, cancellationToken)
            ?? throw new NotFoundException($"Payment {webhook.MerchantReference} was not found.");

        var obligation = await db.Obligations.SingleAsync(o => o.Id == payment.ObligationId, cancellationToken);

        var changed = payment.Complete(
            obligation,
            succeeded,
            webhook.ProviderPaymentId,
            webhook.DeclineReason,
            time.GetUtcNow()
        );

        if (!changed)
        {
            LogIgnored(logger, payment.Id, payment.Status);
            return;
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Ignored webhook for payment {PaymentId}: already {Status}")]
    private static partial void LogIgnored(ILogger logger, Guid paymentId, Domain.Payments.PaymentStatus status);
}
