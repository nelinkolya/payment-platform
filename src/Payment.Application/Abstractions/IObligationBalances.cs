using Payment.Domain;
using Payment.Domain.Obligations;

namespace Payment.Application.Abstractions;

/// <summary>
/// Concurrency-safe access to an obligation's balance (ADR 0004, docs/scenarios/lost-update.md).
/// Both members must run inside the caller's transaction.
/// </summary>
public interface IObligationBalances
{
    /// <summary>
    /// Reserves <paramref name="amount"/> with one conditional UPDATE: succeeds only if the obligation
    /// belongs to the partner, is active and has at least that much available — checked and changed
    /// atomically, so no concurrent request can act on a stale balance. False when nothing was reserved.
    /// </summary>
    Task<bool> TryReserveAsync(int partnerId, int obligationId, Money amount, CancellationToken cancellationToken);

    /// <summary>
    /// Loads the obligation for update (<c>UPDLOCK</c>): other writers wait until the transaction ends,
    /// and the row read is the latest committed version even under READ COMMITTED SNAPSHOT.
    /// </summary>
    Task<Obligation?> LockAsync(int obligationId, CancellationToken cancellationToken);
}
