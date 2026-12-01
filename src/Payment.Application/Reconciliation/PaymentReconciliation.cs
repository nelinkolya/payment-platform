using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Payment.Application.Abstractions;
using Payment.Application.Messaging;
using Payment.Application.Payments;
using Payment.Application.Persistence;
using Payment.Domain.Payments;

namespace Payment.Application.Reconciliation;

/// <summary>
/// Reconciliation of payments (ADR 0007). The provider's answer is applied as the provider event it corresponds
/// to, with the provider's own event id, through the inbox: so a webhook that arrives later is a duplicate, and
/// the state machine still guards every transition.
/// </summary>
public sealed class PaymentReconciliation(
    PaymentsDbContext db,
    IPaymentProviderClient provider,
    ObligationBalances balances,
    CompletePaymentFromWebhookHandler events,
    PaymentCompletion completion,
    IOptions<ReconciliationOptions> options,
    TimeProvider time,
    ILogger<PaymentReconciliation> logger
) : ProviderReconciliation<ReconciliationCheck>(db, balances, options, time, logger)
{
    protected override string Subject => "payment";

    protected override DbSet<ReconciliationCheck> Checks => Db.ReconciliationChecks;

    protected override ReconciliationCheck NewCheck(Guid id) => new(id);

    public override async Task<IReadOnlyList<Guid>> FindCandidatesAsync(CancellationToken cancellationToken)
    {
        var now = Time.GetUtcNow();
        var unknownBefore = now - Options.UnknownAfter;
        var processingBefore = now - Options.ProcessingStaleAfter;
        var reservedBefore = now - Options.ReservedStaleAfter;

        return await (
            from p in Db.Payments.AsNoTracking()
            where
                (p.Status == PaymentStatus.Unknown && p.UpdatedAt <= unknownBefore)
                || (p.Status == PaymentStatus.Processing && p.UpdatedAt <= processingBefore)
                || (p.Status == PaymentStatus.Reserved && p.CreatedAt <= reservedBefore)
            join c in Db.ReconciliationChecks on p.Id equals c.PaymentId into checks
            from c in checks.DefaultIfEmpty()
            where c == null || c.NextCheckAt <= now
            // Never checked first, then the longest-waiting: every candidate gets its turn.
            orderby c == null ? 0 : 1, c == null ? p.UpdatedAt : c.NextCheckAt
            select p.Id
        )
            .Take(Options.BatchSize)
            .ToListAsync(cancellationToken);
    }

    protected override IQueryable<OutboxMessage> SubmissionsOf(Guid id) =>
        Db.OutboxMessages.Where(m => m.PaymentId == id && m.Type == OutboxMessage.SubmitPayment);

    protected override Task<IReadOnlyList<ProviderCharge>> LookupAsync(Guid id, CancellationToken cancellationToken) =>
        provider.LookupAsync(id, cancellationToken);

    protected override async Task<ReconciliationOutcome> ApplyAsync(
        Guid id,
        ProviderCharge found,
        CancellationToken cancellationToken
    )
    {
        var type = found.State switch
        {
            ProviderChargeState.Succeeded => CompletePaymentFromWebhookHandler.Succeeded,
            ProviderChargeState.Declined => CompletePaymentFromWebhookHandler.Declined,
            _ => CompletePaymentFromWebhookHandler.Processing,
        };

        // The same event id the provider uses ("{provider payment id:N}:{type}"), so the real webhook, if it
        // ever arrives, is recognised as a duplicate.
        var eventId =
            (
                Guid.TryParse(found.ProviderPaymentId, out var providerId)
                    ? providerId.ToString("N")
                    : found.ProviderPaymentId
            )
            + ":"
            + type;
        var result = await events.HandleAsync(
            new ProviderWebhook(eventId, type, Time.GetUtcNow(), found.ProviderPaymentId, id, found.DeclineReason),
            cancellationToken
        );
        return result == ProviderEventResult.Applied ? ReconciliationOutcome.Applied : ReconciliationOutcome.Unchanged;
    }

    protected override Task<int> ObligationOfAsync(Guid id, CancellationToken cancellationToken) =>
        Db.Payments.Where(p => p.Id == id).Select(p => p.ObligationId).SingleAsync(cancellationToken);

    protected override async Task<SubjectState> ReadStateAsync(Guid id, CancellationToken cancellationToken)
    {
        var payment = await Db
            .Payments.AsNoTracking()
            .Where(p => p.Id == id)
            .Select(p => new { p.Status, p.UpdatedAt })
            .SingleAsync(cancellationToken);
        return new SubjectState(
            AcceptedByProvider: payment.Status == PaymentStatus.Processing,
            NotYetAccepted: payment.Status is PaymentStatus.Reserved or PaymentStatus.Unknown,
            payment.UpdatedAt
        );
    }

    protected override Task<bool> FailNotFoundAsync(Guid id, CancellationToken cancellationToken) =>
        completion.CompleteAsync(id, false, null, NotFoundReason, cancellationToken);
}
