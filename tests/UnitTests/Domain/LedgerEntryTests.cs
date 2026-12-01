using Payment.Domain;
using Payment.Domain.Ledger;
using Payment.Domain.Obligations;
using Payment.Domain.Payments;

namespace Payment.UnitTests.Domain;

public sealed class LedgerEntryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static Money Usd(decimal amount) => Money.FromDecimal(amount);

    private static Obligation NewObligation() => new(1, partnerId: 3, customerId: 1, "LN-1", Usd(1000m), Now);

    [Fact]
    public void A_success_records_one_settlement_of_the_payment_amount()
    {
        var obligation = NewObligation();
        var payment = CustomerPayment.Create(obligation, 7, Usd(300m), Now);

        var result = payment.Complete(obligation, succeeded: true, "p-1", null, Now.AddMinutes(1));

        var entry = Assert.IsType<LedgerEntry>(result.LedgerEntry);
        Assert.Equal(LedgerEntryType.PaymentSettled, entry.Type);
        Assert.Equal(Usd(300m), entry.Amount);
        Assert.Equal(Money.Currency, entry.Currency);
        Assert.Equal(payment.Id, entry.PaymentId);
        Assert.Equal(obligation.Id, entry.ObligationId);
        Assert.Equal(3, entry.PartnerId);
        Assert.Equal(Now.AddMinutes(1), entry.CreatedAt);
    }

    [Fact]
    public void A_decline_moves_no_debt_and_records_nothing()
    {
        var obligation = NewObligation();
        var payment = CustomerPayment.Create(obligation, 7, Usd(300m), Now);

        var result = payment.Complete(obligation, succeeded: false, "p-1", "insufficient_funds", Now);

        Assert.True(result.Changed);
        Assert.Null(result.LedgerEntry);
    }

    [Fact]
    public void Completing_a_succeeded_payment_again_records_nothing_more()
    {
        var obligation = NewObligation();
        var payment = CustomerPayment.Create(obligation, 7, Usd(300m), Now);
        payment.Complete(obligation, true, "p-1", null, Now);

        var again = payment.Complete(obligation, true, "p-1", null, Now);

        Assert.Equal(new PaymentCompletionResult(false, null), again);
    }
}
