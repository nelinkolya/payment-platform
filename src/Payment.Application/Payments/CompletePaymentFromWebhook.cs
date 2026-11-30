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
/// POST /api/webhooks/provider. Duplicate or late webhooks for a final payment are ignored (204).
/// </summary>
/// <remarks>
/// Concurrency-safe through <see cref="PaymentCompletion"/>. Still phase 1 otherwise: no inbox, no
/// signature, no ordering guarantees (phase 4).
/// </remarks>
public sealed partial class CompletePaymentFromWebhookHandler(
    PaymentCompletion completion,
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

        var changed = await completion.CompleteAsync(
            webhook.MerchantReference,
            succeeded,
            webhook.ProviderPaymentId,
            webhook.DeclineReason,
            cancellationToken
        );

        if (!changed)
        {
            LogIgnored(logger, webhook.MerchantReference);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Ignored webhook for payment {PaymentId}: already final")]
    private static partial void LogIgnored(ILogger logger, Guid paymentId);
}
