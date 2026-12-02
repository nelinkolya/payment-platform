namespace Payment.Domain.Schedules;

public enum InstalmentStatus
{
    /// <summary>Expected to be paid on its due date.</summary>
    Planned,

    /// <summary>Its scheduled debit is in flight (a payment was created for it, phase 6c, ADR 0016).</summary>
    Charging,

    /// <summary>Paid: by its scheduled debit, or covered by a payment the customer made themselves.</summary>
    Paid,

    /// <summary>Its scheduled debit was declined. Still owed; an operator reschedules it (back to Planned).</summary>
    Missed,

    /// <summary>Called off by an operator (e.g. the customer asked to skip it). Its amount stays owed, unscheduled.</summary>
    Cancelled,

    /// <summary>
    /// No longer needed: an earlier payment already covered it (early repayment, ADR 0014). Set only by
    /// <see cref="PaymentSchedule.FitTo"/>, never by an operator.
    /// </summary>
    Removed,
}

/// <summary>One planned part of a <see cref="PaymentSchedule"/>.</summary>
public sealed class ScheduledInstalment
{
    private ScheduledInstalment() { }

    internal ScheduledInstalment(
        Guid scheduleId,
        int sequence,
        DateOnly nominalDate,
        DateOnly dueDate,
        Money amount,
        DateTimeOffset now
    )
    {
        Id = Guid.CreateVersion7();
        ScheduleId = scheduleId;
        Sequence = sequence;
        NominalDate = nominalDate;
        DueDate = dueDate;
        Amount = amount;
        Status = InstalmentStatus.Planned;
        UpdatedAt = now;
    }

    public Guid Id { get; private set; }

    public Guid ScheduleId { get; private set; }

    /// <summary>1-based position in the schedule as it was created; it never changes.</summary>
    public int Sequence { get; private set; }

    /// <summary>
    /// The date the schedule rule produced (first date + n months), before moving to a working day. After an
    /// operator sets a date, the date the operator chose.
    /// </summary>
    public DateOnly NominalDate { get; private set; }

    /// <summary>The working day the instalment is due on (business date, America/New_York).</summary>
    public DateOnly DueDate { get; private set; }

    public Money Amount { get; private set; }

    public InstalmentStatus Status { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>The operator behind the last change; null for the schedule's creation and for system changes.</summary>
    public int? UpdatedByOperatorId { get; private set; }

    /// <summary>
    /// SQL Server <c>rowversion</c>: changes with every write of the row, whoever makes it (an operator, a debit,
    /// a payment that trims the schedule). The ETag a client sends back in If-Match (phase 7, ADR 0017).
    /// </summary>
    public byte[] Version { get; private set; } = [];

    /// <summary>The payment that is collecting it (Charging) or paid it in full (Paid).</summary>
    public Guid? PaymentId { get; private set; }

    /// <summary>Still to be collected: planned, being collected, or missed.</summary>
    public bool IsOpen => Status is InstalmentStatus.Planned or InstalmentStatus.Charging or InstalmentStatus.Missed;

    /// <summary>Changeable by an operator and by payments that cover it: planned or missed, not in flight.</summary>
    public bool IsEditable => Status is InstalmentStatus.Planned or InstalmentStatus.Missed;

    internal void Change(DateOnly dueDate, Money amount, int operatorId, DateTimeOffset now)
    {
        EnsurePlanned();
        Status = InstalmentStatus.Planned; // a missed instalment, rescheduled
        NominalDate = dueDate;
        DueDate = dueDate;
        Amount = amount;
        Touch(operatorId, now);
    }

    /// <returns>False if it was already cancelled.</returns>
    internal bool Cancel(int operatorId, DateTimeOffset now)
    {
        if (Status == InstalmentStatus.Cancelled)
        {
            return false;
        }

        EnsurePlanned();
        Status = InstalmentStatus.Cancelled;
        Touch(operatorId, now);
        return true;
    }

    /// <summary>Lowers the amount by <paramref name="excess"/>, or removes the instalment if that covers it all.</summary>
    /// <returns>What is left of the excess.</returns>
    internal Money Absorb(Money excess, DateTimeOffset now)
    {
        if (excess >= Amount)
        {
            Status = InstalmentStatus.Removed;
            Touch(null, now);
            return excess - Amount;
        }

        Amount -= excess;
        Touch(null, now);
        return Money.Zero;
    }

    /// <summary>Its scheduled debit starts: <paramref name="paymentId"/> is collecting it.</summary>
    internal void StartCharge(Guid paymentId, DateTimeOffset now)
    {
        if (Status != InstalmentStatus.Planned)
        {
            throw new DomainException(
                "instalment_not_planned",
                $"Instalment {Sequence} is {Status}; only a planned instalment is debited."
            );
        }

        Status = InstalmentStatus.Charging;
        PaymentId = paymentId;
        Touch(null, now);
    }

    /// <summary>Its debit's outcome: paid, or missed (still owed, to be rescheduled).</summary>
    internal void CompleteCharge(bool succeeded, DateTimeOffset now)
    {
        Status = succeeded ? InstalmentStatus.Paid : InstalmentStatus.Missed;
        Touch(null, now);
    }

    /// <summary>A customer's own payment covers (part of) it.</summary>
    /// <returns>What is left of <paramref name="paid"/>.</returns>
    internal Money Cover(Money paid, Guid paymentId, DateTimeOffset now)
    {
        if (paid >= Amount)
        {
            Status = InstalmentStatus.Paid;
            PaymentId = paymentId;
            Touch(null, now);
            return paid - Amount;
        }

        Amount -= paid;
        Touch(null, now);
        return Money.Zero;
    }

    /// <summary>Planned or missed: what an operator may change or cancel.</summary>
    internal void EnsurePlanned()
    {
        if (!IsEditable)
        {
            throw new DomainException(
                "instalment_not_planned",
                $"Instalment {Sequence} is {Status}; only a planned or missed instalment can be changed or cancelled."
            );
        }
    }

    private void Touch(int? operatorId, DateTimeOffset now)
    {
        UpdatedByOperatorId = operatorId;
        UpdatedAt = now;
    }
}
