using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Payment.Application.Abstractions;
using Payment.Application.Common;
using Payment.Application.Persistence;
using Payment.Domain;

namespace Payment.Application.Idempotency;

/// <summary>What an idempotent POST answers (docs/api-contracts/idempotency.md).</summary>
public abstract record IdempotentOutcome<T>
    where T : class
{
    /// <summary>201: this request created the resource.</summary>
    public sealed record Created(T Resource, string Location) : IdempotentOutcome<T>;

    /// <summary>A repeat of a completed request: the stored response, exactly as first sent.</summary>
    public sealed record Replayed(int StatusCode, string Body, string? Location) : IdempotentOutcome<T>;

    /// <summary>202: a repeat while the first request is still in progress; the resource's current state.</summary>
    public sealed record InProgress(T Resource, string Location) : IdempotentOutcome<T>;
}

/// <summary>
/// The idempotency-key record of one (partner, operation, key), shared by every idempotent command. Uniqueness
/// comes from the unique index, never from a check before inserting (docs/scenarios/idempotency.md): the
/// "find" here is only a fast path for repeats; <see cref="TryClaimAsync"/> is what decides.
/// </summary>
public sealed partial class IdempotencyStore(
    PaymentsDbContext db,
    ICurrentIdentity identity,
    IOptions<IdempotencyOptions> options,
    TimeProvider time,
    ILogger<IdempotencyStore> logger
)
{
    /// <summary>
    /// The key's record if it exists and has not expired; an expired one is deleted. Only completed records
    /// expire: an in-progress record (e.g. the process crashed before the response was stored) keeps its key
    /// taken, otherwise a retry after the retention would create a second resource.
    /// </summary>
    public async Task<IdempotencyRecord?> FindLiveAsync(
        string operation,
        string key,
        CancellationToken cancellationToken
    )
    {
        var record = await db
            .IdempotencyRecords.AsNoTracking()
            .SingleOrDefaultAsync(
                r => r.PartnerId == identity.PartnerId && r.Operation == operation && r.Key == key,
                cancellationToken
            );

        if (record is null || record.Status != IdempotencyStatus.Completed || record.ExpiresAt > time.GetUtcNow())
        {
            return record;
        }

        // Past its retention the key is new again (contract). Delete only if it is still that expired row.
        await db
            .IdempotencyRecords.Where(r =>
                r.Id == record.Id && r.Status == IdempotencyStatus.Completed && r.ExpiresAt <= time.GetUtcNow()
            )
            .ExecuteDeleteAsync(cancellationToken);
        return null;
    }

    /// <summary>
    /// Answers a repeat: 409 for different content under the key, the stored response once completed,
    /// otherwise 202 with the resource's current state (<paramref name="load"/>).
    /// </summary>
    public static async Task<IdempotentOutcome<T>> ReplayAsync<T>(
        IdempotencyRecord record,
        byte[] fingerprint,
        Func<Guid, CancellationToken, Task<T?>> load,
        Func<Guid, string> locationOf,
        CancellationToken cancellationToken
    )
        where T : class
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(load);
        ArgumentNullException.ThrowIfNull(locationOf);

        if (!record.RequestHash.AsSpan().SequenceEqual(fingerprint))
        {
            throw KeyReused(record.Key);
        }

        if (record is { Status: IdempotencyStatus.Completed, ResponseStatusCode: { } status, ResponseBody: { } body })
        {
            return new IdempotentOutcome<T>.Replayed(status, body, record.ResponseLocation);
        }

        var current = await load(record.ResourceId, cancellationToken)
            ?? throw new InvalidOperationException(
                $"Idempotency key '{record.Key}' refers to missing resource {record.ResourceId}."
            );
        return new IdempotentOutcome<T>.InProgress(current, locationOf(record.ResourceId));
    }

    /// <summary>
    /// Claims the key inside the caller's transaction, as its first write: an identical concurrent request
    /// blocks on the unique index until this transaction ends. False if another request registered the key
    /// first (SQL Server 2601/2627); the caller then rolls back and replays the winner's record.
    /// </summary>
    public async Task<bool> TryClaimAsync(
        string operation,
        string key,
        byte[] fingerprint,
        Guid resourceId,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        db.IdempotencyRecords.Add(
            new IdempotencyRecord(
                identity.PartnerId,
                operation,
                key,
                fingerprint,
                resourceId,
                now,
                options.Value.Retention
            )
        );
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException ex) when (SqlServerErrors.IsUniqueKeyViolation(ex))
        {
            return false;
        }
    }

    /// <summary>
    /// Stores the 201 response for replays. Not cancellable: the resource exists, and a repeat must get the
    /// same answer. If the update misses, repeats see the record as in progress (202).
    /// </summary>
    public async Task StoreCreatedAsync<T>(string operation, string key, Guid resourceId, T response, string location)
    {
        var body = JsonSerializer.Serialize(response, JsonDefaults.Options);
        var now = time.GetUtcNow();
        var updated = await db
            .IdempotencyRecords.Where(r =>
                r.PartnerId == identity.PartnerId
                && r.Operation == operation
                && r.Key == key
                && r.ResourceId == resourceId
            )
            .ExecuteUpdateAsync(setters =>
                setters
                    .SetProperty(r => r.Status, IdempotencyStatus.Completed)
                    .SetProperty(r => r.ResponseStatusCode, 201)
                    .SetProperty(r => r.ResponseBody, body)
                    .SetProperty(r => r.ResponseLocation, location)
                    .SetProperty(r => r.CompletedAt, now)
                    .SetProperty(r => r.ExpiresAt, now + options.Value.Retention)
            );

        if (updated != 1)
        {
            LogResponseNotStored(logger, operation, key, resourceId);
        }
    }

    public static DomainException KeyReused(string key) =>
        new("idempotency_key_reused", $"Idempotency key '{key}' was already used for a different request.");

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Idempotency record {Operation}/{Key} (resource {ResourceId}) was not updated with the response"
    )]
    private static partial void LogResponseNotStored(ILogger logger, string operation, string key, Guid resourceId);
}
