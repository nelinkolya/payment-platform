namespace Payment.Application.Common;

/// <summary>The resource does not exist or belongs to another partner (both are 404, spec §5).</summary>
public sealed class NotFoundException : Exception
{
    public NotFoundException() { }

    public NotFoundException(string message)
        : base(message) { }

    public NotFoundException(string message, Exception innerException)
        : base(message, innerException) { }
}

/// <summary>The request is malformed: field name → messages (400, spec §8).</summary>
public sealed class RequestValidationException : Exception
{
    public RequestValidationException()
        : this(new Dictionary<string, string[]>()) { }

    public RequestValidationException(string message)
        : base(message) => Errors = new Dictionary<string, string[]>();

    public RequestValidationException(string message, Exception innerException)
        : base(message, innerException) => Errors = new Dictionary<string, string[]>();

    public RequestValidationException(IReadOnlyDictionary<string, string[]> errors)
        : base("One or more validation errors occurred.") => Errors = errors;

    public IReadOnlyDictionary<string, string[]> Errors { get; }
}

/// <summary>The request is malformed in a way that has its own stable code (400 with that code).</summary>
public sealed class RequestRejectedException : Exception
{
    public RequestRejectedException(string code, string message)
        : base(message) => Code = code;

    public RequestRejectedException() { }

    public RequestRejectedException(string message)
        : base(message) { }

    public RequestRejectedException(string message, Exception innerException)
        : base(message, innerException) { }

    public string Code { get; } = "bad_request";
}

/// <summary>An operator identity is required for this request but was not supplied (spec §5).</summary>
public sealed class OperatorRequiredException : Exception
{
    public OperatorRequiredException()
        : base("The X-Operator-Id header is required for this request.") { }

    public OperatorRequiredException(string message)
        : base(message) { }

    public OperatorRequiredException(string message, Exception innerException)
        : base(message, innerException) { }
}

/// <summary>
/// The resource changed since the client read it: its If-Match version is not the current one (412, ADR 0017).
/// </summary>
public sealed class PreconditionFailedException : Exception
{
    public PreconditionFailedException() { }

    public PreconditionFailedException(string message)
        : base(message) { }

    public PreconditionFailedException(string message, Exception innerException)
        : base(message, innerException) { }
}

/// <summary>A change that must say which version it is based on came without If-Match (428, ADR 0017).</summary>
public sealed class PreconditionRequiredException : Exception
{
    public PreconditionRequiredException()
        : base("If-Match is required: send the version (ETag) of what you are changing.") { }

    public PreconditionRequiredException(string message)
        : base(message) { }

    public PreconditionRequiredException(string message, Exception innerException)
        : base(message, innerException) { }
}

/// <summary>ETags for row versions: a quoted base64 string (RFC 9110 strong entity tag).</summary>
public static class EntityTags
{
    public static string Format(byte[] version) => $"\"{Convert.ToBase64String(version)}\"";

    /// <summary>The version an If-Match names; null if missing. A malformed tag matches nothing (412).</summary>
    public static byte[]? ParseIfMatch(string? ifMatch)
    {
        if (string.IsNullOrWhiteSpace(ifMatch))
        {
            return null;
        }

        var tag = ifMatch.Trim();
        if (tag.StartsWith("W/", StringComparison.Ordinal))
        {
            tag = tag[2..]; // a weak tag compares weakly; a rowversion has no weaker form, so take it as is
        }

        tag = tag.Trim('"');
        try
        {
            return Convert.FromBase64String(tag);
        }
        catch (FormatException)
        {
            return [];
        }
    }
}
