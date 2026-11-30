using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Payment.Application.Abstractions;
using Payment.Application.Common;
using Payment.Application.Idempotency;
using Payment.Domain;
using Payment.Domain.Payments;

namespace Payment.Application.Payments;

public sealed record CreatePaymentCommand(int ObligationId, decimal Amount, string? Currency);

/// <summary>What POST /api/payments answers (docs/api-contracts/idempotency.md).</summary>
public abstract record CreatePaymentOutcome
{
    /// <summary>201: this request created the payment.</summary>
    public sealed record Created(PaymentDetails Payment) : CreatePaymentOutcome;

    /// <summary>A repeat of a completed request: the stored response, exactly as first sent.</summary>
    public sealed record Replayed(int StatusCode, string Body, string? Location) : CreatePaymentOutcome;

    /// <summary>202: a repeat while the first request is still in progress; the payment's current state.</summary>
    public sealed record InProgress(PaymentDetails Payment) : CreatePaymentOutcome;
}

/// <summary>POST /api/payments.</summary>
/// <remarks>
/// <para>
/// Idempotent by <c>Idempotency-Key</c>: the key record, the reservation and the payment are created in one
/// transaction, and a unique index (not a check-then-insert) decides which of two identical requests wins
/// (docs/scenarios/idempotency.md). Validation errors and business refusals roll back, so they do not
/// consume the key.
/// </para>
/// <para>
/// The reservation is one conditional UPDATE (ADR 0004). The key row is inserted before it, so an identical
/// concurrent request waits on the key, not on the obligation: it then replays instead of seeing the winner's
/// reservation and wrongly answering "insufficient amount".
/// </para>
/// </remarks>
public sealed partial class CreatePaymentHandler(
    IApplicationDbContext db,
    ICurrentIdentity identity,
    IObligationBalances balances,
    PaymentCompletion completion,
    IPaymentProviderClient provider,
    IOptions<IdempotencyOptions> idempotencyOptions,
    IDatabaseErrors databaseErrors,
    TimeProvider time,
    ILogger<CreatePaymentHandler> logger
)
{
    private const int MaxAttempts = 3;

    public static string LocationOf(Guid paymentId) => $"/api/payments/{paymentId}";

    public async Task<CreatePaymentOutcome> HandleAsync(
        CreatePaymentCommand command,
        string? idempotencyKey,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(command);
        var operatorId = identity.OperatorId ?? throw new OperatorRequiredException();
        var key = IdempotencyKeys.Validate(idempotencyKey);

        // A key already used for a valid request answers first: different content (even invalid content)
        // under that key is a reuse (409), not a validation error.
        var earlier = await FindLiveRecordAsync(key, cancellationToken);
        Money amount;
        try
        {
            amount = Validate(command);
        }
        catch (RequestValidationException) when (earlier is not null)
        {
            throw KeyReused(key);
        }
        var fingerprint = IdempotencyKeys.CreatePaymentFingerprint(command.ObligationId, amount, Money.Currency);

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            // Fast path for repeats. Only an optimization: correctness comes from the unique index below.
            var existing = attempt == 1 ? earlier : await FindLiveRecordAsync(key, cancellationToken);
            if (existing is not null)
            {
                return await ReplayAsync(existing, fingerprint, cancellationToken);
            }

            var payment = await TryReserveAndCreateAsync(
                command.ObligationId,
                operatorId,
                amount,
                key,
                fingerprint,
                cancellationToken
            );
            if (payment is null)
            {
                continue; // an identical request won the key meanwhile: replay its record
            }

            // Outside any transaction. Not cancellable by the client: once the payment exists, abandoning
            // the call half-way would only create more Unknown payments.
            await SubmitToProviderAsync(payment);

            var details = await PaymentQueries.GetDetailsAsync(
                db,
                identity.PartnerId,
                payment.Id,
                CancellationToken.None
            ) ?? throw new InvalidOperationException($"Payment {payment.Id} disappeared after creation.");
            await StoreResponseAsync(key, details);
            return new CreatePaymentOutcome.Created(details);
        }

        throw new InvalidOperationException(
            $"Could not register idempotency key '{key}' after {MaxAttempts} attempts."
        );
    }

    /// <summary>
    /// The key's record if it exists and has not expired; an expired one is deleted. Only completed records
    /// expire: an in-progress record (e.g. the process crashed before the response was stored) keeps its key
    /// taken, otherwise a retry after the retention would create a second payment.
    /// </summary>
    private async Task<IdempotencyRecord?> FindLiveRecordAsync(string key, CancellationToken cancellationToken)
    {
        var record = await db
            .IdempotencyRecords.AsNoTracking()
            .SingleOrDefaultAsync(
                r =>
                    r.PartnerId == identity.PartnerId
                    && r.Operation == IdempotencyKeys.CreatePaymentOperation
                    && r.Key == key,
                cancellationToken
            );

        if (record is null || record.Status != IdempotencyStatus.Completed || record.ExpiresAt > time.GetUtcNow())
        {
            return record;
        }

        // Past its retention the key is new again (contract). Delete only if it is still that expired row.
        await db
            .IdempotencyRecords.Where(r =>
                r.Id == record.Id && r.Status == IdempotencyStatus.Completed && r.ExpiresAt <= time.GetUtcNow()
            )
            .ExecuteDeleteAsync(cancellationToken);
        return null;
    }

    private async Task<CreatePaymentOutcome> ReplayAsync(
        IdempotencyRecord record,
        byte[] fingerprint,
        CancellationToken cancellationToken
    )
    {
        if (!record.RequestHash.AsSpan().SequenceEqual(fingerprint))
        {
            throw KeyReused(record.Key);
        }

        if (record is { Status: IdempotencyStatus.Completed, ResponseStatusCode: { } status, ResponseBody: { } body })
        {
            return new CreatePaymentOutcome.Replayed(status, body, record.ResponseLocation);
        }

        var current = await PaymentQueries.GetDetailsAsync(db, identity.PartnerId, record.ResourceId, cancellationToken)
            ?? throw new InvalidOperationException(
                $"Idempotency key '{record.Key}' refers to missing payment {record.ResourceId}."
            );
        return new CreatePaymentOutcome.InProgress(current);
    }

    /// <summary>
    /// One transaction: key record, reservation, payment. Returns null if an identical request registered
    /// the key first (SQL Server 2601/2627 on the unique index): the caller then replays the winner.
    /// </summary>
    private async Task<CustomerPayment?> TryReserveAndCreateAsync(
        int obligationId,
        int operatorId,
        Money amount,
        string key,
        byte[] fingerprint,
        CancellationToken cancellationToken
    )
    {
        for (var attempt = 1; ; attempt++)
        {
            db.ChangeTracker.Clear();
            var now = time.GetUtcNow();
            var payment = CustomerPayment.CreateReserved(identity.PartnerId, obligationId, operatorId, amount, now);

            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            try
            {
                // 1. Claim the key first: an identical concurrent request blocks here until we finish.
                db.IdempotencyRecords.Add(
                    new IdempotencyRecord(
                        identity.PartnerId,
                        IdempotencyKeys.CreatePaymentOperation,
                        key,
                        fingerprint,
                        payment.Id,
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

            // 2. Reserve atomically, 3. insert the payment.
            if (await balances.TryReserveAsync(identity.PartnerId, obligationId, amount, cancellationToken))
            {
                db.Payments.Add(payment);
                await db.SaveChangesAsync(cancellationToken);
                // Not the request token: a commit cancelled mid-way can still succeed on the server, and then
                // the provider would never be called while the key keeps answering 202.
                await transaction.CommitAsync(CancellationToken.None);
                return payment;
            }

            // Refused: roll back the key too, so the refusal does not consume it.
            await transaction.RollbackAsync(cancellationToken);
            await ThrowIfNotReservableAsync(obligationId, amount, cancellationToken);

            // The rule says it fits now: a concurrent payment failed between the UPDATE and the read.
            if (attempt == MaxAttempts)
            {
                throw new DomainException(
                    "insufficient_available_amount",
                    $"Payment of {amount} could not be reserved on obligation {obligationId}; please retry."
                );
            }
        }
    }

    private async Task StoreResponseAsync(string key, PaymentDetails details)
    {
        var body = JsonSerializer.Serialize(details, JsonDefaults.Options);
        var location = LocationOf(details.Id);
        var now = time.GetUtcNow();
        var updated = await db
            .IdempotencyRecords.Where(r =>
                r.PartnerId == identity.PartnerId
                && r.Operation == IdempotencyKeys.CreatePaymentOperation
                && r.Key == key
                && r.ResourceId == details.Id
            )
            .ExecuteUpdateAsync(setters =>
                setters
                    .SetProperty(r => r.Status, IdempotencyStatus.Completed)
                    .SetProperty(r => r.ResponseStatusCode, 201)
                    .SetProperty(r => r.ResponseBody, body)
                    .SetProperty(r => r.ResponseLocation, location)
                    .SetProperty(r => r.CompletedAt, now)
                    .SetProperty(r => r.ExpiresAt, now + idempotencyOptions.Value.Retention)
            );

        if (updated != 1)
        {
            // The payment exists, so the client still gets 201; repeats will see the record as in progress (202).
            LogResponseNotStored(logger, key, details.Id);
        }
    }

    /// <summary>
    /// The conditional UPDATE matched no row. Let the domain rule say why, from the current state, so the
    /// client gets the same error codes as before (404, obligation_not_active, insufficient_available_amount).
    /// Returns normally only if the payment would fit after all.
    /// </summary>
    private async Task ThrowIfNotReservableAsync(int obligationId, Money amount, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        var obligation = await db
            .Obligations.AsNoTracking()
            .SingleOrDefaultAsync(o => o.Id == obligationId && o.PartnerId == identity.PartnerId, cancellationToken)
            ?? throw new NotFoundException($"Obligation {obligationId} was not found.");

        obligation.Reserve(amount); // throws the precise DomainException; on a detached copy, nothing is saved
    }

    private async Task SubmitToProviderAsync(CustomerPayment payment)
    {
        try
        {
            // The payment id is the provider's merchantReference: stable across every retry of this request.
            var submission = await provider.SubmitAsync(payment.Id, payment.Amount, CancellationToken.None);
            switch (submission)
            {
                case ProviderSubmission.Accepted accepted:
                    // Conditional update, not SaveChanges on the tracked entity: the webhook may already
                    // have finalized the payment in another request, and a stale entity would overwrite it.
                    await SetStatusIfStillReservedAsync(
                        payment.Id,
                        PaymentStatus.Processing,
                        accepted.ProviderPaymentId
                    );
                    break;

                case ProviderSubmission.Rejected rejected:
                    await completion.CompleteAsync(
                        payment.Id,
                        succeeded: false,
                        null,
                        rejected.Reason,
                        CancellationToken.None
                    );
                    break;
            }
        }
        catch (ProviderUnavailableException ex)
        {
            // Timeout ≠ failure: the provider may have taken the money. Keep the reservation (spec §3).
            LogProviderUnavailable(logger, ex, payment.Id);
            await SetStatusIfStillReservedAsync(payment.Id, PaymentStatus.Unknown, providerPaymentId: null);
        }
    }

    private Task<int> SetStatusIfStillReservedAsync(Guid paymentId, PaymentStatus status, string? providerPaymentId) =>
        db
            .Payments.Where(p => p.Id == paymentId && p.Status == PaymentStatus.Reserved)
            .ExecuteUpdateAsync(setters =>
                setters
                    .SetProperty(p => p.Status, status)
                    .SetProperty(p => p.ProviderPaymentId, providerPaymentId)
                    .SetProperty(p => p.UpdatedAt, time.GetUtcNow())
            );

    private static Money Validate(CreatePaymentCommand command)
    {
        var errors = new Dictionary<string, string[]>();

        if (!string.Equals(command.Currency, Money.Currency, StringComparison.Ordinal))
        {
            errors["currency"] = [$"Only {Money.Currency} is supported."];
        }

        if (!Money.TryFromDecimal(command.Amount, out var amount))
        {
            errors["amount"] = [$"Amount must have at most {Money.Scale} decimal places."];
        }
        else if (!amount.IsPositive)
        {
            errors["amount"] = ["Amount must be greater than zero."];
        }

        return errors.Count > 0 ? throw new RequestValidationException(errors) : amount;
    }

    private static DomainException KeyReused(string key) =>
        new("idempotency_key_reused", $"Idempotency key '{key}' was already used for a different request.");

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Idempotency record for key {Key} (payment {PaymentId}) was not updated with the response"
    )]
    private static partial void LogResponseNotStored(ILogger logger, string key, Guid paymentId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Provider gave no definite answer for payment {PaymentId}; marked Unknown"
    )]
    private static partial void LogProviderUnavailable(ILogger logger, Exception exception, Guid paymentId);
}
