namespace Payment.Domain.Schedules;

public enum InstalmentStatus
{
    /// <summary>Expected to be paid on its due date.</summary>
    Planned,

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

    internal void Change(DateOnly dueDate, Money amount, int operatorId, DateTimeOffset now)
    {
        EnsurePlanned();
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

    internal void EnsurePlanned()
    {
        if (Status != InstalmentStatus.Planned)
        {
            throw new DomainException(
                "instalment_not_planned",
                $"Instalment {Sequence} is {Status}; only a planned instalment can be changed or cancelled."
            );
        }
    }

    private void Touch(int? operatorId, DateTimeOffset now)
    {
        UpdatedByOperatorId = operatorId;
        UpdatedAt = now;
    }
}
