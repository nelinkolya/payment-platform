namespace Payment.Domain.Partners;

/// <summary>A dashboard user working on behalf of a partner (spec §5).</summary>
public sealed class Operator
{
    /// <summary>
    /// The code of each partner's system operator: the author of scheduled debits (ADR 0016). Not a dashboard
    /// user: it cannot be chosen in the dashboard or sent as <c>X-Operator-Id</c>.
    /// </summary>
    public const string SystemCode = "system";

    private Operator() { }

    public Operator(int id, int partnerId, string code, string name)
    {
        Id = id;
        PartnerId = partnerId;
        Code = code;
        Name = name;
    }

    public int Id { get; private set; }

    public int PartnerId { get; private set; }

    /// <summary>Stable identifier sent in the <c>X-Operator-Id</c> header, e.g. <c>alice</c>.</summary>
    public string Code { get; private set; } = null!;

    public string Name { get; private set; } = null!;
}
