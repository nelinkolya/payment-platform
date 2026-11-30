namespace Payment.Application.Idempotency;

public enum IdempotencyStatus
{
    /// <summary>Registered with its resource; the final response is not stored yet.</summary>
    InProgress,

    /// <summary>The response is stored and is replayed for repeats.</summary>
    Completed,
}

/// <summary>
/// One idempotency key, scoped to (partner, operation). Its uniqueness is enforced by a unique index,
/// not by checking before inserting (docs/scenarios/idempotency.md).
/// </summary>
public sealed class IdempotencyRecord
{
    public const int MaxKeyLength = 64;
    public const int MaxOperationLength = 50;

    private IdempotencyRecord() { }

    public IdempotencyRecord(
        int partnerId,
        string operation,
        string key,
        byte[] requestHash,
        Guid resourceId,
        DateTimeOffset createdAt,
        TimeSpan retention
    )
    {
        PartnerId = partnerId;
        Operation = operation;
        Key = key;
        RequestHash = requestHash;
        ResourceId = resourceId;
        Status = IdempotencyStatus.InProgress;
        CreatedAt = createdAt;
        ExpiresAt = createdAt + retention;
    }

    public long Id { get; private set; }

    public int PartnerId { get; private set; }

    public string Operation { get; private set; } = null!;

    /// <summary>Case-sensitive opaque key (binary collation in the database).</summary>
    public string Key { get; private set; } = null!;

    /// <summary>SHA-256 of the canonical request: a repeat must carry the same content.</summary>
    public byte[] RequestHash { get; private set; } = null!;

    /// <summary>The resource the key created (the payment id).</summary>
    public Guid ResourceId { get; private set; }

    public IdempotencyStatus Status { get; private set; }

    public int? ResponseStatusCode { get; private set; }

    public string? ResponseBody { get; private set; }

    public string? ResponseLocation { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset? CompletedAt { get; private set; }

    public DateTimeOffset ExpiresAt { get; private set; }
}
