using Payment.Domain.Calendar;
using Payment.Domain.Obligations;

namespace Payment.Domain.Schedules;

/// <summary>
/// The plan for repaying an obligation in monthly instalments (spec §4.1, ADR 0014). One per obligation.
/// </summary>
/// <remarks>
/// <para>
/// Invariant: the planned instalments never add up to more than the obligation's outstanding amount, so the
/// schedule never plans to collect more than is owed. They may add up to less: a cancelled instalment's
/// amount stays owed, unscheduled.
/// </para>
/// <para>
/// The schedule plans; it does not move money. Payments still go through the reservation and completion
/// paths (ADR 0004). When a payment succeeds, <see cref="FitTo"/> trims the schedule from the end.
/// </para>
/// </remarks>
public sealed class PaymentSchedule
{
    public const int MaxInstalments = 60;

    private readonly List<ScheduledInstalment> _instalments = [];

    private PaymentSchedule() { }

    private PaymentSchedule(Guid id, int partnerId, int obligationId, int operatorId, DateTimeOffset now)
    {
        Id = id;
        PartnerId = partnerId;
        ObligationId = obligationId;
        CreatedByOperatorId = operatorId;
        CreatedAt = now;
    }

    public Guid Id { get; private set; }

    public int PartnerId { get; private set; }

    public int ObligationId { get; private set; }

    public int CreatedByOperatorId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public IReadOnlyList<ScheduledInstalment> Instalments => _instalments;

    /// <summary>
    /// What is still to be collected: planned, being collected (Charging) and missed instalments. The invariant
    /// is on this sum: it never exceeds the obligation's outstanding amount.
    /// </summary>
    public Money PlannedAmount => _instalments.Where(i => i.IsOpen).Aggregate(Money.Zero, (sum, i) => sum + i.Amount);

    /// <summary>Planned instalments due on or before <paramref name="today"/>: what the scheduled debit collects.</summary>
    public IEnumerable<ScheduledInstalment> DueOn(DateOnly today) =>
        _instalments.Where(i => i.Status == InstalmentStatus.Planned && i.DueDate <= today).OrderBy(i => i.DueDate);

    /// <summary>The instalment's scheduled debit starts (phase 6c): it is Charging until the payment is final.</summary>
    public void StartCharge(Guid instalmentId, Guid paymentId, DateTimeOffset now) =>
        Find(instalmentId).StartCharge(paymentId, now);

    /// <summary>
    /// A payment of this obligation became final. A scheduled debit settles its own instalment (paid, or missed if
    /// declined). A customer's own successful payment first covers instalments already due (earliest first), so
    /// the scheduled debit never collects a month the customer has just paid; whatever is left is early
    /// repayment and trims the schedule from the end. Then the invariant: open ≤ outstanding.
    /// </summary>
    /// <returns>True if anything changed.</returns>
    public bool ApplyPayment(
        Guid paymentId,
        Guid? instalmentId,
        bool succeeded,
        Money amount,
        Money outstanding,
        DateOnly today,
        DateTimeOffset now
    )
    {
        var changed = false;
        if (instalmentId is { } id)
        {
            var instalment = _instalments.SingleOrDefault(i => i.Id == id);
            if (instalment is { Status: InstalmentStatus.Charging } && instalment.PaymentId == paymentId)
            {
                instalment.CompleteCharge(succeeded, now);
                changed = true;
            }
        }
        else if (succeeded)
        {
            var left = amount;
            foreach (
                var due in _instalments
                    .Where(i => i.IsEditable && i.DueDate <= today)
                    .OrderBy(i => i.DueDate)
                    .ThenBy(i => i.Sequence)
                    .ToList()
            )
            {
                left = due.Cover(left, paymentId, now);
                changed = true;
                if (!left.IsPositive)
                {
                    break;
                }
            }
        }

        return FitTo(outstanding, now) | changed;
    }

    /// <summary>
    /// Splits the obligation's outstanding amount into <paramref name="instalmentCount"/> monthly instalments.
    /// </summary>
    /// <remarks>
    /// Amounts (spec §2): each part rounded down to the cent, the remainder added to the last one, so the
    /// parts always add up to the whole. Dates: the first date plus n months, each counted from the first date
    /// (31 Jan → 28/29 Feb → 31 Mar, no drift to the 28th), then moved to the next working day.
    /// </remarks>
    /// <param name="id">Chosen by the caller: the idempotency key is claimed for it before the schedule can be built.</param>
    public static PaymentSchedule Create(
        Guid id,
        Obligation obligation,
        int instalmentCount,
        DateOnly firstDate,
        DateOnly today,
        BusinessCalendar calendar,
        int operatorId,
        DateTimeOffset now
    )
    {
        ArgumentNullException.ThrowIfNull(obligation);
        ArgumentNullException.ThrowIfNull(calendar);

        if (obligation.Status != ObligationStatus.Active)
        {
            throw new DomainException(
                "obligation_not_active",
                $"Obligation {obligation.Reference} is {obligation.Status}."
            );
        }

        if (instalmentCount is < 1 or > MaxInstalments)
        {
            throw new DomainException(
                "invalid_instalment_count",
                $"A schedule has between 1 and {MaxInstalments} instalments."
            );
        }

        EnsureFuture(firstDate, today);

        var total = obligation.OutstandingAmount;
        var part = Money.FromDecimal(decimal.Floor(total.Amount * 100m / instalmentCount) / 100m);
        if (!part.IsPositive)
        {
            throw new DomainException(
                "instalment_too_small",
                $"{total} cannot be split into {instalmentCount} instalments of at least one cent."
            );
        }

        var schedule = new PaymentSchedule(id, obligation.PartnerId, obligation.Id, operatorId, now);
        var allocated = Money.Zero;
        for (var n = 0; n < instalmentCount; n++)
        {
            var amount = n == instalmentCount - 1 ? total - allocated : part;
            allocated += amount;
            var nominal = firstDate.AddMonths(n);
            schedule._instalments.Add(
                new ScheduledInstalment(schedule.Id, n + 1, nominal, calendar.OnOrNextBusinessDay(nominal), amount, now)
            );
        }

        return schedule;
    }

    /// <summary>An operator moves an instalment and/or changes its amount.</summary>
    /// <param name="outstanding">The obligation's outstanding amount, read under its lock.</param>
    public void ChangeInstalment(
        Guid instalmentId,
        DateOnly dueDate,
        Money amount,
        Money outstanding,
        DateOnly today,
        BusinessCalendar calendar,
        int operatorId,
        DateTimeOffset now
    )
    {
        ArgumentNullException.ThrowIfNull(calendar);
        var instalment = Find(instalmentId);
        // Its state first: an instalment that cannot be edited at all should say so before any value is judged.
        instalment.EnsurePlanned();

        if (!amount.IsPositive)
        {
            throw new DomainException("invalid_amount", "Instalment amount must be greater than zero.");
        }

        EnsureFuture(dueDate, today);
        if (!calendar.IsBusinessDay(dueDate))
        {
            throw new DomainException(
                "not_a_business_day",
                $"{dueDate:yyyy-MM-dd} is a weekend or a bank holiday; choose a working day."
            );
        }

        // Compared as "room left" so that a huge amount cannot overflow the sum (it would surface as a 500).
        var others = PlannedAmount - instalment.Amount;
        var room = outstanding - others;
        if (amount > room)
        {
            throw new DomainException(
                "schedule_exceeds_outstanding",
                $"At most {room} fits: the other planned instalments already add up to {others} of {outstanding} outstanding."
            );
        }

        instalment.Change(dueDate, amount, operatorId, now);
    }

    /// <returns>False if the instalment was already cancelled (a repeated cancel is not an error).</returns>
    public bool CancelInstalment(Guid instalmentId, int operatorId, DateTimeOffset now) =>
        Find(instalmentId).Cancel(operatorId, now);

    /// <summary>
    /// If the open instalments add up to more than is outstanding, the excess comes off the latest planned or
    /// missed instalments first (the term gets shorter, earlier amounts stay as agreed). An instalment being
    /// collected is never trimmed: its payment is in flight.
    /// </summary>
    /// <returns>True if anything changed.</returns>
    public bool FitTo(Money outstanding, DateTimeOffset now)
    {
        var excess = PlannedAmount - outstanding;
        if (!excess.IsPositive)
        {
            return false;
        }

        foreach (
            var instalment in _instalments
                .Where(i => i.IsEditable)
                .OrderByDescending(i => i.DueDate)
                .ThenByDescending(i => i.Sequence)
                .ToList()
        )
        {
            excess = instalment.Absorb(excess, now);
            if (!excess.IsPositive)
            {
                break;
            }
        }

        return true;
    }

    private ScheduledInstalment Find(Guid instalmentId) =>
        _instalments.SingleOrDefault(i => i.Id == instalmentId)
        ?? throw new DomainException("instalment_not_found", $"Instalment {instalmentId} is not in this schedule.");

    private static void EnsureFuture(DateOnly date, DateOnly today)
    {
        if (date <= today)
        {
            throw new DomainException(
                "invalid_due_date",
                $"The date must be after today ({today:yyyy-MM-dd}, America/New_York)."
            );
        }
    }
}
