using AgentExchange.Contracts;
using AgentExchange.Hub.Application;

namespace AgentExchange.Hub.Api;

/// <summary>Enrollment codes for Nodes on other machines (docs/PROTOCOL.md §11).</summary>
public static class EnrollmentEndpoints
{
    public static IEndpointRouteBuilder MapEnrollmentEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(M3Routes.AdminEnrollmentCodes, async (CreateEnrollmentCodeRequest request, EnrollmentCodeService svc, CancellationToken ct) =>
                Results.Ok(await svc.IssueAsync(request, ct)))
            .RequireAuthorization(AuthSchemes.AdminPolicy)
            .WithTags("admin");

        // Anonymous: the code itself is the credential. Rate-limited per client IP; every failure looks the same.
        app.MapPost(M3Routes.NodeRedeem, async (RedeemEnrollmentRequest? request, EnrollmentCodeService svc, CancellationToken ct) =>
                Results.Ok(await svc.RedeemAsync(request, ct)))
            .AllowAnonymous()
            .RequireRateLimiting(RateLimits.PerIpRedeem)
            .WithTags("nodes");

        return app;
    }
}
