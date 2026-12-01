using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using MockPaymentProvider.Simulation;

namespace MockPaymentProvider.Payments;

/// <param name="MandateId">A direct debit under this mandate (phase 6c): refused if the mandate is revoked.</param>
/// <param name="Route"><c>standard</c> (default) or <c>faster</c>: decided without the processing delay.</param>
public sealed record SubmitPaymentRequest(
    string? MerchantReference,
    decimal Amount,
    string? Currency,
    string? MandateId = null,
    string? Route = null
);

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
    public const string IdempotencyKeyHeader = "Idempotency-Key";
    public const string ReplayedHeader = "Idempotent-Replayed";

    public static void MapProviderPayments(this IEndpointRouteBuilder app)
    {
        var payments = app.MapGroup("/payments").WithTags("Payments");

        // Accepts the payment and answers immediately; the result arrives later by webhook.
        // docs/api-contracts/mock-provider.md
        payments.MapPost("/", SubmitAsync);

        payments.MapGet("/{id:guid}", async (Guid id, ProviderDbContext db, CancellationToken ct) =>
            await db.Payments.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct) is { } payment
                ? Results.Ok(ProviderPaymentResponse.From(payment))
                : Results.NotFound()
        );

        // Lookup by the merchant's own id: how a merchant finds out what happened to a request whose
        // response it never received (reconciliation).
        payments.MapGet("/", async (string? merchantReference, ProviderDbContext db, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(merchantReference))
            {
                return Results.ValidationProblem(
                    new Dictionary<string, string[]> { ["merchantReference"] = ["Required."] }
                );
            }

            var found = await db
                .Payments.AsNoTracking()
                .Where(p => p.MerchantReference == merchantReference)
                .OrderBy(p => p.CreatedAt)
                .ToListAsync(ct);
            return Results.Ok(found.Select(ProviderPaymentResponse.From));
        });
    }

    private static async Task<IResult> SubmitAsync(
        SubmitPaymentRequest request,
        HttpContext http,
        ProviderDbContext db,
        PendingPayments queue,
        SimulationState simulation,
        TimeProvider time,
        CancellationToken ct
    )
    {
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
        var key = http.Request.Headers[IdempotencyKeyHeader].ToString();
        if (key.Length > ProviderPayment.MaxIdempotencyKeyLength)
        {
            errors[IdempotencyKeyHeader] = [$"At most {ProviderPayment.MaxIdempotencyKeyLength} characters."];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var idempotencyKey = key.Length == 0 ? null : key;
        if (idempotencyKey is not null && await FindByKeyAsync(db, idempotencyKey, ct) is { } earlier)
        {
            return Replay(earlier, request, http, simulation);
        }

        // A debit under a mandate the customer revoked is refused outright: nothing is taken (ADR 0016).
        Guid? mandateId = null;
        if (request.MandateId is { } mandateText)
        {
            var mandate = Guid.TryParse(mandateText, out var parsed)
                ? await db.Mandates.AsNoTracking().SingleOrDefaultAsync(m => m.Id == parsed, ct)
                : null;
            if (mandate is null || mandate.Status != Mandates.ProviderMandateStatus.Active)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Debit refused",
                    detail: "The mandate does not exist or was revoked.",
                    extensions: new Dictionary<string, object?>
                    {
                        ["code"] = mandate is null ? "mandate_not_found" : "mandate_revoked",
                    }
                );
            }

            mandateId = mandate.Id;
        }

        // Only a request that is really processed can hang; a replay answers at once.
        var timeout = simulation.NextTimeout();
        if (timeout?.Mode == TimeoutMode.BeforeProcessing)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(timeout.HangMs), time, ct);
            return Results.StatusCode(StatusCodes.Status504GatewayTimeout);
        }

        var now = time.GetUtcNow();
        var payment = new ProviderPayment(
            Guid.CreateVersion7(now),
            request.MerchantReference!,
            request.Amount,
            request.Currency!,
            idempotencyKey,
            now,
            mandateId,
            request.Route == ProviderPayment.FasterRoute
        );
        db.Payments.Add(payment);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
            when (idempotencyKey is not null && ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            // An identical request won the key at the same moment: answer with its payment.
            db.ChangeTracker.Clear();
            var winner = await FindByKeyAsync(db, idempotencyKey, ct);
            return Replay(winner!, request, http, simulation);
        }

        // Not cancellable: the payment is committed, so it must be processed even if the client left.
        queue.Enqueue(payment.Id);

        if (timeout?.Mode == TimeoutMode.AfterCharge)
        {
            // The money has moved; the merchant never hears about it from this response.
            await Task.Delay(TimeSpan.FromMilliseconds(timeout.HangMs), time, ct);
            return Results.StatusCode(StatusCodes.Status504GatewayTimeout);
        }

        return Results.Accepted($"/payments/{payment.Id}", ProviderPaymentResponse.From(payment));
    }

    private static Task<ProviderPayment?> FindByKeyAsync(ProviderDbContext db, string key, CancellationToken ct) =>
        db.Payments.AsNoTracking().SingleOrDefaultAsync(p => p.IdempotencyKey == key, ct);

    private static IResult Replay(
        ProviderPayment earlier,
        SubmitPaymentRequest request,
        HttpContext http,
        SimulationState simulation
    )
    {
        if (
            earlier.MerchantReference != request.MerchantReference
            || earlier.Amount != request.Amount
            || earlier.Currency != request.Currency
            || earlier.MandateId?.ToString() != request.MandateId
            || earlier.Faster != (request.Route == ProviderPayment.FasterRoute)
        )
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Idempotency key reused",
                detail: "This Idempotency-Key was already used for a different payment."
            );
        }

        simulation.CountReplay();
        http.Response.Headers[ReplayedHeader] = "true";
        return Results.Accepted($"/payments/{earlier.Id}", ProviderPaymentResponse.From(earlier));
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

        if (request.Route is not (null or "standard" or ProviderPayment.FasterRoute))
        {
            errors["route"] = ["standard or faster."];
        }

        return errors;
    }
}
