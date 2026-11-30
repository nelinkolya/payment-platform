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
