using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Payment.Application.Abstractions;
using Payment.Application.Common;
using Payment.Domain;

namespace Payment.Api;

/// <summary>RFC 9457 responses with a stable machine-readable <c>code</c> (spec §8).</summary>
internal static class Problems
{
    public const string CodeKey = "code";

    public static IResult Unauthorized(string code, string detail) =>
        Create(StatusCodes.Status401Unauthorized, code, "Unauthorized", detail);

    public static IResult Forbidden(string code, string detail) =>
        Create(StatusCodes.Status403Forbidden, code, "Forbidden", detail);

    private static Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult Create(
        int status,
        string code,
        string title,
        string detail
    ) =>
        TypedResults.Problem(
            statusCode: status,
            title: title,
            detail: detail,
            extensions: new Dictionary<string, object?> { [CodeKey] = code }
        );
}

/// <summary>Maps application and domain exceptions to ProblemDetails.</summary>
internal sealed partial class ApplicationExceptionHandler(
    IProblemDetailsService problemDetails,
    ILogger<ApplicationExceptionHandler> logger
) : IExceptionHandler
{
    /// <summary>
    /// Domain rules about the request's own values (an amount, a date) rather than the resource's state: 400,
    /// not 409 (spec §8).
    /// </summary>
    private static readonly HashSet<string> BadRequestCodes =
    [
        "invalid_amount",
        "invalid_due_date",
        "not_a_business_day",
        "invalid_instalment_count",
        "instalment_too_small",
        "calendar_not_available",
        "invalid_account",
    ];

    /// <summary>nginx's "client closed request": nobody is waiting for this response.</summary>
    public const int ClientClosedRequest = 499;

    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        // The client gave up (a newer search, a closed page). A query cancelled while running in SQL Server
        // surfaces as a SqlException ("Operation cancelled by user"), not as an OperationCanceledException, so
        // the framework's own aborted-request handling does not catch it. Whatever the exception: not an error,
        // nothing to answer (ADR 0011).
        if (httpContext.RequestAborted.IsCancellationRequested)
        {
            var method = httpContext.Request.Method;
            var path = httpContext.Request.Path.Value ?? "";
            var kind = exception.GetType().Name;
            LogAborted(logger, method, path, kind);
            httpContext.Response.StatusCode = ClientClosedRequest;
            return true;
        }

        ProblemDetails? problem = exception switch
        {
            RequestValidationException validation => new ValidationProblemDetails(
                validation.Errors.ToDictionary(e => e.Key, e => e.Value)
            )
            {
                Status = StatusCodes.Status400BadRequest,
                Title = "Validation failed",
                Extensions = { [Problems.CodeKey] = "validation_failed" },
            },
            // Malformed JSON, an unparsable query value, a missing body: minimal API binding failures.
            BadHttpRequestException badRequest => Problem(
                badRequest.StatusCode,
                "Bad request",
                badRequest.Message,
                "validation_failed"
            ),
            RequestRejectedException rejected => Problem(
                StatusCodes.Status400BadRequest,
                "Bad request",
                rejected.Message,
                rejected.Code
            ),
            NotFoundException notFound => Problem(
                StatusCodes.Status404NotFound,
                "Not found",
                notFound.Message,
                "not_found"
            ),
            PreconditionFailedException stale => Problem(
                StatusCodes.Status412PreconditionFailed,
                "Precondition failed",
                stale.Message,
                "version_mismatch"
            ),
            PreconditionRequiredException required => Problem(
                StatusCodes.Status428PreconditionRequired,
                "Precondition required",
                required.Message,
                "if_match_required"
            ),
            OperatorRequiredException operatorRequired => Problem(
                StatusCodes.Status401Unauthorized,
                "Unauthorized",
                operatorRequired.Message,
                "operator_required"
            ),
            DomainException domain when BadRequestCodes.Contains(domain.Code) => Problem(
                StatusCodes.Status400BadRequest,
                domain.Code == "invalid_amount" ? "Invalid amount" : "Bad request",
                domain.Message,
                domain.Code
            ),
            DomainException domain => Problem(StatusCodes.Status409Conflict, "Conflict", domain.Message, domain.Code),
            ProviderUnavailableException => null, // handled inside the use case; never expected here
            _ => null,
        };

        if (problem is null)
        {
            return false;
        }

        httpContext.Response.StatusCode = problem.Status!.Value;
        return await problemDetails.TryWriteAsync(
            new ProblemDetailsContext
            {
                HttpContext = httpContext,
                ProblemDetails = problem,
                Exception = exception,
            }
        );
    }

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "{Method} {Path} was abandoned by the client ({Exception}); its work was cancelled"
    )]
    private static partial void LogAborted(ILogger logger, string method, string path, string exception);

    private static ProblemDetails Problem(int status, string title, string detail, string code) =>
        new()
        {
            Status = status,
            Title = title,
            Detail = detail,
            Extensions = { [Problems.CodeKey] = code },
        };
}
