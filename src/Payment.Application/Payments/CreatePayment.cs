using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Payment.Application.Abstractions;
using Payment.Application.Common;
using Payment.Domain;
using Payment.Domain.Payments;

namespace Payment.Application.Payments;

public sealed record CreatePaymentCommand(int ObligationId, decimal Amount, string? Currency);

/// <summary>POST /api/payments.</summary>
/// <remarks>
/// The reservation is one conditional UPDATE inside the transaction that inserts the payment (ADR 0004):
/// concurrent requests cannot over-reserve an obligation (docs/scenarios/lost-update.md).
/// No idempotency yet (phase 3): a repeated POST creates a second payment.
/// </remarks>
public sealed partial class CreatePaymentHandler(
    IApplicationDbContext db,
    ICurrentIdentity identity,
    IObligationBalances balances,
    PaymentCompletion completion,
    IPaymentProviderClient provider,
    TimeProvider time,
    ILogger<CreatePaymentHandler> logger
)
{
    public async Task<PaymentDetails> HandleAsync(CreatePaymentCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var operatorId = identity.OperatorId ?? throw new OperatorRequiredException();
        var amount = Validate(command);

        // 1. Reserve and create the payment in one local transaction, before calling the provider.
        var payment = await ReserveAndCreateAsync(command.ObligationId, operatorId, amount, cancellationToken);

        // 2. Call the provider outside any transaction. Not cancellable by the client: once the
        //    payment exists, abandoning the call half-way would only create more Unknown payments.
        await SubmitToProviderAsync(payment);

        return await PaymentQueries.GetDetailsAsync(db, identity.PartnerId, payment.Id, CancellationToken.None)
            ?? throw new InvalidOperationException($"Payment {payment.Id} disappeared after creation.");
    }

    private async Task<CustomerPayment> ReserveAndCreateAsync(
        int obligationId,
        int operatorId,
        Money amount,
        CancellationToken cancellationToken
    )
    {
        for (var attempt = 1; ; attempt++)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

            if (await balances.TryReserveAsync(identity.PartnerId, obligationId, amount, cancellationToken))
            {
                var payment = CustomerPayment.CreateReserved(
                    identity.PartnerId,
                    obligationId,
                    operatorId,
                    amount,
                    time.GetUtcNow()
                );
                db.Payments.Add(payment);
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return payment;
            }

            await transaction.RollbackAsync(cancellationToken);
            await ThrowIfNotReservableAsync(obligationId, amount, cancellationToken);

            // The rule says it fits now: a concurrent payment failed between the UPDATE and the read.
            if (attempt == MaxReserveAttempts)
            {
                throw new DomainException(
                    "insufficient_available_amount",
                    $"Payment of {amount} could not be reserved on obligation {obligationId}; please retry."
                );
            }
        }
    }

    private const int MaxReserveAttempts = 3;

    /// <summary>
    /// The conditional UPDATE matched no row. Let the domain rule say why, from the current state, so the
    /// client gets the same error codes as before (404, obligation_not_active, insufficient_available_amount).
    /// Returns normally only if the payment would fit after all.
    /// </summary>
    private async Task ThrowIfNotReservableAsync(int obligationId, Money amount, CancellationToken cancellationToken)
    {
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
                    await FailRejectedAsync(payment.Id, rejected.Reason);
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

    /// <summary>The provider refused the payment: fail it and release its reservation.</summary>
    private Task<bool> FailRejectedAsync(Guid paymentId, string reason) =>
        completion.CompleteAsync(paymentId, succeeded: false, null, reason, CancellationToken.None);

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

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Provider gave no definite answer for payment {PaymentId}; marked Unknown"
    )]
    private static partial void LogProviderUnavailable(ILogger logger, Exception exception, Guid paymentId);
}
