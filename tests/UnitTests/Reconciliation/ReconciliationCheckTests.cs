using Payment.Application.Reconciliation;

namespace Payment.UnitTests.Reconciliation;

public sealed class ReconciliationCheckTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Base = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Max = TimeSpan.FromHours(1);

    [Fact]
    public void A_repeated_inconclusive_outcome_doubles_the_delay_up_to_the_maximum()
    {
        var check = new ReconciliationCheck(Guid.NewGuid());

        var delays = Enumerable
            .Range(0, 8)
            .Select(_ =>
            {
                check.Record(ReconciliationOutcome.Unchanged, Now, Base, Max);
                return check.NextCheckAt - Now;
            })
            .ToList();

        Assert.Equal([1, 2, 4, 8, 16, 32, 60, 60], delays.Select(d => (int)d.TotalMinutes));
    }

    [Fact]
    public void An_unreachable_provider_is_asked_again_after_the_base_delay_every_time()
    {
        var check = new ReconciliationCheck(Guid.NewGuid());

        for (var i = 0; i < 10; i++)
        {
            check.Record(ReconciliationOutcome.ProviderUnavailable, Now, Base, Max);
        }

        Assert.Equal(Base, check.NextCheckAt - Now);
    }

    [Fact]
    public void A_different_outcome_starts_the_backoff_over()
    {
        var check = new ReconciliationCheck(Guid.NewGuid());
        for (var i = 0; i < 5; i++)
        {
            check.Record(ReconciliationOutcome.ProviderUnavailable, Now, Base, Max);
        }

        check.Record(ReconciliationOutcome.Unchanged, Now, Base, Max);

        Assert.Equal(1, check.Checks);
        Assert.Equal(Base, check.NextCheckAt - Now);
    }

    [Fact]
    public void A_large_base_delay_does_not_overflow()
    {
        var check = new ReconciliationCheck(Guid.NewGuid());
        var day = TimeSpan.FromDays(1);

        for (var i = 0; i < 40; i++)
        {
            check.Record(ReconciliationOutcome.Unchanged, Now, day, TimeSpan.FromDays(7));
        }

        Assert.Equal(TimeSpan.FromDays(7), check.NextCheckAt - Now);
    }
}
