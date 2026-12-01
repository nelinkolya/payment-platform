using Payment.Domain;
using Payment.Domain.Mandates;

namespace Payment.UnitTests.Domain;

/// <summary>Mandate rules (ADR 0015).</summary>
public sealed class MandateTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 15, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("123")]
    [InlineData("12345")]
    [InlineData("12a4")]
    [InlineData("")]
    public void Only_the_last_four_digits_of_an_account_are_accepted(string last4)
    {
        var error = Assert.Throws<DomainException>(() => Mandate.Create(1, 1, last4, 1, Now));
        Assert.Equal("invalid_account", error.Code);
    }

    [Fact]
    public void A_new_mandate_is_pending_until_the_provider_answers()
    {
        var mandate = Mandate.Create(1, 1, "6789", 1, Now);

        Assert.Equal(MandateStatus.Pending, mandate.Status);
        Assert.True(mandate.IsLive);
        Assert.Null(mandate.ProviderMandateId);
    }

    [Fact]
    public void A_pending_mandate_cannot_be_revoked_yet()
    {
        var mandate = Mandate.Create(1, 1, "6789", 1, Now);

        var error = Assert.Throws<DomainException>(() => mandate.Revoke(2, Now));

        Assert.Equal("mandate_pending", error.Code);
        Assert.Equal(MandateStatus.Pending, mandate.Status);
    }
}
