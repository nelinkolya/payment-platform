using Microsoft.EntityFrameworkCore;
using Payment.Application.Abstractions;
using Payment.Application.Common;
using Payment.Application.Persistence;
using Payment.Domain.Obligations;

namespace Payment.Application.Obligations;

public sealed record ObligationSummary(
    int Id,
    string Reference,
    int CustomerId,
    string CustomerName,
    ObligationStatus Status,
    decimal PrincipalAmount,
    decimal OutstandingAmount,
    decimal ReservedAmount,
    decimal AvailableAmount,
    string Currency
);

public sealed record ListObligationsQuery(ObligationStatus? Status, int? Page, int? PageSize);

public sealed class ObligationQueries(PaymentsDbContext db, ICurrentIdentity identity)
{
    public async Task<PagedResult<ObligationSummary>> ListAsync(
        ListObligationsQuery query,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(query);
        var (page, pageSize) = Paging.Normalize(query.Page, query.PageSize);

        var obligations = db.Obligations.AsNoTracking().Where(o => o.PartnerId == identity.PartnerId);
        if (query.Status is { } status)
        {
            obligations = obligations.Where(o => o.Status == status);
        }

        var total = await obligations.CountAsync(cancellationToken);
        var rows = await (
            from o in obligations.OrderBy(o => o.Reference).ThenBy(o => o.Id).Skip((page - 1) * pageSize).Take(pageSize)
            join c in db.Customers on o.CustomerId equals c.Id
            select new { Obligation = o, c.FullName }
        ).ToListAsync(cancellationToken);

        return new PagedResult<ObligationSummary>(
            rows.Select(r => Map(r.Obligation, r.FullName)).ToList(),
            page,
            pageSize,
            total
        );
    }

    public async Task<ObligationSummary> GetAsync(int id, CancellationToken cancellationToken)
    {
        var row = await (
            from o in db.Obligations.AsNoTracking()
            where o.Id == id && o.PartnerId == identity.PartnerId
            join c in db.Customers on o.CustomerId equals c.Id
            select new { Obligation = o, c.FullName }
        ).SingleOrDefaultAsync(cancellationToken) ?? throw new NotFoundException($"Obligation {id} was not found.");

        return Map(row.Obligation, row.FullName);
    }

    private static ObligationSummary Map(Obligation o, string customerName) =>
        new(
            o.Id,
            o.Reference,
            o.CustomerId,
            customerName,
            o.Status,
            o.PrincipalAmount.Amount,
            o.OutstandingAmount.Amount,
            o.ReservedAmount.Amount,
            o.AvailableAmount.Amount,
            Domain.Money.Currency
        );
}
