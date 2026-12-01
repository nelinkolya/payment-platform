namespace Payment.Application.Abstractions;

/// <summary>Count and sum of amounts for one status.</summary>
public sealed record StatusTotal(string Status, int Count, decimal Total);

/// <summary>
/// Grouped totals computed by the database (GROUP BY), never by loading rows: the stats row must stay cheap on a
/// table of a million payments (phase 5b).
/// </summary>
public interface IPaymentStatistics
{
    Task<IReadOnlyList<StatusTotal>> PaymentTotalsAsync(int partnerId, CancellationToken cancellationToken);

    Task<IReadOnlyList<StatusTotal>> RefundTotalsAsync(int partnerId, CancellationToken cancellationToken);
}
