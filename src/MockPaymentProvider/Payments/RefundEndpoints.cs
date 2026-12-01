using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using MockPaymentProvider.Simulation;

namespace MockPaymentProvider.Payments;

public sealed record RefundRequest(string? MerchantReference, decimal Amount, string? Currency);

public sealed record ProviderRefundResponse(
    string Id,
    string PaymentId,
    string MerchantReference,
    decimal Amount,
    string Currency,
    ProviderRefundStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt
)
{
    public static ProviderRefundResponse From(ProviderRefund r) =>
        new(
            r.Id.ToString(),
            r.PaymentId.ToString(),
            r.MerchantReference,
            r.Amount,
            r.Currency,
            r.Status,
            r.CreatedAt,
            r.CompletedAt
        );
}

/// <summary>Refunds (docs/api-contracts/mock-provider.md): full refunds of succeeded payments, idempotent.</summary>
internal static class RefundEndpoints
{
    public static void MapProviderRefunds(this IEndpointRouteBuilder app)
    {
        // Accepts the refund and answers immediately; the result arrives later by webhook.
        app.MapPost("/payments/{paymentId:guid}/refund", RefundAsync).WithTags("Refunds");

        // Lookup by the merchant's own refund id (reconciliation of refunds).
        app.MapGet("/refunds", async (string? merchantReference, ProviderDbContext db, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(merchantReference))
                {
                    return Results.ValidationProblem(
                        new Dictionary<string, string[]> { ["merchantReference"] = ["Required."] }
                    );
                }

                var found = await db
                    .Refunds.AsNoTracking()
                    .Where(r => r.MerchantReference == merchantReference)
                    .OrderBy(r => r.CreatedAt)
                    .ToListAsync(ct);
                return Results.Ok(found.Select(ProviderRefundResponse.From));
            })
            .WithTags("Refunds");
    }

    private static async Task<IResult> RefundAsync(
        Guid paymentId,
        RefundRequest request,
        HttpContext http,
        ProviderDbContext db,
        PendingRefunds queue,
        SimulationState simulation,
        TimeProvider time,
        CancellationToken ct
    )
    {
        // The same failure simulations as payment submissions: a refund is just as much a POST that moves money.
        var plan = simulation.NextRequest();
        if (plan.LatencyMs > 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(plan.LatencyMs), time, ct);
        }

        if (plan.FailWithStatus is { } status)
        {
            if (plan.RetryAfterSeconds is { } retryAfter)
            {
                http.Response.Headers.RetryAfter = retryAfter.ToString(
                    System.Globalization.CultureInfo.InvariantCulture
                );
            }

            return Results.Problem(statusCode: status, title: "Simulated failure");
        }

        var errors = Validate(request);
        var key = http.Request.Headers[PaymentEndpoints.IdempotencyKeyHeader].ToString();
        if (key.Length > ProviderPayment.MaxIdempotencyKeyLength)
        {
            errors[PaymentEndpoints.IdempotencyKeyHeader] =
            [
                $"At most {ProviderPayment.MaxIdempotencyKeyLength} characters.",
            ];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var idempotencyKey = key.Length == 0 ? null : key;
        if (idempotencyKey is not null && await FindByKeyAsync(db, idempotencyKey, ct) is { } earlier)
        {
            return Replay(earlier, paymentId, request, http, simulation);
        }

        var payment = await db.Payments.AsNoTracking().SingleOrDefaultAsync(p => p.Id == paymentId, ct);
        if (payment is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Payment not found");
        }

        // Definite refusals (400): nothing was or will be refunded for this request.
        if (payment.Status != ProviderPaymentStatus.Succeeded)
        {
            return Refused(
                "payment_not_refundable",
                $"Payment is {payment.Status}; only a succeeded payment can be refunded."
            );
        }

        if (request.Amount != payment.Amount || request.Currency != payment.Currency)
        {
            return Refused("partial_refund_not_supported", "Only a full refund of the payment amount is supported.");
        }

        if (await db.Refunds.AsNoTracking().SingleOrDefaultAsync(r => r.PaymentId == paymentId, ct) is { } existing)
        {
            // An identical request committed between our key lookup above and now: it is ours, replay it.
            if (idempotencyKey is not null && existing.IdempotencyKey == idempotencyKey)
            {
                return Replay(existing, paymentId, request, http, simulation);
            }

            // Another key already refunded it. Not a definite "no" for this request's money: 409, like a key
            // conflict, so a merchant that lost track of its own earlier attempt looks the refund up instead.
            return AlreadyRefunded();
        }

        var timeout = simulation.NextTimeout();
        if (timeout?.Mode == TimeoutMode.BeforeProcessing)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(timeout.HangMs), time, ct);
            return Results.StatusCode(StatusCodes.Status504GatewayTimeout);
        }

        var now = time.GetUtcNow();
        var refund = new ProviderRefund(
            Guid.CreateVersion7(now),
            paymentId,
            request.MerchantReference!,
            request.Amount,
            request.Currency!,
            idempotencyKey,
            now
        );
        db.Refunds.Add(refund);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            // Lost a race: an identical request (same key) replays, any other refund of this payment is 409.
            db.ChangeTracker.Clear();
            return idempotencyKey is not null && await FindByKeyAsync(db, idempotencyKey, ct) is { } winner
                ? Replay(winner, paymentId, request, http, simulation)
                : AlreadyRefunded();
        }

        // Not cancellable: the refund is committed, so it must be processed even if the client left.
        queue.Enqueue(refund.Id);

        if (timeout?.Mode == TimeoutMode.AfterCharge)
        {
            // The refund is on its way; the merchant never hears about it from this response.
            await Task.Delay(TimeSpan.FromMilliseconds(timeout.HangMs), time, ct);
            return Results.StatusCode(StatusCodes.Status504GatewayTimeout);
        }

        return Results.Accepted(
            $"/refunds?merchantReference={refund.MerchantReference}",
            ProviderRefundResponse.From(refund)
        );
    }

    private static Task<ProviderRefund?> FindByKeyAsync(ProviderDbContext db, string key, CancellationToken ct) =>
        db.Refunds.AsNoTracking().SingleOrDefaultAsync(r => r.IdempotencyKey == key, ct);

    private static IResult Replay(
        ProviderRefund earlier,
        Guid paymentId,
        RefundRequest request,
        HttpContext http,
        SimulationState simulation
    )
    {
        if (
            earlier.PaymentId != paymentId
            || earlier.MerchantReference != request.MerchantReference
            || earlier.Amount != request.Amount
            || earlier.Currency != request.Currency
        )
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Idempotency key reused",
                detail: "This Idempotency-Key was already used for a different refund."
            );
        }

        simulation.CountReplay();
        http.Response.Headers[PaymentEndpoints.ReplayedHeader] = "true";
        return Results.Accepted(
            $"/refunds?merchantReference={earlier.MerchantReference}",
            ProviderRefundResponse.From(earlier)
        );
    }

    private static IResult Refused(string code, string detail) =>
        Results.Problem(
            statusCode: StatusCodes.Status400BadRequest,
            title: "Refund refused",
            detail: detail,
            extensions: new Dictionary<string, object?> { ["code"] = code }
        );

    private static IResult AlreadyRefunded() =>
        Results.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "Already refunded",
            detail: "This payment already has a refund.",
            extensions: new Dictionary<string, object?> { ["code"] = "already_refunded" }
        );

    private static Dictionary<string, string[]> Validate(RefundRequest request)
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
