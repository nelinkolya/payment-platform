using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Payment.Application.Abstractions;
using Payment.Application.Common;
using Payment.Application.Idempotency;
using Payment.Application.Messaging;
using Payment.Application.Notifications;
using Payment.Application.Persistence;
using Payment.Domain;
using Payment.Domain.Payments;

namespace Payment.Application.Payments;

/// <param name="Faster">The provider's faster route (phase 6c): decided without the processing delay.</param>
public sealed record CreatePaymentCommand(int ObligationId, decimal Amount, string? Currency, bool Faster = false);

/// <summary>POST /api/payments.</summary>
/// <remarks>
/// <para>
/// Idempotent by <c>Idempotency-Key</c>: the key record, the reservation and the payment are created in one
/// transaction, and a unique index (not a check-then-insert) decides which of two identical requests wins
/// (docs/scenarios/idempotency.md). Validation errors and business refusals roll back, so they do not
/// consume the key.
/// </para>
/// <para>
/// The submission to the provider is a transactional outbox message written in the same transaction
/// (ADR 0006): a crash after the commit cannot leave the payment unsubmitted.
/// </para>
/// <para>
/// The reservation is one conditional UPDATE (ADR 0004). The key row is inserted before it, so an identical
/// concurrent request waits on the key, not on the obligation: it then replays instead of seeing the winner's
/// reservation and wrongly answering "insufficient amount".
/// </para>
/// </remarks>
public sealed class CreatePaymentHandler(
    PaymentsDbContext db,
    ICurrentIdentity identity,
    ObligationBalances balances,
    IdempotencyStore idempotency,
    OutboxDispatcher dispatcher,
    IOptions<OutboxOptions> outboxOptions,
    TimeProvider time
)
{
    private const string Operation = IdempotencyKeys.CreatePaymentOperation;
    private const int MaxAttempts = 3;

    public static string LocationOf(Guid paymentId) => $"/api/payments/{paymentId}";

    public async Task<IdempotentOutcome<PaymentDetails>> HandleAsync(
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
        var earlier = await idempotency.FindLiveAsync(Operation, key, cancellationToken);
        Money amount;
        try
        {
            amount = Validate(command);
        }
        catch (RequestValidationException) when (earlier is not null)
        {
            throw IdempotencyStore.KeyReused(key);
        }
        var fingerprint = IdempotencyKeys.CreatePaymentFingerprint(
            command.ObligationId,
            amount,
            Money.Currency,
            command.Faster
        );

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            // Fast path for repeats. Only an optimization: correctness comes from the unique index below.
            var existing = attempt == 1 ? earlier : await idempotency.FindLiveAsync(Operation, key, cancellationToken);
            if (existing is not null)
            {
                return await IdempotencyStore.ReplayAsync(
                    existing,
                    fingerprint,
                    (id, ct) => PaymentQueries.GetDetailsAsync(db, identity.PartnerId, id, ct),
                    LocationOf,
                    cancellationToken
                );
            }

            var created = await TryReserveAndCreateAsync(
                command.ObligationId,
                operatorId,
                amount,
                command.Faster,
                key,
                fingerprint,
                cancellationToken
            );
            if (created is null)
            {
                continue; // an identical request won the key meanwhile: replay its record
            }

            var (payment, outboxId) = created.Value;

            // The commit already guarantees the submission (outbox). Dispatch it now so the client usually sees
            // Processing at once; if this process dies here, the background worker submits it instead.
            // Not cancellable by the client: once the payment exists, abandoning the call helps nobody.
            if (outboxOptions.Value.DispatchInline)
            {
                await dispatcher.DispatchAsync(outboxId, CancellationToken.None);
            }

            var details = await PaymentQueries.GetDetailsAsync(
                db,
                identity.PartnerId,
                payment.Id,
                CancellationToken.None
            ) ?? throw new InvalidOperationException($"Payment {payment.Id} disappeared after creation.");
            var location = LocationOf(details.Id);
            await idempotency.StoreCreatedAsync(Operation, key, details.Id, details, location);
            return new IdempotentOutcome<PaymentDetails>.Created(details, location);
        }

        throw new InvalidOperationException(
            $"Could not register idempotency key '{key}' after {MaxAttempts} attempts."
        );
    }

    /// <summary>
    /// One transaction: key record, reservation, payment. Returns null if an identical request registered
    /// the key first (SQL Server 2601/2627 on the unique index): the caller then replays the winner.
    /// </summary>
    private async Task<(CustomerPayment Payment, long OutboxId)?> TryReserveAndCreateAsync(
        int obligationId,
        int operatorId,
        Money amount,
        bool faster,
        string key,
        byte[] fingerprint,
        CancellationToken cancellationToken
    )
    {
        for (var attempt = 1; ; attempt++)
        {
            db.ChangeTracker.Clear();
            var now = time.GetUtcNow();
            var payment = CustomerPayment.CreateReserved(
                identity.PartnerId,
                obligationId,
                operatorId,
                amount,
                now,
                faster
            );

            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            // 1. Claim the key first: an identical concurrent request blocks here until we finish.
            if (!await idempotency.TryClaimAsync(Operation, key, fingerprint, payment.Id, now, cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                db.ChangeTracker.Clear();
                return null;
            }

            // 2. Reserve atomically, 3. insert the payment.
            if (await balances.TryReserveAsync(identity.PartnerId, obligationId, amount, cancellationToken))
            {
                db.Payments.Add(payment);
                // 4. The submission to the provider, as an outbox message in the same transaction.
                var outboxSettings = outboxOptions.Value;
                var message = new OutboxMessage(
                    OutboxMessage.SubmitPayment,
                    payment.Id,
                    now,
                    dueAt: outboxSettings.DispatchInline ? now + outboxSettings.InlineGrace : now
                );
                db.OutboxMessages.Add(message);
                Notifications.Notifications.Add(
                    db,
                    identity.PartnerId,
                    ChangeKinds.Payments | ChangeKinds.Obligations,
                    now
                );
                await db.SaveChangesAsync(cancellationToken);
                // Not the request token: a commit cancelled mid-way can still succeed on the server, and then
                // the provider would never be called while the key keeps answering 202.
                await transaction.CommitAsync(CancellationToken.None);
                return (payment, message.Id);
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
}
