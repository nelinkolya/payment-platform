using Microsoft.EntityFrameworkCore;
using Payment.Application.Abstractions;
using Payment.Application.Common;
using Payment.Application.Persistence;
using Payment.Domain.Refunds;

namespace Payment.Application.Refunds;

public sealed record RefundDetails(
    Guid Id,
    Guid PaymentId,
    RefundStatus Status,
    decimal Amount,
    string Currency,
    string CreatedBy,
    string? ProviderRefundId,
    string? FailureReason,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt
);

/// <summary>Read side of refunds, always scoped to the calling partner.</summary>
public sealed class RefundQueries(PaymentsDbContext db, ICurrentIdentity identity)
{
    public async Task<RefundDetails> GetAsync(Guid id, CancellationToken cancellationToken) =>
        await GetDetailsAsync(db, identity.PartnerId, id, cancellationToken)
        ?? throw new NotFoundException($"Refund {id} was not found.");

    internal static async Task<RefundDetails?> GetDetailsAsync(
        PaymentsDbContext db,
        int partnerId,
        Guid id,
        CancellationToken cancellationToken
    )
    {
        var row = await (
            from r in db.Refunds.AsNoTracking()
            where r.Id == id && r.PartnerId == partnerId
            join op in db.Operators on r.CreatedByOperatorId equals op.Id
            select new { Refund = r, op.Code }
        ).SingleOrDefaultAsync(cancellationToken);

        return row is null
            ? null
            : new RefundDetails(
                row.Refund.Id,
                row.Refund.PaymentId,
                row.Refund.Status,
                row.Refund.Amount.Amount,
                row.Refund.Currency,
                row.Code,
                row.Refund.ProviderRefundId,
                row.Refund.FailureReason,
                row.Refund.CreatedAt,
                row.Refund.UpdatedAt
            );
    }
}
