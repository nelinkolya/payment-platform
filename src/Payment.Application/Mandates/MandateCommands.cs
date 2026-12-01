using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Payment.Application.Abstractions;
using Payment.Application.Common;
using Payment.Application.Idempotency;
using Payment.Application.Messaging;
using Payment.Application.Persistence;
using Payment.Domain;
using Payment.Domain.Mandates;
using Payment.Domain.Obligations;

namespace Payment.Application.Mandates;

public sealed record CreateMandateCommand(string? AccountLast4);

/// <summary>
/// POST /api/obligations/{id}/mandate and POST …/mandate/revoke (ADR 0015).
/// </summary>
/// <remarks>
/// <para>
/// Creating: the idempotency contract (key row first), then the mandate and its <c>register-mandate</c> outbox
/// message in one transaction. The provider is called after the commit, never inside it; the mandate is
/// Pending until it answers. One live mandate per obligation is decided by a filtered unique index.
/// </para>
/// <para>
/// Revoking: effective at once, under the obligation's lock (the same lock automatic debits will take, so a
/// debit and a revocation cannot interleave); the provider is told through a <c>revoke-mandate</c> message.
/// </para>
/// </remarks>
public sealed class MandateCommands(
    PaymentsDbContext db,
    ICurrentIdentity identity,
    ObligationBalances balances,
    IdempotencyStore idempotency,
    OutboxDispatcher dispatcher,
    IOptions<OutboxOptions> outboxOptions,
    TimeProvider time
)
{
    private const string Operation = IdempotencyKeys.CreateMandateOperation;
    private const int MaxAttempts = 3;

    public static string LocationOf(int obligationId) => $"/api/obligations/{obligationId}/mandate";

    public async Task<IdempotentOutcome<MandateDetails>> CreateAsync(
        int obligationId,
        CreateMandateCommand command,
        string? idempotencyKey,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(command);
        var operatorId = identity.OperatorId ?? throw new OperatorRequiredException();
        var key = IdempotencyKeys.Validate(idempotencyKey);
        var accountLast4 = command.AccountLast4 ?? "";
        var fingerprint = IdempotencyKeys.CreateMandateFingerprint(obligationId, accountLast4);

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            if (await idempotency.FindLiveAsync(Operation, key, cancellationToken) is { } existing)
            {
                return await IdempotencyStore.ReplayAsync(
                    existing,
                    fingerprint,
                    (id, ct) => MandateQueries.GetDetailsAsync(db, identity.PartnerId, id, ct),
                    _ => LocationOf(obligationId),
                    cancellationToken
                );
            }

            if (
                await TryCreateAsync(obligationId, accountLast4, operatorId, key, fingerprint, cancellationToken)
                is not { } created
            )
            {
                continue; // an identical request won the key meanwhile: replay its record
            }

            // The commit already guarantees the registration (outbox); dispatch now so the client usually sees
            // Active at once. Not cancellable: the mandate exists either way.
            if (outboxOptions.Value.DispatchInline)
            {
                await dispatcher.DispatchAsync(created.OutboxId, CancellationToken.None);
            }

            var details = await MandateQueries.GetDetailsAsync(
                db,
                identity.PartnerId,
                created.MandateId,
                CancellationToken.None
            ) ?? throw new InvalidOperationException($"Mandate {created.MandateId} disappeared after creation.");
            var location = LocationOf(obligationId);
            await idempotency.StoreCreatedAsync(Operation, key, details.Id, details, location);
            return new IdempotentOutcome<MandateDetails>.Created(details, location);
        }

        throw new InvalidOperationException(
            $"Could not register idempotency key '{key}' after {MaxAttempts} attempts."
        );
    }

    /// <summary>Revokes the obligation's latest mandate. Revoking a revoked one answers it as it is.</summary>
    public async Task<MandateDetails> RevokeAsync(int obligationId, CancellationToken cancellationToken)
    {
        var operatorId = identity.OperatorId ?? throw new OperatorRequiredException();
        db.ChangeTracker.Clear();
        long? outboxId = null;
        Guid mandateId;

        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            await LockOwnObligationAsync(obligationId, cancellationToken);
            mandateId = await MandateQueries.LatestIdAsync(db, identity.PartnerId, obligationId, cancellationToken)
                ?? throw new NotFoundException($"Obligation {obligationId} has no mandate.");
            // Read under the obligation's lock: no other revocation can be between this read and the write.
            var mandate = await db.Mandates.SingleAsync(m => m.Id == mandateId, cancellationToken);
            var now = time.GetUtcNow();
            if (mandate.Revoke(operatorId, now))
            {
                var message = OutboxMessage.ForMandate(OutboxMessage.RevokeMandate, mandate.Id, now, DueAt(now));
                db.OutboxMessages.Add(message);
                await db.SaveChangesAsync(cancellationToken);
                outboxId = message.Id;
            }

            await transaction.CommitAsync(CancellationToken.None);
        }

        if (outboxId is { } id && outboxOptions.Value.DispatchInline)
        {
            await dispatcher.DispatchAsync(id, CancellationToken.None);
        }

        return await MandateQueries.GetDetailsAsync(db, identity.PartnerId, mandateId, CancellationToken.None)
            ?? throw new InvalidOperationException($"Mandate {mandateId} disappeared after revocation.");
    }

    /// <summary>One transaction: key record, obligation lock, mandate, outbox message. Null if the key was taken.</summary>
    private async Task<(Guid MandateId, long OutboxId)?> TryCreateAsync(
        int obligationId,
        string accountLast4,
        int operatorId,
        string key,
        byte[] fingerprint,
        CancellationToken cancellationToken
    )
    {
        db.ChangeTracker.Clear();
        var now = time.GetUtcNow();
        // invalid_account (400) before anything is written.
        var mandate = Mandate.Create(identity.PartnerId, obligationId, accountLast4, operatorId, now);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await idempotency.TryClaimAsync(Operation, key, fingerprint, mandate.Id, now, cancellationToken))
        {
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear();
            return null;
        }

        var obligation = await LockOwnObligationAsync(obligationId, cancellationToken);
        if (obligation.Status != ObligationStatus.Active)
        {
            throw new DomainException(
                "obligation_not_active",
                $"Obligation {obligation.Reference} is {obligation.Status}."
            );
        }

        db.Mandates.Add(mandate);
        var message = OutboxMessage.ForMandate(OutboxMessage.RegisterMandate, mandate.Id, now, DueAt(now));
        db.OutboxMessages.Add(message);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (SqlServerErrors.IsUniqueKeyViolation(ex))
        {
            // The key row is ours, so this is the one-live-mandate index. The rollback frees the key too.
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear();
            throw new DomainException(
                "mandate_already_exists",
                $"Obligation {obligationId} already has a pending or active mandate; revoke it first."
            );
        }

        await transaction.CommitAsync(CancellationToken.None);
        return (mandate.Id, message.Id);
    }

    private async Task<Obligation> LockOwnObligationAsync(int obligationId, CancellationToken cancellationToken)
    {
        var obligation = await balances.LockAsync(obligationId, cancellationToken);
        return obligation is null || obligation.PartnerId != identity.PartnerId
            ? throw new NotFoundException($"Obligation {obligationId} was not found.")
            : obligation;
    }

    private DateTimeOffset DueAt(DateTimeOffset now) =>
        outboxOptions.Value.DispatchInline ? now + outboxOptions.Value.InlineGrace : now;
}
