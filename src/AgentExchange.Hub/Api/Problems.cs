using AgentExchange.Contracts;

namespace AgentExchange.Hub.Api;

/// <summary>RFC 9457 problem responses with a stable <c>code</c> extension the Node and Bridge can switch on.</summary>
public static class Problems
{
    public static IResult Create(int status, string code, string detail) =>
        Results.Problem(
            statusCode: status,
            title: code,
            detail: detail,
            extensions: new Dictionary<string, object?> { ["code"] = code });

    /// <summary>A server-side failure: also carries the correlation id (also in the Hub log) and whether a retry may help.</summary>
    public static IResult Server(int status, string code, string detail, string correlationId, bool retryable) =>
        Results.Problem(
            statusCode: status,
            title: code,
            detail: detail,
            extensions: new Dictionary<string, object?> { ["code"] = code, ["correlationId"] = correlationId, ["retryable"] = retryable });

    public static IResult BadRequest(string code, string detail) => Create(StatusCodes.Status400BadRequest, code, detail);

    public static IResult Unauthorized(string detail) => Create(StatusCodes.Status401Unauthorized, ErrorCodes.Unauthenticated, detail);

    public static IResult Forbidden(string code, string detail) => Create(StatusCodes.Status403Forbidden, code, detail);

    public static IResult NotFound(string detail) => Create(StatusCodes.Status404NotFound, ErrorCodes.NotFound, detail);

    public static IResult Conflict(string code, string detail) => Create(StatusCodes.Status409Conflict, code, detail);

    public static IResult Unprocessable(string code, string detail) => Create(StatusCodes.Status422UnprocessableEntity, code, detail);
}

/// <summary>Thrown inside application services; mapped to a problem response by the endpoint layer.</summary>
public sealed class ProblemException(int status, string code, string detail) : Exception(detail)
{
    public int Status { get; } = status;

    public string Code { get; } = code;

    public IResult ToResult() => Problems.Create(Status, Code, Message);
}
