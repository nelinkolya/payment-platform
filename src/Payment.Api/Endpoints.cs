using System.Text;
using Microsoft.AspNetCore.Mvc;
using Payment.Api.Identity;
using Payment.Application.Idempotency;
using Payment.Application.Identities;
using Payment.Application.Obligations;
using Payment.Application.Payments;
using Payment.Application.Refunds;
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

    private static IResult ToResult(RequestRefundOutcome outcome, HttpContext http)
    {
        switch (outcome)
        {
            case RequestRefundOutcome.Created created:
                return TypedResults.Created(RequestRefundHandler.LocationOf(created.Refund.Id), created.Refund);

            case RequestRefundOutcome.Replayed replayed:
                http.Response.Headers[IdempotencyKeys.ReplayedHeaderName] = "true";
                if (replayed.Location is not null)
                {
                    http.Response.Headers.Location = replayed.Location;
                }

                return TypedResults.Content(replayed.Body, "application/json", Encoding.UTF8, replayed.StatusCode);

            case RequestRefundOutcome.InProgress inProgress:
                http.Response.Headers[IdempotencyKeys.ReplayedHeaderName] = "true";
                http.Response.Headers.RetryAfter = "1";
                return TypedResults.Accepted(RequestRefundHandler.LocationOf(inProgress.Refund.Id), inProgress.Refund);

            default:
                throw new InvalidOperationException($"Unexpected outcome {outcome.GetType().Name}.");
        }
    }

    /// <summary>Maps the idempotent outcomes to HTTP (docs/api-contracts/idempotency.md).</summary>
    private static IResult ToResult(CreatePaymentOutcome outcome, HttpContext http)
    {
        switch (outcome)
        {
            case CreatePaymentOutcome.Created created:
                return TypedResults.Created(CreatePaymentHandler.LocationOf(created.Payment.Id), created.Payment);

            case CreatePaymentOutcome.Replayed replayed:
                http.Response.Headers[IdempotencyKeys.ReplayedHeaderName] = "true";
                if (replayed.Location is not null)
                {
                    http.Response.Headers.Location = replayed.Location;
                }

                return TypedResults.Content(replayed.Body, "application/json", Encoding.UTF8, replayed.StatusCode);

            case CreatePaymentOutcome.InProgress inProgress:
                http.Response.Headers[IdempotencyKeys.ReplayedHeaderName] = "true";
                http.Response.Headers.RetryAfter = "1";
                return TypedResults.Accepted(
                    CreatePaymentHandler.LocationOf(inProgress.Payment.Id),
                    inProgress.Payment
                );

            default:
                throw new InvalidOperationException($"Unexpected outcome {outcome.GetType().Name}.");
        }
    }
}
