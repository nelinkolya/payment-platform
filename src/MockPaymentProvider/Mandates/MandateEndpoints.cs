using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using MockPaymentProvider.Payments;
using MockPaymentProvider.Simulation;

namespace MockPaymentProvider.Mandates;

public sealed record MandateRequest(string? MerchantReference, string? AccountLast4);

public sealed record ProviderMandateResponse(
    string Id,
    string MerchantReference,
    string AccountLast4,
    ProviderMandateStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? RevokedAt
)
{
    public static ProviderMandateResponse From(ProviderMandate m) =>
        new(m.Id.ToString(), m.MerchantReference, m.AccountLast4, m.Status, m.CreatedAt, m.RevokedAt);
}

/// <summary>Direct-debit mandates (docs/api-contracts/mock-provider.md): register, look up, revoke.</summary>
internal static class MandateEndpoints
{
    public static void MapProviderMandates(this IEndpointRouteBuilder app)
    {
        var mandates = app.MapGroup("/mandates").WithTags("Mandates");
        mandates.MapPost("/", RegisterAsync);

        mandates.MapGet("/{id:guid}", async (Guid id, ProviderDbContext db, CancellationToken ct) =>
            await db.Mandates.AsNoTracking().SingleOrDefaultAsync(m => m.Id == id, ct) is { } mandate
                ? Results.Ok(ProviderMandateResponse.From(mandate))
                : Results.NotFound()
        );

        // Lookup by the merchant's own mandate id: what happened to a registration whose answer was lost.
        mandates.MapGet("/", async (string? merchantReference, ProviderDbContext db, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(merchantReference))
            {
                return Results.ValidationProblem(
                    new Dictionary<string, string[]> { ["merchantReference"] = ["Required."] }
                );
            }

            var found = await db
                .Mandates.AsNoTracking()
                .Where(m => m.MerchantReference == merchantReference)
                .OrderBy(m => m.CreatedAt)
                .ToListAsync(ct);
            return Results.Ok(found.Select(ProviderMandateResponse.From));
        });

        // Idempotent by nature: revoking twice answers 200 both times. No body, no key needed.
        mandates.MapPost(
            "/{id:guid}/revoke",
            async (
                Guid id,
                ProviderDbContext db,
                SimulationState simulation,
                TimeProvider time,
                HttpContext http,
                CancellationToken ct
            ) =>
            {
                if (await SimulatedFailureAsync(simulation, time, http, ct) is { } failure)
                {
                    return failure;
                }

                // Conditional, so concurrent revocations agree on one RevokedAt.
                var now = time.GetUtcNow();
                await db
                    .Mandates.Where(m => m.Id == id && m.Status == ProviderMandateStatus.Active)
                    .ExecuteUpdateAsync(
                        u =>
                            u.SetProperty(m => m.Status, ProviderMandateStatus.Revoked)
                                .SetProperty(m => m.RevokedAt, now),
                        ct
                    );
                var mandate = await db.Mandates.AsNoTracking().SingleOrDefaultAsync(m => m.Id == id, ct);
                return mandate is null ? Results.NotFound() : Results.Ok(ProviderMandateResponse.From(mandate));
            }
        );
    }

    private static async Task<IResult> RegisterAsync(
        MandateRequest request,
        HttpContext http,
        ProviderDbContext db,
        SimulationState simulation,
        TimeProvider time,
        CancellationToken ct
    )
    {
        // The same failure simulations as payments: a lost answer here is just as ambiguous.
        if (await SimulatedFailureAsync(simulation, time, http, ct) is { } failure)
        {
            return failure;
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
            return Replay(earlier, request, http, simulation);
        }

        if (request.AccountLast4 == ProviderMandate.RejectedAccountLast4)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Mandate refused",
                detail: "The bank refused a direct-debit mandate for this account.",
                extensions: new Dictionary<string, object?> { ["code"] = "account_rejected" }
            );
        }

        var timeout = simulation.NextTimeout();
        if (timeout?.Mode == TimeoutMode.BeforeProcessing)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(timeout.HangMs), time, ct);
            return Results.StatusCode(StatusCodes.Status504GatewayTimeout);
        }

        var now = time.GetUtcNow();
        var mandate = new ProviderMandate(
            Guid.CreateVersion7(now),
            request.MerchantReference!,
            request.AccountLast4!,
            idempotencyKey,
            now
        );
        db.Mandates.Add(mandate);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            // An identical request won the key meanwhile: replay it.
            db.ChangeTracker.Clear();
            var winner = await FindByKeyAsync(db, idempotencyKey!, ct);
            return winner is null
                ? Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Idempotency key in use")
                : Replay(winner, request, http, simulation);
        }

        if (timeout?.Mode == TimeoutMode.AfterCharge)
        {
            // Registered, but the merchant never hears about it from this response.
            await Task.Delay(TimeSpan.FromMilliseconds(timeout.HangMs), time, ct);
            return Results.StatusCode(StatusCodes.Status504GatewayTimeout);
        }

        return Results.Created($"/mandates/{mandate.Id}", ProviderMandateResponse.From(mandate));
    }

    private static async Task<IResult?> SimulatedFailureAsync(
        SimulationState simulation,
        TimeProvider time,
        HttpContext http,
        CancellationToken ct
    )
    {
        var plan = simulation.NextRequest();
        if (plan.LatencyMs > 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(plan.LatencyMs), time, ct);
        }

        if (plan.FailWithStatus is not { } status)
        {
            return null;
        }

        if (plan.RetryAfterSeconds is { } retryAfter)
        {
            http.Response.Headers.RetryAfter = retryAfter.ToString(CultureInfo.InvariantCulture);
        }

        return Results.Problem(statusCode: status, title: "Simulated failure");
    }

    private static Task<ProviderMandate?> FindByKeyAsync(ProviderDbContext db, string key, CancellationToken ct) =>
        db.Mandates.AsNoTracking().SingleOrDefaultAsync(m => m.IdempotencyKey == key, ct);

    private static IResult Replay(
        ProviderMandate earlier,
        MandateRequest request,
        HttpContext http,
        SimulationState simulation
    )
    {
        if (earlier.MerchantReference != request.MerchantReference || earlier.AccountLast4 != request.AccountLast4)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Idempotency key reused",
                detail: "This Idempotency-Key was already used for a different mandate."
            );
        }

        simulation.CountReplay();
        http.Response.Headers[PaymentEndpoints.ReplayedHeader] = "true";
        return Results.Created($"/mandates/{earlier.Id}", ProviderMandateResponse.From(earlier));
    }

    private static Dictionary<string, string[]> Validate(MandateRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(request.MerchantReference) || request.MerchantReference.Length > 100)
        {
            errors["merchantReference"] = ["Required, at most 100 characters."];
        }

        if (request.AccountLast4 is not { Length: 4 } last4 || !last4.All(char.IsAsciiDigit))
        {
            errors["accountLast4"] = ["Exactly 4 digits."];
        }

        return errors;
    }
}
