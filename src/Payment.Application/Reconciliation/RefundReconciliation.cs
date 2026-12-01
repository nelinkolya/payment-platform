using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Payment.Application.Abstractions;
using Payment.Application.Messaging;
using Payment.Application.Payments;
using Payment.Application.Persistence;
using Payment.Application.Refunds;
using Payment.Domain.Refunds;

namespace Payment.Application.Reconciliation;

/// <summary>
/// Reconciliation of refunds (ADR 0007 applied to refunds, ADR 0009), with the same rules as for payments: a
/// succeeded refund is applied as the provider's own event through the inbox (a later webhook is a duplicate).
/// </summary>
public sealed class RefundReconciliation(
    PaymentsDbContext db,
    IPaymentProviderClient provider,
    ObligationBalances balances,
    CompletePaymentFromWebhookHandler events,
    RefundCompletion completion,
    IOptions<ReconciliationOptions> options,
    TimeProvider time,
    ILogger<RefundReconciliation> logger
) : ProviderReconciliation<RefundReconciliationCheck>(db, balances, options, time, logger)
{
    protected override string Subject => "refund";

    protected override DbSet<RefundReconciliationCheck> Checks => Db.RefundReconciliationChecks;

    protected override RefundReconciliationCheck NewCheck(Guid id) => new(id);

    public override async Task<IReadOnlyList<Guid>> FindCandidatesAsync(CancellationToken cancellationToken)
    {
        var now = Time.GetUtcNow();
        var unknownBefore = now - Options.UnknownAfter;
        var processingBefore = now - Options.ProcessingStaleAfter;
        var requestedBefore = now - Options.ReservedStaleAfter;

        return await (
            from r in Db.Refunds.AsNoTracking()
            where
                (r.Status == RefundStatus.Unknown && r.UpdatedAt <= unknownBefore)
                || (r.Status == RefundStatus.Processing && r.UpdatedAt <= processingBefore)
                || (r.Status == RefundStatus.Requested && r.CreatedAt <= requestedBefore)
            join c in Db.RefundReconciliationChecks on r.Id equals c.RefundId into checks
            from c in checks.DefaultIfEmpty()
            where c == null || c.NextCheckAt <= now
            orderby c == null ? 0 : 1, c == null ? r.UpdatedAt : c.NextCheckAt
            select r.Id
        )
            .Take(Options.BatchSize)
            .ToListAsync(cancellationToken);
    }

    protected override IQueryable<OutboxMessage> SubmissionsOf(Guid id) =>
        Db.OutboxMessages.Where(m => m.RefundId == id);

    protected override Task<IReadOnlyList<ProviderCharge>> LookupAsync(Guid id, CancellationToken cancellationToken) =>
        provider.LookupRefundsAsync(id, cancellationToken);

    protected override async Task<ReconciliationOutcome> ApplyAsync(
        Guid id,
        ProviderCharge found,
        CancellationToken cancellationToken
    )
    {
        if (found.State != ProviderChargeState.Succeeded)
        {
            // Still pending at the provider: the provider sends no "processing" event for refunds, so this is a
            // plain conditional status change (no money moves).
            return
                await RefundStatusChanges.MoveAsync(
                    Db,
                    id,
                    RefundStatus.Processing,
                    Time.GetUtcNow(),
                    found.ProviderPaymentId
                ) == 1
                ? ReconciliationOutcome.Applied
                : ReconciliationOutcome.Unchanged;
        }

        // The provider's own event id ("{provider refund id:N}:refund.succeeded"): the real webhook, whenever it
        // comes, is a duplicate.
        var eventId =
            (
                Guid.TryParse(found.ProviderPaymentId, out var providerId)
                    ? providerId.ToString("N")
                    : found.ProviderPaymentId
            )
            + ":"
            + CompletePaymentFromWebhookHandler.RefundSucceeded;
        var providerPaymentId = await Db
            .Refunds.Where(r => r.Id == id)
            .Select(r => Db.Payments.Where(p => p.Id == r.PaymentId).Select(p => p.ProviderPaymentId).Single())
            .SingleAsync(cancellationToken);
        var result = await events.HandleAsync(
            new ProviderWebhook(
                eventId,
                CompletePaymentFromWebhookHandler.RefundSucceeded,
                found.CreatedAt,
                providerPaymentId,
                id,
                null,
                found.ProviderPaymentId
            ),
            cancellationToken
        );
        return result == ProviderEventResult.Applied ? ReconciliationOutcome.Applied : ReconciliationOutcome.Unchanged;
    }

    protected override Task<int> ObligationOfAsync(Guid id, CancellationToken cancellationToken) =>
        Db.Refunds.Where(r => r.Id == id).Select(r => r.ObligationId).SingleAsync(cancellationToken);

    protected override async Task<SubjectState> ReadStateAsync(Guid id, CancellationToken cancellationToken)
    {
        var refund = await Db
            .Refunds.AsNoTracking()
            .Where(r => r.Id == id)
            .Select(r => new { r.Status, r.UpdatedAt })
            .SingleAsync(cancellationToken);
        return new SubjectState(
            AcceptedByProvider: refund.Status == RefundStatus.Processing,
            NotYetAccepted: refund.Status is RefundStatus.Requested or RefundStatus.Unknown,
            refund.UpdatedAt
        );
    }

    protected override Task<bool> FailNotFoundAsync(Guid id, CancellationToken cancellationToken) =>
        completion.CompleteAsync(id, false, null, NotFoundReason, cancellationToken);
}
