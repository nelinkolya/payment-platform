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
internal sealed class ApplicationExceptionHandler(IProblemDetailsService problemDetails) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken
    )
    {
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
            OperatorRequiredException operatorRequired => Problem(
                StatusCodes.Status401Unauthorized,
                "Unauthorized",
                operatorRequired.Message,
                "operator_required"
            ),
            DomainException { Code: "invalid_amount" } domain => Problem(
                StatusCodes.Status400BadRequest,
                "Invalid amount",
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

    private static ProblemDetails Problem(int status, string title, string detail, string code) =>
        new()
        {
            Status = status,
            Title = title,
            Detail = detail,
            Extensions = { [Problems.CodeKey] = code },
        };
}
