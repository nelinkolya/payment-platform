using Payment.Api.Identity;
using Payment.Application.Identities;
using Payment.Application.Obligations;
using Payment.Application.Payments;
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
        payments.MapGet(
            "/",
            (PaymentStatus? status, int? page, int? pageSize, PaymentQueries queries, CancellationToken ct) =>
                queries.ListAsync(new ListPaymentsQuery(status, page, pageSize), ct)
        );
        payments
            .MapGet("/{id:guid}", (Guid id, PaymentQueries queries, CancellationToken ct) => queries.GetAsync(id, ct))
            .WithName("GetPayment");
        payments.MapPost(
            "/",
            async (CreatePaymentCommand command, CreatePaymentHandler handler, CancellationToken ct) =>
            {
                var payment = await handler.HandleAsync(command, ct);
                return TypedResults.CreatedAtRoute(payment, "GetPayment", new { id = payment.Id });
            }
        );
    }
}
