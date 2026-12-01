using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Payment.Application.Abstractions;
using Payment.Application.Common;
using Payment.Application.Idempotency;
using Payment.Application.Messaging;
using Payment.Application.Payments;
using Payment.Domain;
using Payment.Domain.Refunds;

namespace Payment.Application.Refunds;

/// <summary>What POST /api/payments/{id}/refund answers (docs/api-contracts/idempotency.md, ADR 0009).</summary>
public abstract record RequestRefundOutcome
{
    /// <summary>201: this request created the refund.</summary>
    public sealed record Created(RefundDetails Refund) : RequestRefundOutcome;

    /// <summary>A repeat of a completed request: the stored response, exactly as first sent.</summary>
    public sealed record Replayed(int StatusCode, string Body, string? Location) : RequestRefundOutcome;

    /// <summary>202: a repeat while the first request is still in progress; the refund's current state.</summary>
    public sealed record InProgress(RefundDetails Refund) : RequestRefundOutcome;
}

/// <summary>POST /api/payments/{id}/refund: a full refund of a succeeded payment.</summary>
/// <remarks>
/// The same idempotency contract as creating a payment: the key row first, then the refund and its outbox
/// message, all in one transaction; the unique index on the key decides between identical requests. A second
/// refund of the same payment under a <em>different</em> key is decided by another unique index (one active
/// refund per payment): 409 <c>refund_already_requested</c>, and the refusal does not consume the key.
/// </remarks>
public sealed partial class RequestRefundHandler(
    IApplicationDbContext db,
    ICurrentIdentity identity,
    PaymentSubmission submission,
    IOptions<OutboxOptions> outboxOptions,
    IOptions<IdempotencyOptions> idempotencyOptions,
    IDatabaseErrors databaseErrors,
    TimeProvider time,
    ILogger<RequestRefundHandler> logger
)
{
    public const string Operation = "refund-payment";
    private const int MaxAttempts = 3;

    public static string LocationOf(Guid refundId) => $"/api/refunds/{refundId}";

    public async Task<RequestRefundOutcome> HandleAsync(
        Guid paymentId,
        string? idempotencyKey,
        CancellationToken cancellationToken
    )
    {
        var operatorId = identity.OperatorId ?? throw new OperatorRequiredException();
        var key = IdempotencyKeys.Validate(idempotencyKey);
        var fingerprint = SHA256.HashData(
            Encoding.UTF8.GetBytes(paymentId.ToString("D", CultureInfo.InvariantCulture))
        );

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            if (await FindLiveRecordAsync(key, cancellationToken) is { } existing)
            {
                return await ReplayAsync(existing, fingerprint, cancellationToken);
            }

            if (await TryCreateAsync(paymentId, operatorId, key, fingerprint, cancellationToken) is not { } created)
            {
                continue; // an identical request won the key meanwhile: replay its record
            }

            if (outboxOptions.Value.DispatchInline)
            {
                await submission.DispatchAsync(created.OutboxId, CancellationToken.None);
            }

            var details = await RefundQueries.GetDetailsAsync(
                db,
                identity.PartnerId,
                created.RefundId,
                CancellationToken.None
            ) ?? throw new InvalidOperationException($"Refund {created.RefundId} disappeared after creation.");
            await StoreResponseAsync(key, details);
            return new RequestRefundOutcome.Created(details);
        }

        throw new InvalidOperationException(
            $"Could not register idempotency key '{key}' after {MaxAttempts} attempts."
        );
    }

    /// <summary>The key's record if live; an expired completed one is deleted (the key is new again).</summary>
    private async Task<IdempotencyRecord?> FindLiveRecordAsync(string key, CancellationToken cancellationToken)
    {
        var record = await db
            .IdempotencyRecords.AsNoTracking()
            .SingleOrDefaultAsync(
                r => r.PartnerId == identity.PartnerId && r.Operation == Operation && r.Key == key,
                cancellationToken
            );

        if (record is null || record.Status != IdempotencyStatus.Completed || record.ExpiresAt > time.GetUtcNow())
        {
            return record;
        }

        await db
            .IdempotencyRecords.Where(r =>
                r.Id == record.Id && r.Status == IdempotencyStatus.Completed && r.ExpiresAt <= time.GetUtcNow()
            )
            .ExecuteDeleteAsync(cancellationToken);
        return null;
    }

    private async Task<RequestRefundOutcome> ReplayAsync(
        IdempotencyRecord record,
        byte[] fingerprint,
        CancellationToken cancellationToken
    )
    {
        if (!record.RequestHash.AsSpan().SequenceEqual(fingerprint))
        {
            throw new DomainException(
                "idempotency_key_reused",
                $"Idempotency key '{record.Key}' was already used for a different request."
            );
        }

        if (record is { Status: IdempotencyStatus.Completed, ResponseStatusCode: { } status, ResponseBody: { } body })
        {
            return new RequestRefundOutcome.Replayed(status, body, record.ResponseLocation);
        }

        var current = await RefundQueries.GetDetailsAsync(db, identity.PartnerId, record.ResourceId, cancellationToken)
            ?? throw new InvalidOperationException(
                $"Idempotency key '{record.Key}' refers to missing refund {record.ResourceId}."
            );
        return new RequestRefundOutcome.InProgress(current);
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
        try
        {
            // 1. Claim the key first: an identical concurrent request blocks here until we finish.
            db.IdempotencyRecords.Add(
                new IdempotencyRecord(
                    identity.PartnerId,
                    Operation,
                    key,
                    fingerprint,
                    refund.Id,
                    now,
                    idempotencyOptions.Value.Retention
                )
            );
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (databaseErrors.IsUniqueKeyViolation(ex))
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
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (databaseErrors.IsUniqueKeyViolation(ex))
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

    private async Task StoreResponseAsync(string key, RefundDetails details)
    {
        var body = JsonSerializer.Serialize(details, JsonDefaults.Options);
        var now = time.GetUtcNow();
        var updated = await db
            .IdempotencyRecords.Where(r =>
                r.PartnerId == identity.PartnerId
                && r.Operation == Operation
                && r.Key == key
                && r.ResourceId == details.Id
            )
            .ExecuteUpdateAsync(setters =>
                setters
                    .SetProperty(r => r.Status, IdempotencyStatus.Completed)
                    .SetProperty(r => r.ResponseStatusCode, 201)
                    .SetProperty(r => r.ResponseBody, body)
                    .SetProperty(r => r.ResponseLocation, LocationOf(details.Id))
                    .SetProperty(r => r.CompletedAt, now)
                    .SetProperty(r => r.ExpiresAt, now + idempotencyOptions.Value.Retention)
            );

        if (updated != 1)
        {
            LogResponseNotStored(logger, key, details.Id);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Idempotency record for key {Key} (refund {RefundId}) was not updated with the response"
    )]
    private static partial void LogResponseNotStored(ILogger logger, string key, Guid refundId);
}
