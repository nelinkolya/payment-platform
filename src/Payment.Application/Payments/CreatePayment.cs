using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Payment.Application.Abstractions;
using Payment.Application.Common;
using Payment.Domain;
using Payment.Domain.Payments;

namespace Payment.Application.Payments;

public sealed record CreatePaymentCommand(int ObligationId, decimal Amount, string? Currency);

/// <summary>
/// POST /api/payments. Phase 1: deliberately naive.
/// </summary>
/// <remarks>
/// The balance is checked and reserved in memory, then saved (read → modify → SaveChanges) with no
/// concurrency control, so concurrent requests can over-reserve an obligation. That lost update is
/// what phase 2 reproduces and fixes. There is no idempotency either (phase 3): a repeated POST
/// creates a second payment.
/// </remarks>
public sealed partial class CreatePaymentHandler(
    IApplicationDbContext db,
    ICurrentIdentity identity,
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

        var obligation = await db.Obligations.SingleOrDefaultAsync(
            o => o.Id == command.ObligationId && o.PartnerId == identity.PartnerId,
            cancellationToken
        ) ?? throw new NotFoundException($"Obligation {command.ObligationId} was not found.");

        // 1. Reserve and create the payment in one SaveChanges, before calling the provider.
        var payment = CustomerPayment.Create(obligation, operatorId, amount, time.GetUtcNow());
        db.Payments.Add(payment);
        await db.SaveChangesAsync(cancellationToken);

        // 2. Call the provider outside any transaction. Not cancellable by the client: once the
        //    payment exists, abandoning the call half-way would only create more Unknown payments.
        await SubmitToProviderAsync(payment);

        return await PaymentQueries.GetDetailsAsync(db, identity.PartnerId, payment.Id, CancellationToken.None)
            ?? throw new InvalidOperationException($"Payment {payment.Id} disappeared after creation.");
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
                    await FailRejectedAsync(payment.Id, payment.ObligationId, rejected.Reason);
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

    /// <summary>
    /// The provider refused the payment: fail it and release its reservation.
    /// </summary>
    /// <remarks>
    /// The entities tracked since before the HTTP call are stale: a webhook for another payment of the same
    /// obligation may have settled in the meantime, and EF does not refresh tracked entities on a new query.
    /// Writing the stale balance back would resurrect that reservation, so re-read both rows first.
    /// (Concurrent writers are still unprotected: that is phase 2.)
    /// </remarks>
    private async Task FailRejectedAsync(Guid paymentId, int obligationId, string reason)
    {
        db.ChangeTracker.Clear();
        var payment = await db.Payments.SingleAsync(p => p.Id == paymentId);
        var obligation = await db.Obligations.SingleAsync(o => o.Id == obligationId);
        if (payment.Complete(obligation, succeeded: false, null, reason, time.GetUtcNow()))
        {
            await db.SaveChangesAsync();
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

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Provider gave no definite answer for payment {PaymentId}; marked Unknown"
    )]
    private static partial void LogProviderUnavailable(ILogger logger, Exception exception, Guid paymentId);
}
