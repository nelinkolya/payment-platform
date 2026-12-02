using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Payment.Application.Abstractions;
using Payment.Application.Common;
using Payment.Application.Idempotency;
using Payment.Application.Messaging;
using Payment.Application.Notifications;
using Payment.Application.Payments;
using Payment.Application.Persistence;
using Payment.Domain;
using Payment.Domain.Refunds;

namespace Payment.Application.Refunds;

/// <summary>POST /api/payments/{id}/refund: a full refund of a succeeded payment.</summary>
/// <remarks>
/// The same idempotency contract as creating a payment: the key row first, then the refund and its outbox
/// message, all in one transaction; the unique index on the key decides between identical requests. A second
/// refund of the same payment under a <em>different</em> key is decided by another unique index (one active
/// refund per payment): 409 <c>refund_already_requested</c>, and the refusal does not consume the key.
/// </remarks>
public sealed class RequestRefundHandler(
    PaymentsDbContext db,
    ICurrentIdentity identity,
    IdempotencyStore idempotency,
    OutboxDispatcher dispatcher,
    IOptions<OutboxOptions> outboxOptions,
    TimeProvider time
)
{
    private const string Operation = IdempotencyKeys.RefundPaymentOperation;
    private const int MaxAttempts = 3;

    public static string LocationOf(Guid refundId) => $"/api/refunds/{refundId}";

    public async Task<IdempotentOutcome<RefundDetails>> HandleAsync(
        Guid paymentId,
        string? idempotencyKey,
        CancellationToken cancellationToken
    )
    {
        var operatorId = identity.OperatorId ?? throw new OperatorRequiredException();
        var key = IdempotencyKeys.Validate(idempotencyKey);
        var fingerprint = IdempotencyKeys.RefundPaymentFingerprint(paymentId);

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            if (await idempotency.FindLiveAsync(Operation, key, cancellationToken) is { } existing)
            {
                return await IdempotencyStore.ReplayAsync(
                    existing,
                    fingerprint,
                    (id, ct) => RefundQueries.GetDetailsAsync(db, identity.PartnerId, id, ct),
                    LocationOf,
                    cancellationToken
                );
            }

            if (await TryCreateAsync(paymentId, operatorId, key, fingerprint, cancellationToken) is not { } created)
            {
                continue; // an identical request won the key meanwhile: replay its record
            }

            if (outboxOptions.Value.DispatchInline)
            {
                await dispatcher.DispatchAsync(created.OutboxId, CancellationToken.None);
            }

            var details = await RefundQueries.GetDetailsAsync(
                db,
                identity.PartnerId,
                created.RefundId,
                CancellationToken.None
            ) ?? throw new InvalidOperationException($"Refund {created.RefundId} disappeared after creation.");
            var location = LocationOf(details.Id);
            await idempotency.StoreCreatedAsync(Operation, key, details.Id, details, location);
            return new IdempotentOutcome<RefundDetails>.Created(details, location);
        }

        throw new InvalidOperationException(
            $"Could not register idempotency key '{key}' after {MaxAttempts} attempts."
        );
    }

    /// <summary>
    /// One transaction: key record, refund, outbox message. Null if an identical request registered the key
    /// first; throws (rolling the key back) if the payment cannot be refunded or already has a refund.
    /// </summary>
    private async Task<(Guid RefundId, long OutboxId)?> TryCreateAsync(
        Guid paymentId,
        int operatorId,
        string key,
        byte[] fingerprint,
        CancellationToken cancellationToken
    )
    {
        db.ChangeTracker.Clear();
        var payment = await db
            .Payments.AsNoTracking()
            .SingleOrDefaultAsync(p => p.Id == paymentId && p.PartnerId == identity.PartnerId, cancellationToken)
            ?? throw new NotFoundException($"Payment {paymentId} was not found.");
        var now = time.GetUtcNow();
        var refund = Refund.Request(payment, operatorId, now); // payment_not_refundable before anything is written

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // 1. Claim the key first: an identical concurrent request blocks here until we finish.
        if (!await idempotency.TryClaimAsync(Operation, key, fingerprint, refund.Id, now, cancellationToken))
        {
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear();
            return null;
        }

        // 2. The refund and 3. its submission (outbox), in the same transaction.
        db.Refunds.Add(refund);
        var settings = outboxOptions.Value;
        var message = new OutboxMessage(
            OutboxMessage.SubmitRefund,
            payment.Id,
            refund.Id,
            now,
            dueAt: settings.DispatchInline ? now + settings.InlineGrace : now
        );
        db.OutboxMessages.Add(message);
        Notifications.Notifications.Add(db, identity.PartnerId, ChangeKinds.Payments, now);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (SqlServerErrors.IsUniqueKeyViolation(ex))
        {
            // One active refund per payment: another request (another key) got there first. Roll the key back
            // too, so this refusal does not consume it.
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear();
            throw new DomainException(
                "refund_already_requested",
                $"Payment {paymentId} already has a refund that has not failed."
            );
        }

        await transaction.CommitAsync(CancellationToken.None);
        return (refund.Id, message.Id);
    }
}
