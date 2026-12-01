using System.Text;
using Microsoft.AspNetCore.Mvc;
using Payment.Api.Identity;
using Payment.Application.Idempotency;
using Payment.Application.Identities;
using Payment.Application.Mandates;
using Payment.Application.Obligations;
using Payment.Application.Payments;
using Payment.Application.Refunds;
using Payment.Application.Schedules;
using Payment.Domain.Obligations;
using Payment.Domain.Payments;

namespace Payment.Api;

internal static class Endpoints
{
    public static void MapPaymentPlatformApi(this IEndpointRouteBuilder app)
    {
        // No partner scope: the dashboard needs this list to choose an identity in the first place.
        app.MapGet("/api/identities", (IdentityQueries queries, CancellationToken ct) => queries.ListAsync(ct))
            .WithTags("Identities");

        // Called by the provider, not by a partner.
        app.MapPost(
                "/api/webhooks/provider",
                async (ProviderWebhook webhook, CompletePaymentFromWebhookHandler handler, CancellationToken ct) =>
                {
                    // 204 for applied, duplicate and ignored alike: the event is consumed either way, and the
                    // provider must not keep redelivering it.
                    await handler.HandleAsync(webhook, ct);
                    return TypedResults.NoContent();
                }
            )
            .WithTags("Webhooks");

        var api = app.MapGroup("/api").AddEndpointFilter<PartnerIdentityFilter>();

        var obligations = api.MapGroup("/obligations").WithTags("Obligations");
        obligations.MapGet(
            "/",
            (ObligationStatus? status, int? page, int? pageSize, ObligationQueries queries, CancellationToken ct) =>
                queries.ListAsync(new ListObligationsQuery(status, page, pageSize), ct)
        );
        obligations.MapGet("/{id:int}", (int id, ObligationQueries queries, CancellationToken ct) =>
            queries.GetAsync(id, ct)
        );

        // The obligation's payment schedule (ADR 0014). Creating it is idempotent like every state-creating POST.
        obligations.MapGet("/{id:int}/schedule", (int id, ScheduleQueries queries, CancellationToken ct) =>
            queries.GetByObligationAsync(id, ct)
        );
        obligations.MapPost(
            "/{id:int}/schedule",
            async (
                int id,
                CreateScheduleCommand command,
                [FromHeader(Name = IdempotencyKeys.HeaderName)] string? idempotencyKey,
                CreateScheduleHandler handler,
                HttpContext http,
                CancellationToken ct
            ) => ToResult(await handler.HandleAsync(id, command, idempotencyKey, ct), http)
        );
        // Optimistic concurrency (ADR 0017): both name the instalment's version in If-Match; the answer carries the
        // changed instalment's new version as ETag.
        obligations.MapPut(
            "/{id:int}/schedule/instalments/{instalmentId:guid}",
            async (
                int id,
                Guid instalmentId,
                ChangeInstalmentCommand command,
                [FromHeader(Name = "If-Match")] string? ifMatch,
                ScheduleChanges changes,
                HttpContext http,
                CancellationToken ct
            ) =>
                WithETag(
                    await changes.ChangeInstalmentAsync(id, instalmentId, command, ifMatch, ct),
                    instalmentId,
                    http
                )
        );
        obligations.MapPost(
            "/{id:int}/schedule/instalments/{instalmentId:guid}/cancel",
            async (
                int id,
                Guid instalmentId,
                [FromHeader(Name = "If-Match")] string? ifMatch,
                ScheduleChanges changes,
                HttpContext http,
                CancellationToken ct
            ) => WithETag(await changes.CancelInstalmentAsync(id, instalmentId, ifMatch, ct), instalmentId, http)
        );

        // The obligation's direct-debit mandate (ADR 0015): latest one, create (idempotent), revoke.
        obligations.MapGet("/{id:int}/mandate", (int id, MandateQueries queries, CancellationToken ct) =>
            queries.GetByObligationAsync(id, ct)
        );
        obligations.MapPost(
            "/{id:int}/mandate",
            async (
                int id,
                CreateMandateCommand command,
                [FromHeader(Name = IdempotencyKeys.HeaderName)] string? idempotencyKey,
                MandateCommands commands,
                HttpContext http,
                CancellationToken ct
            ) => ToResult(await commands.CreateAsync(id, command, idempotencyKey, ct), http)
        );
        // By the mandate's id: the operator revokes the mandate on their screen, never whichever one is live now.
        obligations.MapPost(
            "/{id:int}/mandates/{mandateId:guid}/revoke",
            (int id, Guid mandateId, MandateCommands commands, CancellationToken ct) =>
                commands.RevokeAsync(id, mandateId, ct)
        );

        var payments = api.MapGroup("/payments").WithTags("Payments");
        // The CancellationToken is HttpContext.RequestAborted: a client that gives up (a new search, a closed
        // page) cancels the SQL query too (ADR 0011).
        payments.MapGet(
            "/",
            (
                PaymentStatus? status,
                int? page,
                int? pageSize,
                string? search,
                PaymentQueries queries,
                CancellationToken ct
            ) => queries.ListAsync(new ListPaymentsQuery(status, page, pageSize, search), ct)
        );
        payments.MapGet("/stats", (PaymentQueries queries, CancellationToken ct) => queries.GetStatsAsync(ct));

        // Keyset pagination for long, scrolled lists (ADR 0012): { items, nextCursor }, no total.
        payments.MapGet(
            "/scroll",
            (
                PaymentStatus? status,
                string? search,
                string? cursor,
                int? pageSize,
                PaymentQueries queries,
                CancellationToken ct
            ) => queries.ScrollAsync(new ScrollPaymentsQuery(status, search, cursor, pageSize), ct)
        );
        payments
            .MapGet("/{id:guid}", (Guid id, PaymentQueries queries, CancellationToken ct) => queries.GetAsync(id, ct))
            .WithName("GetPayment");
        payments.MapPost(
            "/",
            async (
                CreatePaymentCommand command,
                [FromHeader(Name = IdempotencyKeys.HeaderName)] string? idempotencyKey,
                CreatePaymentHandler handler,
                HttpContext http,
                CancellationToken ct
            ) => ToResult(await handler.HandleAsync(command, idempotencyKey, ct), http)
        );

        // A full refund of a succeeded payment (ADR 0009); the same idempotency contract as creating a payment.
        payments.MapPost(
            "/{id:guid}/refund",
            async (
                Guid id,
                [FromHeader(Name = IdempotencyKeys.HeaderName)] string? idempotencyKey,
                RequestRefundHandler handler,
                HttpContext http,
                CancellationToken ct
            ) => ToResult(await handler.HandleAsync(id, idempotencyKey, ct), http)
        );

        api.MapGet("/refunds/{id:guid}", (Guid id, RefundQueries queries, CancellationToken ct) =>
                queries.GetAsync(id, ct)
            )
            .WithTags("Refunds");
    }

    private static ScheduleDetails WithETag(ScheduleDetails schedule, Guid instalmentId, HttpContext http)
    {
        if (schedule.Instalments.SingleOrDefault(i => i.Id == instalmentId) is { } changed)
        {
            http.Response.Headers.ETag = changed.Version;
        }

        return schedule;
    }

    /// <summary>Maps the idempotent outcomes to HTTP (docs/api-contracts/idempotency.md).</summary>
    private static IResult ToResult<T>(IdempotentOutcome<T> outcome, HttpContext http)
        where T : class
    {
        switch (outcome)
        {
            case IdempotentOutcome<T>.Created created:
                return TypedResults.Created(created.Location, created.Resource);

            case IdempotentOutcome<T>.Replayed replayed:
                http.Response.Headers[IdempotencyKeys.ReplayedHeaderName] = "true";
                if (replayed.Location is not null)
                {
                    http.Response.Headers.Location = replayed.Location;
                }

                return TypedResults.Content(replayed.Body, "application/json", Encoding.UTF8, replayed.StatusCode);

            case IdempotentOutcome<T>.InProgress inProgress:
                http.Response.Headers[IdempotencyKeys.ReplayedHeaderName] = "true";
                http.Response.Headers.RetryAfter = "1";
                return TypedResults.Accepted(inProgress.Location, inProgress.Resource);

            default:
                throw new InvalidOperationException($"Unexpected outcome {outcome.GetType().Name}.");
        }
    }
}
