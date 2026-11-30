namespace Payment.Application.Abstractions;

/// <summary>
/// Who is calling, resolved from the X-Partner-Id / X-Operator-Id headers (spec §5).
/// </summary>
public interface ICurrentIdentity
{
    int PartnerId { get; }

    /// <summary>Null when the request carried no X-Operator-Id.</summary>
    int? OperatorId { get; }
}
