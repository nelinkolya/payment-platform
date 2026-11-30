using Microsoft.EntityFrameworkCore;

namespace MockPaymentProvider.Payments;

public sealed record SubmitPaymentRequest(string? MerchantReference, decimal Amount, string? Currency);

public sealed record ProviderPaymentResponse(
    string Id,
    string MerchantReference,
    decimal Amount,
    string Currency,
    ProviderPaymentStatus Status,
    string? DeclineReason,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt
)
{
    public static ProviderPaymentResponse From(ProviderPayment p) =>
        new(
            p.Id.ToString(),
            p.MerchantReference,
            p.Amount,
            p.Currency,
            p.Status,
            p.DeclineReason,
            p.CreatedAt,
            p.CompletedAt
        );
}

internal static class PaymentEndpoints
{
    public static void MapProviderPayments(this IEndpointRouteBuilder app)
    {
        var payments = app.MapGroup("/payments").WithTags("Payments");

        // Accepts the payment and answers immediately; the result arrives later by webhook.
        // Phase 1: no idempotency key, so a repeated request creates a second payment (phase 4).
        payments.MapPost(
            "/",
            async (
                SubmitPaymentRequest request,
                ProviderDbContext db,
                PendingPayments queue,
                TimeProvider time,
                CancellationToken ct
            ) =>
            {
                var errors = Validate(request);
                if (errors.Count > 0)
                {
                    return Results.ValidationProblem(errors);
                }

                var now = time.GetUtcNow();
                var payment = new ProviderPayment(
                    Guid.CreateVersion7(now),
                    request.MerchantReference!,
                    request.Amount,
                    request.Currency!,
                    now
                );
                db.Payments.Add(payment);
                await db.SaveChangesAsync(ct);
                // Not cancellable: the payment is committed, so it must be processed even if the client left.
                queue.Enqueue(payment.Id);

                return Results.Accepted($"/payments/{payment.Id}", ProviderPaymentResponse.From(payment));
            }
        );

        payments.MapGet("/{id:guid}", async (Guid id, ProviderDbContext db, CancellationToken ct) =>
            await db.Payments.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct) is { } payment
                ? Results.Ok(ProviderPaymentResponse.From(payment))
                : Results.NotFound()
        );
    }

    private static Dictionary<string, string[]> Validate(SubmitPaymentRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(request.MerchantReference) || request.MerchantReference.Length > 100)
        {
            errors["merchantReference"] = ["Required, at most 100 characters."];
        }

        if (request.Amount <= 0 || request.Amount.Scale > 2)
        {
            errors["amount"] = ["Must be positive with at most 2 decimal places."];
        }

        if (request.Currency is not "USD")
        {
            errors["currency"] = ["Only USD is supported."];
        }

        return errors;
    }
}
