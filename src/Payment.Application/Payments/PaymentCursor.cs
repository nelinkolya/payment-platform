using System.Buffers.Text;
using System.Globalization;
using System.Text;
using Payment.Application.Common;

namespace Payment.Application.Payments;

/// <summary>
/// The position in the newest-first payments list: the (CreatedAt, Id) of the last row seen. Opaque to clients
/// (base64url), so its format can change without a contract change; a tampered cursor is a 400, not a 500.
/// </summary>
public readonly record struct PaymentCursor(DateTimeOffset CreatedAt, Guid Id)
{
    public static string Encode(DateTimeOffset createdAt, Guid id) =>
        Base64Url.EncodeToString(
            Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{createdAt.UtcTicks}:{id:N}"))
        );

    public static PaymentCursor Decode(string cursor)
    {
        try
        {
            var text = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(cursor));
            var parts = text.Split(':');
            if (
                parts.Length == 2
                && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                && ticks is > 0 and <= 3_155_378_975_999_999_999 // DateTime.MaxValue.Ticks
                && Guid.TryParseExact(parts[1], "N", out var id)
            )
            {
                return new PaymentCursor(new DateTimeOffset(ticks, TimeSpan.Zero), id);
            }
        }
        catch (FormatException) { }

        throw new RequestValidationException(new Dictionary<string, string[]> { ["cursor"] = ["Invalid cursor."] });
    }
}
