namespace Payment.Application.Messaging;

public sealed class OutboxOptions
{
    public const string SectionName = "Outbox";

    /// <summary>Try to dispatch a message right after the transaction that wrote it commits.</summary>
    public bool DispatchInline { get; set; } = true;

    /// <summary>How often the background worker looks for due messages.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long a claimed message is reserved for its dispatcher; after that another may take it. Must exceed
    /// one provider call (the resilience pipeline's total timeout, 20 s).
    /// </summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// With inline dispatch, a new message becomes due for the worker only after this grace period, so the
    /// worker does not race the request that is about to dispatch it.
    /// </summary>
    public TimeSpan InlineGrace { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>First delay after a failed attempt; doubles each time, capped at <see cref="MaxRetryDelay"/>.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(5);

    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>After this many attempts the message is given up (the payment stays Unknown: reconciliation).</summary>
    public int MaxAttempts { get; set; } = 10;
}

/// <summary>
/// Transactional outbox: work that must happen after a commit, written in the same transaction as the
/// state change that requires it. If the process dies right after the commit, the message is still there.
/// </summary>
public sealed class OutboxMessage
{
    public const string SubmitPayment = "submit-payment";
    public const string SubmitRefund = "submit-refund";
    public const string RegisterMandate = "register-mandate";
    public const string RevokeMandate = "revoke-mandate";
    public const int MaxErrorLength = 500;

    private OutboxMessage() { }

    public OutboxMessage(string type, Guid paymentId, DateTimeOffset createdAt, DateTimeOffset dueAt)
        : this(type, paymentId, null, createdAt, dueAt) { }

    public OutboxMessage(string type, Guid paymentId, Guid? refundId, DateTimeOffset createdAt, DateTimeOffset dueAt)
        : this(type, (Guid?)paymentId, refundId, null, createdAt, dueAt) { }

    /// <summary>A message about a mandate (<see cref="RegisterMandate"/>, <see cref="RevokeMandate"/>).</summary>
    public static OutboxMessage ForMandate(
        string type,
        Guid mandateId,
        DateTimeOffset createdAt,
        DateTimeOffset dueAt
    ) => new(type, null, null, mandateId, createdAt, dueAt);

    private OutboxMessage(
        string type,
        Guid? paymentId,
        Guid? refundId,
        Guid? mandateId,
        DateTimeOffset createdAt,
        DateTimeOffset dueAt
    )
    {
        Type = type;
        PaymentId = paymentId;
        RefundId = refundId;
        MandateId = mandateId;
        CreatedAt = createdAt;
        NextAttemptAt = dueAt;
        // The trace of the request that wrote the message: its dispatch continues that trace (ADR 0010).
        TraceParent = System.Diagnostics.Activity.Current?.Id;
    }

    public long Id { get; private set; }

    public string Type { get; private set; } = null!;

    /// <summary>The payment the message is about (for a refund: the refunded payment); null for a mandate.</summary>
    public Guid? PaymentId { get; private set; }

    /// <summary>Set for the mandate messages: the mandate to register or revoke.</summary>
    public Guid? MandateId { get; private set; }

    /// <summary>What the message is about, for logs and traces: the mandate, the refund or the payment.</summary>
    public Guid SubjectId => MandateId ?? RefundId ?? PaymentId ?? Guid.Empty;

    /// <summary>Set for <see cref="SubmitRefund"/>: the refund to submit.</summary>
    public Guid? RefundId { get; private set; }

    /// <summary>W3C <c>traceparent</c> of the request that wrote the message (null outside a trace).</summary>
    public string? TraceParent { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public int Attempts { get; private set; }

    public DateTimeOffset NextAttemptAt { get; private set; }

    /// <summary>Claimed by a dispatcher until this moment (lease).</summary>
    public DateTimeOffset? LockedUntil { get; private set; }

    /// <summary>Identifies the current claim; updates by a dispatcher that lost its lease match nothing.</summary>
    public Guid? ClaimToken { get; private set; }

    public DateTimeOffset? ProcessedAt { get; private set; }

    /// <summary>
    /// When an attempt last reached the point of calling the provider (set before the call). A message seen with
    /// this set has possibly been delivered already, even if no attempt was counted (the process died after the
    /// provider accepted but before recording it): a refusal then proves nothing.
    /// </summary>
    public DateTimeOffset? SentAt { get; private set; }

    /// <summary>
    /// No earlier attempt could have reached the provider: neither counted nor started. Only then is an outright
    /// refusal proof that nothing was charged (or registered).
    /// </summary>
    public bool IsFirstDelivery => Attempts == 0 && SentAt is null;

    public string? LastError { get; private set; }
}

/// <summary>
/// Inbox: every provider event we have consumed, by its event id. The unique key is what makes a duplicate
/// delivery a no-op instead of a second application.
/// </summary>
public sealed class InboxMessage
{
    public const int MaxEventIdLength = 200;

    private InboxMessage() { }

    public InboxMessage(
        string eventId,
        string type,
        Guid paymentId,
        DateTimeOffset occurredAt,
        DateTimeOffset receivedAt
    )
    {
        EventId = eventId;
        Type = type;
        PaymentId = paymentId;
        OccurredAt = occurredAt;
        ReceivedAt = receivedAt;
        Outcome = "received";
    }

    public string EventId { get; private set; } = null!;

    public string Type { get; private set; } = null!;

    public Guid PaymentId { get; private set; }

    public DateTimeOffset OccurredAt { get; private set; }

    public DateTimeOffset ReceivedAt { get; private set; }

    /// <summary><c>applied</c> or why it was not (e.g. <c>ignored: Succeeded → Processing</c>).</summary>
    public string Outcome { get; private set; } = null!;
}
