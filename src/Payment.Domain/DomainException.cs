namespace Payment.Domain;

/// <summary>
/// A business rule was violated. <see cref="Code"/> is the stable machine-readable code that
/// the API returns in ProblemDetails (spec §8).
/// </summary>
public sealed class DomainException : Exception
{
    public DomainException(string code, string message)
        : base(message) => Code = code;

    public DomainException() { }

    public DomainException(string message)
        : base(message) { }

    public DomainException(string message, Exception innerException)
        : base(message, innerException) { }

    public string Code { get; } = "domain_rule_violated";
}
