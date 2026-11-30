namespace Payment.Application.Abstractions;

/// <summary>
/// Claiming outbox messages safely when several dispatchers (requests, workers, instances) compete. A claim
/// returns a fresh token; every later update of the message must present it (ADR 0006).
/// </summary>
public interface IOutboxStore
{
    /// <summary>Claims one message by id if it is unprocessed and not leased to another dispatcher.</summary>
    Task<Guid?> TryClaimAsync(long messageId, TimeSpan lease, CancellationToken cancellationToken);

    /// <summary>
    /// Claims the oldest due message, skipping rows other dispatchers have locked (<c>READPAST</c>), so
    /// concurrent workers never take the same message within its lease. One at a time: each claim gets a
    /// full lease for one provider call.
    /// </summary>
    Task<(long Id, Guid Token)?> ClaimNextDueAsync(TimeSpan lease, CancellationToken cancellationToken);
}
