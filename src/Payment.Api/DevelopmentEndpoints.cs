using Microsoft.EntityFrameworkCore;
using Payment.Api.Identity;
using Payment.Application.Abstractions;
using Payment.Application.Persistence;
using Payment.Domain;
using Payment.Domain.Obligations;

namespace Payment.Api;

/// <summary>
/// Development only (mapped when the environment is Development): setup for the E2E tests, which share one
/// database across runs. Obligations have no CRUD (spec §5), but a test that gives an obligation a schedule
/// needs a fresh obligation every run, because an obligation has at most one schedule.
/// </summary>
internal static class DevelopmentEndpoints
{
    public sealed record CreateObligationRequest(decimal Principal);

    public sealed record CreatedObligation(int Id, string Reference);

    public static void MapDevelopmentApi(this IEndpointRouteBuilder app)
    {
        app.MapPost(
                "/api/dev/obligations",
                async (
                    CreateObligationRequest request,
                    ICurrentIdentity identity,
                    PaymentsDbContext db,
                    TimeProvider time,
                    CancellationToken ct
                ) =>
                {
                    var customerId = await db
                        .Customers.Where(c => c.PartnerId == identity.PartnerId)
                        .OrderBy(c => c.Id)
                        .Select(c => c.Id)
                        .FirstAsync(ct);
                    var obligation = new Obligation(
                        0,
                        identity.PartnerId,
                        customerId,
                        "E2E-" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant(),
                        Money.FromDecimal(request.Principal),
                        time.GetUtcNow()
                    );
                    db.Obligations.Add(obligation);
                    await db.SaveChangesAsync(ct);
                    return TypedResults.Ok(new CreatedObligation(obligation.Id, obligation.Reference));
                }
            )
            .AddEndpointFilter<PartnerIdentityFilter>()
            .WithTags("Development");
    }
}
