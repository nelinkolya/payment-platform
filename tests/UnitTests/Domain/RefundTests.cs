using Payment.Domain;
using Payment.Domain.Ledger;
using Payment.Domain.Obligations;
using Payment.Domain.Payments;
using Payment.Domain.Refunds;

namespace Payment.UnitTests.Domain;

public sealed class RefundTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static Money Usd(decimal amount) => Money.FromDecimal(amount);

    private static (Obligation Obligation, CustomerPayment Payment) Paid(decimal principal, decimal amount)
    {
        var obligation = new Obligation(1, partnerId: 3, customerId: 1, "LN-1", Usd(principal), Now);
        var payment = CustomerPayment.Create(obligation, 7, Usd(amount), Now);
        payment.Complete(obligation, true, "p-1", null, Now);
        return (obligation, payment);
    }

    [Fact]
    public void A_succeeded_refund_reinstates_the_debt_and_returns_a_compensation()
    {
        var (obligation, payment) = Paid(1000m, 1000m);
        Assert.Equal(ObligationStatus.PaidOff, obligation.Status);
        var refund = Refund.Request(payment, 8, Now);

        var result = refund.Complete(obligation, true, "r-1", null, Now.AddMinutes(1));

        Assert.True(result.Changed);
        var entry = Assert.IsType<LedgerEntry>(result.LedgerEntry);
        Assert.Equal(LedgerEntryType.RefundCompensation, entry.Type);
        Assert.Equal(refund.Id, entry.RefundId);
        Assert.Equal(payment.Id, entry.PaymentId);
        Assert.Equal(Usd(1000m), entry.Amount);
        Assert.Equal(Usd(1000m), obligation.OutstandingAmount);
        Assert.Equal(ObligationStatus.Active, obligation.Status);
        Assert.Equal(RefundStatus.Succeeded, refund.Status);
        Assert.Equal("r-1", refund.ProviderRefundId);
    }

    [Fact]
    public void A_failed_refund_moves_no_money()
    {
        var (obligation, payment) = Paid(1000m, 300m);
        var refund = Refund.Request(payment, 8, Now);

        var result = refund.Complete(obligation, false, null, "provider_rejected_400", Now);

        Assert.Equal(new RefundCompletionResult(true, null), result);
        Assert.Equal(Usd(700m), obligation.OutstandingAmount);
        Assert.Equal("provider_rejected_400", refund.FailureReason);
    }

    [Fact]
    public void A_final_refund_is_not_completed_again()
    {
        var (obligation, payment) = Paid(1000m, 300m);
        var refund = Refund.Request(payment, 8, Now);
        refund.Complete(obligation, true, "r-1", null, Now);

        Assert.Equal(new RefundCompletionResult(false, null), refund.Complete(obligation, true, "r-1", null, Now));
        Assert.Equal(new RefundCompletionResult(false, null), refund.Complete(obligation, false, null, "late", Now));
        Assert.Equal(Usd(1000m), obligation.OutstandingAmount);
    }

    [Theory]
    [InlineData(false)] // still in flight
    [InlineData(true)] // declined
    public void Only_a_succeeded_payment_can_be_refunded(bool declined)
    {
        var obligation = new Obligation(1, 3, 1, "LN-1", Usd(1000m), Now);
        var payment = CustomerPayment.Create(obligation, 7, Usd(300m), Now);
        if (declined)
        {
            payment.Complete(obligation, false, "p-1", "insufficient_funds", Now);
        }

        var ex = Assert.Throws<DomainException>(() => Refund.Request(payment, 8, Now));
        Assert.Equal("payment_not_refundable", ex.Code);
    }

    [Fact]
    public void The_refund_status_machine_mirrors_the_payments()
    {
        Assert.True(RefundStatus.Requested.CanMoveTo(RefundStatus.Unknown));
        Assert.True(RefundStatus.Unknown.CanMoveTo(RefundStatus.Processing));
        Assert.True(RefundStatus.Unknown.CanMoveTo(RefundStatus.Succeeded));
        Assert.False(RefundStatus.Processing.CanMoveTo(RefundStatus.Unknown));
        Assert.False(RefundStatus.Succeeded.CanMoveTo(RefundStatus.Failed));
        Assert.False(RefundStatus.Failed.CanMoveTo(RefundStatus.Succeeded));
    }
}
