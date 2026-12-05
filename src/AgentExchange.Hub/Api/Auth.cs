using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading.RateLimiting;
using AgentExchange.Contracts;
using AgentExchange.Hub.Application;
using AgentExchange.Hub.Domain;
using AgentExchange.Hub.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgentExchange.Hub.Api;

public static class AuthSchemes
{
    public const string Node = "NodeToken";
    public const string Admin = "AdminToken";

    public const string NodeIdClaim = "aex:node";
    public const string RoleClaim = "aex:role";

    public const string NodePolicy = "node";
    public const string AdminPolicy = "admin";

    public static string? GetNodeId(this ClaimsPrincipal user) => user.FindFirstValue(NodeIdClaim);
}

/// <summary>
/// Authenticates a Node by its opaque token <c>aexn_&lt;nodeId&gt;.&lt;secret&gt;</c>: Authorization header on REST,
/// or the <c>access_token</c> query parameter on the SignalR endpoint (browsers/WebSockets cannot set headers).
/// </summary>
public sealed class NodeTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    HubDbContext db,
    AuditLog audit) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var token = ReadToken();
        if (token is null)
        {
            return AuthenticateResult.NoResult();
        }

        if (!Tokens.TryParseNodeToken(token, out var nodeId, out _))
        {
            return AuthenticateResult.Fail("Malformed node token.");
        }

        var node = await db.Nodes.AsNoTracking()
            .Where(n => n.Id == nodeId)
            .Select(n => new { n.Id, n.CredentialHash, n.Revoked })
            .SingleOrDefaultAsync(Context.RequestAborted);

        if (node is null || node.Revoked || !Tokens.HashEquals(token, node.CredentialHash))
        {
            await audit.WriteAsync("node.authenticate", AuditOutcomes.Denied, nodeId: nodeId,
                detail: node is null ? "unknown node" : node.Revoked ? "revoked" : "bad credential",
                ct: Context.RequestAborted);
            return AuthenticateResult.Fail("Invalid node credential.");
        }

        var identity = new ClaimsIdentity(
            [new Claim(AuthSchemes.NodeIdClaim, node.Id), new Claim(AuthSchemes.RoleClaim, "node")],
            Scheme.Name);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties) =>
        WriteProblemAsync(Response, StatusCodes.Status401Unauthorized, ErrorCodes.Unauthenticated, "A valid node token is required.");

    private string? ReadToken()
    {
        var header = Request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return header["Bearer ".Length..].Trim();
        }

        if (Request.Path.StartsWithSegments(AexProtocol.NodesHubPath, StringComparison.OrdinalIgnoreCase))
        {
            var query = Request.Query["access_token"].ToString();
            return string.IsNullOrEmpty(query) ? null : query;
        }

        return null;
    }

    internal static Task WriteProblemAsync(HttpResponse response, int status, string code, string detail)
    {
        response.StatusCode = status;
        return response.WriteAsJsonAsync(
            new { type = "about:blank", title = code, status, detail, code },
            AexProtocol.Json,
            "application/problem+json");
    }
}

/// <summary>
/// Counts wrong admin tokens per client IP in a fixed one-minute window (<see cref="HubOptions.AdminFailedAttemptsPerMinutePerIp"/>).
/// It lives in the authentication handler because the endpoint rate limiter runs after authorization and never sees a
/// request that failed it. In memory: a Hub restart forgets the counts.
/// </summary>
public sealed class AdminAuthThrottle(IOptions<HubOptions> hubOptions) : IDisposable
{
    private readonly PartitionedRateLimiter<string> _failures = PartitionedRateLimiter.Create<string, string>(ip =>
        RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = Math.Max(1, hubOptions.Value.AdminFailedAttemptsPerMinutePerIp),
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        }));

    /// <summary>True when this address has used up its wrong attempts for the current window.</summary>
    public bool Blocked(string ip) => _failures.GetStatistics(ip) is { CurrentAvailablePermits: <= 0 };

    /// <summary>Records a wrong token; true when it was the last one this address gets in the current window.</summary>
    public bool Failed(string ip)
    {
        using var lease = _failures.AttemptAcquire(ip);
        return Blocked(ip);
    }

    public void Dispose() => _failures.Dispose();
}

/// <summary>
/// Operator token for admin routes (enrollment, seeding). Configured, never stored in the DB. A wrong token is audited,
/// and an address that keeps sending wrong ones is refused for the rest of the minute without its token being looked at.
/// </summary>
public sealed class AdminTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IOptions<HubOptions> hubOptions,
    AdminAuthThrottle throttle,
    AuditLog audit) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string AuthenticateAction = "admin.authenticate";

    private const string ThrottledItem = "aex:admin-throttled";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.NoResult();
        }

        var expected = hubOptions.Value.AdminToken;
        if (string.IsNullOrWhiteSpace(expected))
        {
            return AuthenticateResult.Fail("Admin token not configured on the Hub.");
        }

        var ip = Context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (throttle.Blocked(ip))
        {
            Context.Items[ThrottledItem] = true;
            return AuthenticateResult.Fail("Too many wrong admin tokens from this address.");
        }

        if (!Tokens.FixedTimeEquals(header["Bearer ".Length..].Trim(), expected))
        {
            // One row per wrong token, and the throttle caps those per address and minute: guessing cannot flood the audit trail.
            var last = throttle.Failed(ip);
            await audit.WriteAsync(AuthenticateAction, AuditOutcomes.Denied,
                detail: $"bad credential from {ip} on {Request.Method} {Request.Path}" + (last ? "; this address is refused for the rest of the minute" : string.Empty),
                ct: Context.RequestAborted);
            return AuthenticateResult.Fail("Invalid admin token.");
        }

        var identity = new ClaimsIdentity([new Claim(AuthSchemes.RoleClaim, "admin")], Scheme.Name);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (Context.Items.ContainsKey(ThrottledItem))
        {
            Response.Headers.RetryAfter = "60";
            return NodeTokenAuthenticationHandler.WriteProblemAsync(Response, StatusCodes.Status429TooManyRequests, ErrorCodes.RateLimited,
                "Too many wrong admin tokens from this address; wait a minute and retry.");
        }

        return NodeTokenAuthenticationHandler.WriteProblemAsync(Response, StatusCodes.Status401Unauthorized, ErrorCodes.Unauthenticated, "A valid admin token is required.");
    }
}
