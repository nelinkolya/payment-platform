using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Payment.Application.Common;
using Payment.Domain;

namespace Payment.Application.Idempotency;

public sealed class IdempotencyOptions
{
    public const string SectionName = "Idempotency";

    /// <summary>How long a key is remembered (contract: 24 hours).</summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromHours(24);
}

/// <summary>Key validation and request fingerprints (docs/api-contracts/idempotency.md).</summary>
public static class IdempotencyKeys
{
    public const string HeaderName = "Idempotency-Key";
    public const string ReplayedHeaderName = "Idempotent-Replayed";
    public const string CreatePaymentOperation = "create-payment";
    public const string RefundPaymentOperation = "refund-payment";
    public const string CreateScheduleOperation = "create-schedule";
    public const string CreateMandateOperation = "create-mandate";

    /// <summary>Returns the key, or throws a 400 with the contract's error code.</summary>
    public static string Validate(string? key)
    {
        if (string.IsNullOrEmpty(key))
        {
            throw new RequestRejectedException(
                "idempotency_key_required",
                $"The {HeaderName} header is required: send a new UUID per payment and reuse it for retries."
            );
        }

        if (key.Length > IdempotencyRecord.MaxKeyLength || !key.All(IsAllowed))
        {
            throw new RequestRejectedException(
                "idempotency_key_invalid",
                $"The {HeaderName} must be 1-{IdempotencyRecord.MaxKeyLength} characters of A-Z a-z 0-9 - _ . :"
            );
        }

        return key;
    }

    /// <summary>
    /// SHA-256 of the canonical create-payment request. The amount is normalized to two decimals, so
    /// 300, 300.0 and 300.00 are the same request.
    /// </summary>
    public static byte[] CreatePaymentFingerprint(
        int obligationId,
        Money amount,
        string currency,
        bool faster = false
    ) =>
        SHA256.HashData(
            Encoding.UTF8.GetBytes(
                string.Create(
                    CultureInfo.InvariantCulture,
                    // "|faster" only when set, so the fingerprint of an ordinary payment is what it always was.
                    $"{obligationId}|{amount.Amount:0.00}|{currency}{(faster ? "|faster" : "")}"
                )
            )
        );

    /// <summary>SHA-256 of the refund request: its only content is the payment id.</summary>
    public static byte[] RefundPaymentFingerprint(Guid paymentId) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(paymentId.ToString("D", CultureInfo.InvariantCulture)));

    /// <summary>SHA-256 of the create-schedule request: obligation, number of instalments, first date.</summary>
    public static byte[] CreateScheduleFingerprint(int obligationId, int instalmentCount, DateOnly firstDueDate) =>
        SHA256.HashData(
            Encoding.UTF8.GetBytes(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{obligationId}|{instalmentCount}|{firstDueDate:yyyy-MM-dd}"
                )
            )
        );

    /// <summary>SHA-256 of the create-mandate request: obligation and account digits.</summary>
    public static byte[] CreateMandateFingerprint(int obligationId, string accountLast4) =>
        SHA256.HashData(
            Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{obligationId}|{accountLast4}"))
        );

    private static bool IsAllowed(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':';
}
