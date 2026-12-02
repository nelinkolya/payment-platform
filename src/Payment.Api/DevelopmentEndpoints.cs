using Hangfire;
using Microsoft.EntityFrameworkCore;
using Payment.Api.Background;
using Payment.Api.Identity;
using Payment.Application.Abstractions;
using Payment.Application.Persistence;
using Payment.Application.Schedules;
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
                    if (!Money.TryFromDecimal(request.Principal, out var principal) || !principal.IsPositive)
                    {
                        return Results.ValidationProblem(
                            new Dictionary<string, string[]> { ["principal"] = ["Positive, at most 2 decimals."] }
                        );
                    }

                    var customerId = await db
                        .Customers.Where(c => c.PartnerId == identity.PartnerId)
                        .OrderBy(c => c.Id)
                        .Select(c => (int?)c.Id)
                        .FirstOrDefaultAsync(ct);
                    if (customerId is null)
                    {
                        return Results.NotFound();
                    }

                    var obligation = new Obligation(
                        0,
                        identity.PartnerId,
                        customerId.Value,
                        "E2E-" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant(),
                        principal,
                        time.GetUtcNow()
                    );
                    db.Obligations.Add(obligation);
                    await db.SaveChangesAsync(ct);
                    // Its dashboards learn about it like about any other change (ADR 0018).
                    Payment.Application.Notifications.Notifications.Add(
                        db,
                        identity.PartnerId,
                        Payment.Application.Notifications.ChangeKinds.Obligations,
                        time.GetUtcNow()
                    );
                    await db.SaveChangesAsync(ct);
                    return Results.Ok(new CreatedObligation(obligation.Id, obligation.Reference));
                }
            )
            .AddEndpointFilter<PartnerIdentityFilter>()
            .WithTags("Development");

        // Demo of a scheduled debit without waiting for its date: the instalment becomes due today, and the
        // collection job runs now instead of at its next scheduled time (when Hangfire is on). That run is the
        // ordinary one: it debits every partner's due instalments, not only this one.
        app.MapPost(
                "/api/dev/obligations/{id:int}/schedule/instalments/{instalmentId:guid}/due-now",
                async (
                    int id,
                    Guid instalmentId,
                    [Microsoft.AspNetCore.Mvc.FromHeader(Name = "If-Match")] string? ifMatch,
                    InstalmentDueNow dueNow,
                    HttpContext http,
                    CancellationToken ct
                ) =>
                {
                    var dueDate = await dueNow.MakeDueAsync(id, instalmentId, ifMatch, ct);
                    var jobs = http.RequestServices.GetService<IRecurringJobManager>();
                    jobs?.Trigger(CollectionJob.Id);
                    return Results.Ok(new DueNow(dueDate, CollectionStarted: jobs is not null));
                }
            )
            .AddEndpointFilter<PartnerIdentityFilter>()
            .WithTags("Development");
    }

    public sealed record DueNow(DateOnly DueDate, bool CollectionStarted);
}
