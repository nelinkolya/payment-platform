using System.Globalization;

namespace Payment.Domain;

/// <summary>
/// An amount of money in the platform's single currency (USD), with cent precision.
/// See docs/adr/0003-money-representation.md.
/// </summary>
/// <remarks>
/// Construction never rounds: an amount with more than two decimal places is rejected,
/// even when the extra digits are zeros (300.500m), so the domain matches what the API documents
/// and a value that reaches the domain is exactly what the caller sent.
/// </remarks>
public readonly record struct Money : IComparable<Money>
{
    public const string Currency = "USD";

    /// <summary>Number of decimal places (cents).</summary>
    public const int Scale = 2;

    /// <summary>Largest absolute value that fits the database type <c>decimal(19,2)</c>.</summary>
    public const decimal MaxAbsoluteAmount = 99_999_999_999_999_999.99m;

    public static readonly Money Zero = new(0.00m);

    private Money(decimal amount) => Amount = amount;

    public decimal Amount { get; }

    public bool IsPositive => Amount > 0m;

    public bool IsNegative => Amount < 0m;

    public static Money FromDecimal(decimal amount) =>
        TryFromDecimal(amount, out var money)
            ? money
            : throw new ArgumentOutOfRangeException(
                nameof(amount),
                amount,
                $"Amount must have at most {Scale} decimal places and an absolute value of at most {MaxAbsoluteAmount}."
            );

    public static bool TryFromDecimal(decimal amount, out Money money)
    {
        if (amount.Scale > Scale || Math.Abs(amount) > MaxAbsoluteAmount)
        {
            money = Zero;
            return false;
        }

        // Normalize the scale so that 10.1m and 10.10m are stored and printed identically.
        money = new Money(amount + 0.00m);
        return true;
    }

    public static Money operator +(Money left, Money right) => FromDecimal(left.Amount + right.Amount);

    public static Money operator -(Money left, Money right) => FromDecimal(left.Amount - right.Amount);

    public static Money operator -(Money value) => new(-value.Amount);

    public static bool operator <(Money left, Money right) => left.Amount < right.Amount;

    public static bool operator >(Money left, Money right) => left.Amount > right.Amount;

    public static bool operator <=(Money left, Money right) => left.Amount <= right.Amount;

    public static bool operator >=(Money left, Money right) => left.Amount >= right.Amount;

    public int CompareTo(Money other) => Amount.CompareTo(other.Amount);

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Amount:0.00} {Currency}");
}
