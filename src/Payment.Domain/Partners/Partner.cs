namespace Payment.Domain.Partners;

/// <summary>The party on whose behalf requests arrive; the scope for data visibility (spec §5).</summary>
public sealed class Partner
{
    private Partner() { }

    public Partner(int id, string code, string name)
    {
        Id = id;
        Code = code;
        Name = name;
    }

    public int Id { get; private set; }

    /// <summary>Stable identifier sent in the <c>X-Partner-Id</c> header, e.g. <c>acme</c>.</summary>
    public string Code { get; private set; } = null!;

    public string Name { get; private set; } = null!;
}
