using Microsoft.EntityFrameworkCore;
using Payment.Application.Abstractions;
using Payment.Application.Common;
using Payment.Application.Persistence;
using Payment.Domain.Mandates;

namespace Payment.Application.Mandates;

/// <summary>GET /api/obligations/{id}/mandate: the obligation's latest mandate.</summary>
public sealed record MandateDetails(
    Guid Id,
    int ObligationId,
    MandateStatus Status,
    string AccountLast4,
    string? ProviderMandateId,
    string? FailureReason,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    string? RevokedBy,
    DateTimeOffset? RevokedAt,
    DateTimeOffset? ProviderRevokedAt,
    DateTimeOffset UpdatedAt
);

public sealed class MandateQueries(PaymentsDbContext db, ICurrentIdentity identity)
{
    public async Task<MandateDetails> GetByObligationAsync(int obligationId, CancellationToken cancellationToken)
    {
        var mandateId = await LatestIdAsync(db, identity.PartnerId, obligationId, cancellationToken)
            ?? throw new NotFoundException($"Obligation {obligationId} has no mandate.");
        return await GetDetailsAsync(db, identity.PartnerId, mandateId, cancellationToken)
            ?? throw new NotFoundException($"Obligation {obligationId} has no mandate.");
    }

    /// <summary>The obligation's live mandate if there is one, otherwise its newest.</summary>
    internal static Task<Guid?> LatestIdAsync(
        PaymentsDbContext db,
        int partnerId,
        int obligationId,
        CancellationToken cancellationToken
    ) =>
        db
            .Mandates.AsNoTracking()
            .Where(m => m.ObligationId == obligationId && m.PartnerId == partnerId)
            // The live one first (at most one, by the unique index), then the newest. CreatedAt alone is not
            // enough: it is taken before the obligation lock, so a request that waited can commit a live mandate
            // with an older timestamp than a failed one that went first.
            .OrderByDescending(m => m.Status == MandateStatus.Pending || m.Status == MandateStatus.Active)
            .ThenByDescending(m => m.CreatedAt)
            .Select(m => (Guid?)m.Id)
            .FirstOrDefaultAsync(cancellationToken);

    public static async Task<MandateDetails?> GetDetailsAsync(
        PaymentsDbContext db,
        int partnerId,
        Guid mandateId,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(db);
        return await (
            from m in db.Mandates.AsNoTracking()
            where m.Id == mandateId && m.PartnerId == partnerId
            join created in db.Operators on m.CreatedByOperatorId equals created.Id
            join revoked in db.Operators on m.RevokedByOperatorId equals (int?)revoked.Id into revokers
            from revoked in revokers.DefaultIfEmpty()
            select new MandateDetails(
                m.Id,
                m.ObligationId,
                m.Status,
                m.AccountLast4,
                m.ProviderMandateId,
                m.FailureReason,
                created.Code,
                m.CreatedAt,
                revoked == null ? null : revoked.Code,
                m.RevokedAt,
                m.ProviderRevokedAt,
                m.UpdatedAt
            )
        ).SingleOrDefaultAsync(cancellationToken);
    }
}
