using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Payment.Domain;

namespace Payment.Application.Persistence;

/// <summary>Stores <see cref="Money"/> as decimal(19,2).</summary>
public sealed class MoneyConverter() : ValueConverter<Money, decimal>(m => m.Amount, d => Money.FromDecimal(d));
