using Payment.Domain;
using Payment.Domain.Customers;
using Payment.Domain.Obligations;
using Payment.Domain.Partners;

namespace Payment.Application.Persistence;

/// <summary>
/// Reference data shipped with the schema (migrations). Partners and operators have no CRUD (spec §5);
/// customers and obligations here are a starting set for the dashboard and the E2E tests.
/// Seeded ids are below 1000; identity columns for new rows start at 1000.
/// </summary>
internal static class SeedData
{
    private static readonly DateTimeOffset SeededAt = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    public const int AcmePartnerId = 1;
    public const int GlobexPartnerId = 2;

    public static Partner[] Partners =>
        [new(AcmePartnerId, "acme", "Acme Lending"), new(GlobexPartnerId, "globex", "Globex Finance")];

    public static Operator[] Operators =>
        [
            new(1, AcmePartnerId, "alice", "Alice Walker"),
            new(2, AcmePartnerId, "bob", "Bob Martinez"),
            new(3, GlobexPartnerId, "carol", "Carol Nguyen"),
            // Scheduled debits are made by the system, on behalf of each partner (ADR 0016).
            new(AcmeSystemOperatorId, AcmePartnerId, Operator.SystemCode, "Scheduled collection"),
            new(GlobexSystemOperatorId, GlobexPartnerId, Operator.SystemCode, "Scheduled collection"),
        ];

    public const int AcmeSystemOperatorId = 4;
    public const int GlobexSystemOperatorId = 5;

    public static Customer[] Customers =>
        [
            new(1, AcmePartnerId, "John Carter", "john.carter@example.com"),
            new(2, AcmePartnerId, "Maria Lopez", "maria.lopez@example.com"),
            new(3, AcmePartnerId, "David Kim", "david.kim@example.com"),
            new(4, GlobexPartnerId, "Sarah Thompson", "sarah.thompson@example.com"),
        ];

    public static Obligation[] Obligations =>
        [
            new(1, AcmePartnerId, 1, "LN-1001", Money.FromDecimal(1000.00m), SeededAt),
            new(2, AcmePartnerId, 2, "LN-1002", Money.FromDecimal(2500.00m), SeededAt),
            new(3, AcmePartnerId, 3, "LN-1003", Money.FromDecimal(750.50m), SeededAt),
            new(4, GlobexPartnerId, 4, "GX-2001", Money.FromDecimal(1200.00m), SeededAt),
        ];
}
