using Microsoft.EntityFrameworkCore;
using Payment.Application.Persistence;
using Payment.Domain.Partners;

namespace Payment.Application.Identities;

public sealed record OperatorIdentity(string Code, string Name);

public sealed record PartnerIdentity(string Code, string Name, IReadOnlyList<OperatorIdentity> Operators);

/// <summary>
/// Lists the simulated identities for the dashboard's partner/operator switcher (spec §5).
/// Development aid, not an authentication mechanism.
/// </summary>
public sealed class IdentityQueries(PaymentsDbContext db)
{
    public async Task<IReadOnlyList<PartnerIdentity>> ListAsync(CancellationToken cancellationToken)
    {
        var partners = await db.Partners.AsNoTracking().OrderBy(p => p.Code).ToListAsync(cancellationToken);
        var operators = await db
            .Operators.AsNoTracking()
            .Where(o => o.Code != Operator.SystemCode) // not a dashboard user
            .OrderBy(o => o.Code)
            .ToListAsync(cancellationToken);

        return partners
            .Select(p => new PartnerIdentity(
                p.Code,
                p.Name,
                operators.Where(o => o.PartnerId == p.Id).Select(o => new OperatorIdentity(o.Code, o.Name)).ToList()
            ))
            .ToList();
    }
}
