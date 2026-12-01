using Payment.Domain;
using Payment.Domain.Obligations;
using Payment.Domain.Payments;

namespace Payment.UnitTests.Domain;

/// <summary>Balance transitions from spec §3.</summary>
public sealed class ObligationAndPaymentTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static Money Usd(decimal amount) => Money.FromDecimal(amount);

    private static Obligation NewObligation(decimal principal = 1000m) =>
        new(1, partnerId: 1, customerId: 1, "LN-1", Usd(principal), Now);

    [Fact]
    public void Creating_a_payment_reserves_without_touching_outstanding()
    {
        var obligation = NewObligation();

        var payment = CustomerPayment.Create(obligation, operatorId: 7, Usd(300m), Now);

        Assert.Equal(PaymentStatus.Reserved, payment.Status);
        Assert.Equal(Usd(1000m), obligation.OutstandingAmount);
        Assert.Equal(Usd(300m), obligation.ReservedAmount);
        Assert.Equal(Usd(700m), obligation.AvailableAmount);
    }

    [Fact]
    public void Five_payments_of_300_against_1000_accept_exactly_three_when_sequential()
    {
        var obligation = NewObligation();
        var accepted = 0;

        for (var i = 0; i < 5; i++)
        {
            try
            {
                CustomerPayment.Create(obligation, 7, Usd(300m), Now);
                accepted++;
            }
            catch (DomainException ex) when (ex.Code == "insufficient_available_amount") { }
        }

        // Sequentially the rule holds. Concurrently (phase 2) the naive persistence breaks it.
        Assert.Equal(3, accepted);
        Assert.Equal(Usd(100m), obligation.AvailableAmount);
    }

    [Fact]
    public void Success_settles_and_failure_releases()
    {
        var obligation = NewObligation();
        var succeeded = CustomerPayment.Create(obligation, 7, Usd(300m), Now);
        var failed = CustomerPayment.Create(obligation, 7, Usd(200m), Now);

        Assert.True(succeeded.Complete(obligation, succeeded: true, "p-1", null, Now).Changed);
        Assert.True(failed.Complete(obligation, succeeded: false, "p-2", "insufficient_funds", Now).Changed);

        Assert.Equal(Usd(700m), obligation.OutstandingAmount);
        Assert.Equal(Money.Zero, obligation.ReservedAmount);
        Assert.Equal(PaymentStatus.Succeeded, succeeded.Status);
        Assert.Equal(PaymentStatus.Failed, failed.Status);
        Assert.Equal("insufficient_funds", failed.FailureReason);
    }

    [Fact]
    public void Completing_a_final_payment_again_changes_nothing()
    {
        var obligation = NewObligation();
        var payment = CustomerPayment.Create(obligation, 7, Usd(300m), Now);
        payment.Complete(obligation, true, "p-1", null, Now);

        var result = payment.Complete(obligation, false, "p-1", "late decline", Now);

        Assert.False(result.Changed);
        Assert.Null(result.LedgerEntry);
        Assert.Equal(PaymentStatus.Succeeded, payment.Status);
        Assert.Equal(Usd(700m), obligation.OutstandingAmount);
    }

    [Fact]
    public void Paying_everything_marks_the_obligation_paid_off_and_blocks_new_payments()
    {
        var obligation = NewObligation(250.50m);
        var payment = CustomerPayment.Create(obligation, 7, Usd(250.50m), Now);

        payment.Complete(obligation, true, "p-1", null, Now);

        Assert.Equal(ObligationStatus.PaidOff, obligation.Status);
        var ex = Assert.Throws<DomainException>(() => CustomerPayment.Create(obligation, 7, Usd(1m), Now));
        Assert.Equal("obligation_not_active", ex.Code);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    public void Non_positive_amount_is_rejected(string amount)
    {
        var obligation = NewObligation();

        var ex = Assert.Throws<DomainException>(() =>
            CustomerPayment.Create(
                obligation,
                7,
                Usd(decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture)),
                Now
            )
        );

        Assert.Equal("invalid_amount", ex.Code);
        Assert.Equal(Money.Zero, obligation.ReservedAmount);
    }

    [Fact]
    public void CreateReserved_builds_a_reserved_payment_without_touching_any_obligation()
    {
        var payment = CustomerPayment.CreateReserved(partnerId: 1, obligationId: 42, operatorId: 7, Usd(300m), Now);

        Assert.Equal(PaymentStatus.Reserved, payment.Status);
        Assert.Equal(42, payment.ObligationId);
        Assert.Equal(Usd(300m), payment.Amount);
        Assert.Equal("USD", payment.Currency);
    }

    [Fact]
    public void CreateReserved_rejects_a_non_positive_amount()
    {
        var ex = Assert.Throws<DomainException>(() => CustomerPayment.CreateReserved(1, 42, 7, Money.Zero, Now));

        Assert.Equal("invalid_amount", ex.Code);
    }

    [Fact]
    public void Payment_ids_are_time_ordered_uuid_v7()
    {
        var obligation = NewObligation();

        var payment = CustomerPayment.Create(obligation, 7, Usd(1m), Now);

        Assert.Equal(7, payment.Id.Version);
    }
}
