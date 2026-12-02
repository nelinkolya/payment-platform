using Microsoft.EntityFrameworkCore;
using Payment.Application.Abstractions;
using Payment.Application.Persistence;
using Payment.Domain.Partners;

namespace Payment.Api.Identity;

/// <summary>Request-scoped identity, filled by <see cref="PartnerIdentityFilter"/>.</summary>
internal sealed class CurrentIdentity : ICurrentIdentity
{
    private int? _partnerId;

    public int PartnerId =>
        _partnerId ?? throw new InvalidOperationException("The partner identity was not resolved for this endpoint.");

    public int? OperatorId { get; private set; }

    public void Set(int partnerId, int? operatorId)
    {
        _partnerId = partnerId;
        OperatorId = operatorId;
    }
}

/// <summary>
/// Resolves X-Partner-Id / X-Operator-Id (spec §5). A simulation, not authentication.
/// </summary>
internal sealed class PartnerIdentityFilter(PaymentsDbContext db, CurrentIdentity identity) : IEndpointFilter
{
    public const string PartnerHeader = "X-Partner-Id";
    public const string OperatorHeader = "X-Operator-Id";

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var request = context.HttpContext.Request;
        var cancellationToken = context.HttpContext.RequestAborted;

        var partnerCode = request.Headers[PartnerHeader].ToString().Trim();
        if (partnerCode.Length == 0)
        {
            return Problems.Unauthorized("partner_required", $"The {PartnerHeader} header is required.");
        }

        // Comparison is case-insensitive through the database's default collation.
        var partner = await db
            .Partners.AsNoTracking()
            .Where(p => p.Code == partnerCode)
            .Select(p => new { p.Id })
            .SingleOrDefaultAsync(cancellationToken);
        if (partner is null)
        {
            return Problems.Unauthorized("unknown_partner", $"Partner '{partnerCode}' is not known.");
        }

        int? operatorId = null;
        var operatorCode = request.Headers[OperatorHeader].ToString().Trim();
        if (operatorCode.Length > 0)
        {
            operatorId = await db
                .Operators.AsNoTracking()
                .Where(o => o.PartnerId == partner.Id && o.Code == operatorCode && o.Code != Operator.SystemCode)
                .Select(o => (int?)o.Id)
                .SingleOrDefaultAsync(cancellationToken);
            if (operatorId is null)
            {
                return Problems.Forbidden(
                    "operator_not_in_partner",
                    $"Operator '{operatorCode}' does not belong to partner '{partnerCode}'."
                );
            }
        }

        identity.Set(partner.Id, operatorId);
        return await next(context);
    }
}
