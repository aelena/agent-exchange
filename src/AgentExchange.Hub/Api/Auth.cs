using System.Security.Claims;
using System.Text.Encodings.Web;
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

/// <summary>Operator token for admin routes (enrollment, seeding). Configured, never stored in the DB.</summary>
public sealed class AdminTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IOptions<HubOptions> hubOptions) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var expected = hubOptions.Value.AdminToken;
        if (string.IsNullOrWhiteSpace(expected))
        {
            return Task.FromResult(AuthenticateResult.Fail("Admin token not configured on the Hub."));
        }

        if (!Tokens.FixedTimeEquals(header["Bearer ".Length..].Trim(), expected))
        {
            return Task.FromResult(AuthenticateResult.Fail("Invalid admin token."));
        }

        var identity = new ClaimsIdentity([new Claim(AuthSchemes.RoleClaim, "admin")], Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties) =>
        NodeTokenAuthenticationHandler.WriteProblemAsync(Response, StatusCodes.Status401Unauthorized, ErrorCodes.Unauthenticated, "A valid admin token is required.");
}
