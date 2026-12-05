using AgentExchange.Contracts;
using AgentExchange.Hub.Application;
using Microsoft.AspNetCore.Mvc;

namespace AgentExchange.Hub.Api;

/// <summary>
/// Agent-attributed workspace routes (PROTOCOL §2.2). Each requires the node token and a live session
/// delegation for that node; <c>{workspace}</c> must be the session's workspace (<c>403 workspace_forbidden</c>).
/// </summary>
public static class WorkspaceEndpoints
{
    public static IEndpointRouteBuilder MapWorkspaceEndpoints(this IEndpointRouteBuilder app)
    {
        var ws = app.MapGroup(string.Empty)
            .RequireAuthorization(AuthSchemes.NodePolicy)
            .RequireRateLimiting(RateLimits.PerNode)
            .WithTags("workspaces");

        ws.MapGet(HubRoutes.Agents, async (string workspace, HttpContext http, SessionContextResolver sessions, WorkspaceService svc, CancellationToken ct) =>
            await svc.ListAgentsAsync(await sessions.ResolveAsync(http, workspace, ct), ct));

        ws.MapPost(HubRoutes.Messages, async (
            string workspace,
            SendMessageRequest? request,
            [FromHeader(Name = AexHeaders.IdempotencyKey)] string? idempotencyKey,
            HttpContext http,
            SessionContextResolver sessions,
            MessagingService svc,
            CancellationToken ct) =>
            await Logged(http, workspace, sessions, "send", async ctx =>
            {
                var response = await svc.SendAsync(ctx, request, idempotencyKey, ct);
                http.Activity().MessageSent(ctx, request!, response);
                return response;
            }, ct));

        ws.MapPost(HubRoutes.ThreadReplies, async (
            string workspace,
            Guid threadId,
            ReplyRequest? request,
            [FromHeader(Name = AexHeaders.IdempotencyKey)] string? idempotencyKey,
            HttpContext http,
            SessionContextResolver sessions,
            MessagingService svc,
            CancellationToken ct) =>
            await Logged(http, workspace, sessions, "reply", async ctx =>
            {
                var response = await svc.ReplyAsync(ctx, threadId, request, idempotencyKey, ct);
                http.Activity().Replied(ctx, threadId, request!, response);
                return response;
            }, ct));

        ws.MapGet(HubRoutes.Inbox, async (
            string workspace,
            bool? unread,
            bool? unacked,
            string? after,
            int? limit,
            HttpContext http,
            SessionContextResolver sessions,
            MessagingService svc,
            CancellationToken ct) =>
            await Logged(http, workspace, sessions, "inbox", async ctx =>
            {
                var page = await svc.InboxAsync(ctx, unread ?? false, unacked ?? false, after, limit, ct);
                http.Activity().InboxFetched(ctx, unread ?? false, unacked ?? false, page, http.Request.Headers[AexHeaders.Purpose].ToString());
                return page;
            }, ct));

        ws.MapGet(HubRoutes.ThreadMessages, async (
            string workspace,
            Guid threadId,
            string? after,
            int? limit,
            HttpContext http,
            SessionContextResolver sessions,
            MessagingService svc,
            CancellationToken ct) =>
            await Logged(http, workspace, sessions, "read thread", async ctx =>
            {
                var page = await svc.ThreadAsync(ctx, threadId, after, limit, ct);
                http.Activity().ThreadRead(ctx, threadId, page);
                return page;
            }, ct));

        ws.MapPost(HubRoutes.MessageRead, async (string workspace, Guid messageId, HttpContext http, SessionContextResolver sessions, MessagingService svc, CancellationToken ct) =>
            await Logged(http, workspace, sessions, "mark read", async ctx =>
            {
                var receipt = await svc.MarkReadAsync(ctx, messageId, ct);
                http.Activity().Receipt(ctx, "read", receipt);
                return receipt;
            }, ct));

        ws.MapPost(HubRoutes.MessageAck, async (string workspace, Guid messageId, HttpContext http, SessionContextResolver sessions, MessagingService svc, CancellationToken ct) =>
            await Logged(http, workspace, sessions, "ack", async ctx =>
            {
                var receipt = await svc.AckAsync(ctx, messageId, ct);
                http.Activity().Receipt(ctx, "acked", receipt);
                return receipt;
            }, ct));

        ws.MapPost(ReactionRoutes.Hub, async (string workspace, Guid messageId, ReactionRequest? request, HttpContext http, SessionContextResolver sessions, ReactionService svc, CancellationToken ct) =>
            await Logged(http, workspace, sessions, "react", async ctx =>
            {
                var reaction = await svc.ReactAsync(ctx, messageId, request, ct);
                http.Activity().Reacted(ctx, reaction);
                return reaction;
            }, ct));

        ws.MapGet(CatchUpRoutes.Hub, async (string workspace, string? since, HttpContext http, SessionContextResolver sessions, CatchUpService svc, CancellationToken ct) =>
            await Logged(http, workspace, sessions, "catch up", async ctx =>
            {
                var result = await svc.CatchUpAsync(ctx, since, ct);
                http.Activity().CaughtUp(ctx, result);
                return result;
            }, ct));

        ws.MapGet(HubRoutes.OpenLoops, async (string workspace, HttpContext http, SessionContextResolver sessions, MessagingService svc, CancellationToken ct) =>
            await svc.OpenLoopsAsync(await sessions.ResolveAsync(http, workspace, ct), ct));

        ws.MapGet(HubRoutes.WorkItems, async (string workspace, string? epic, string? state, HttpContext http, SessionContextResolver sessions, WorkPlanService svc, CancellationToken ct) =>
            await svc.ListAsync(await sessions.ResolveAsync(http, workspace, ct), epic, state, ct));

        // M4b work model (ADR-0007).
        ws.MapGet(M4bRoutes.Epic, async (string workspace, string key, HttpContext http, SessionContextResolver sessions, WorkPlanService svc, CancellationToken ct) =>
            await svc.EpicAsync(await sessions.ResolveAsync(http, workspace, ct), key, ct));

        ws.MapPost(M4bRoutes.WorkNext, async (
            string workspace,
            WorkNextRequest? request,
            [FromHeader(Name = AexHeaders.IdempotencyKey)] string? idempotencyKey,
            HttpContext http,
            SessionContextResolver sessions,
            WorkPlanService svc,
            CancellationToken ct) =>
            await Logged(http, workspace, sessions, "work next", ctx => svc.NextAsync(ctx, request, idempotencyKey, ct), ct));

        ws.MapPost(M4bRoutes.WorkComplete, async (string workspace, string key, WorkCompleteRequest? request, HttpContext http, SessionContextResolver sessions, WorkPlanService svc, CancellationToken ct) =>
            await Logged(http, workspace, sessions, $"complete {key}", ctx => svc.CompleteAsync(ctx, key, request, ct), ct));

        // M4c unattended runs (ADR-0009).
        ws.MapPost(M4cRoutes.WorkPark, async (string workspace, string key, WorkParkRequest? request, HttpContext http, SessionContextResolver sessions, WorkPlanService svc, CancellationToken ct) =>
            await Logged(http, workspace, sessions, $"park {key}", ctx => svc.ParkAsync(ctx, key, request, ct), ct));

        ws.MapPost(M4cRoutes.Runs, async (string workspace, StartRunRequest? request, HttpContext http, SessionContextResolver sessions, RunService svc, CancellationToken ct) =>
            await Logged(http, workspace, sessions, "start run", ctx => svc.StartAsync(ctx, request, ct), ct));

        ws.MapGet(M4cRoutes.Runs, async (string workspace, HttpContext http, SessionContextResolver sessions, RunService svc, CancellationToken ct) =>
            await svc.ListAsync(await sessions.ResolveAsync(http, workspace, ct), ct));

        ws.MapGet(M4cRoutes.Run, async (string workspace, Guid runId, HttpContext http, SessionContextResolver sessions, RunService svc, CancellationToken ct) =>
            await svc.GetAsync(await sessions.ResolveAsync(http, workspace, ct), runId, ct));

        ws.MapPost(M4cRoutes.Run, async (string workspace, Guid runId, RunUpdateRequest? request, HttpContext http, SessionContextResolver sessions, RunService svc, CancellationToken ct) =>
            await Logged(http, workspace, sessions, "update run", ctx => svc.UpdateAsync(ctx, runId, request, ct), ct));

        ws.MapPost(M4b2Routes.ScratchpadChanges, async (
            string workspace,
            ScratchpadUpdateRequest? request,
            [FromHeader(Name = AexHeaders.IdempotencyKey)] string? idempotencyKey,
            HttpContext http,
            SessionContextResolver sessions,
            ScratchpadChangeService svc,
            CancellationToken ct) =>
            await Logged(http, workspace, sessions, "scratchpad update", ctx => svc.RequestAsync(ctx, request, idempotencyKey, ct), ct));

        ws.MapPost(JiraCommentRoutes.Comments, async (
            string workspace,
            string key,
            JiraCommentRequest? request,
            [FromHeader(Name = AexHeaders.IdempotencyKey)] string? idempotencyKey,
            HttpContext http,
            SessionContextResolver sessions,
            JiraCommentService svc,
            CancellationToken ct) =>
            await Logged(http, workspace, sessions, "jira comment", ctx => svc.CommentAsync(ctx, key, request, idempotencyKey, ct), ct));

        ws.MapPost(UsageRoutes.Usage, async (string workspace, UsageReport? report, HttpContext http, SessionContextResolver sessions, UsageService svc, CancellationToken ct) =>
            await svc.RecordAsync(await sessions.ResolveAsync(http, workspace, ct), report, ct));

        ws.MapGet(UsageRoutes.Usage, async (string workspace, int? days, HttpContext http, SessionContextResolver sessions, UsageService svc, CancellationToken ct) =>
        {
            var ctx = await sessions.ResolveAsync(http, workspace, ct);
            return await svc.SummaryAsync(ctx.WorkspaceId, ctx.WorkspaceSlug, days, ct);
        });

        ws.MapGet(M4b2Routes.ScratchpadChanges, async (string workspace, string? status, HttpContext http, SessionContextResolver sessions, ScratchpadChangeService svc, CancellationToken ct) =>
            await svc.ListAsync(await sessions.ResolveAsync(http, workspace, ct), status, ct));

        ws.MapGet(M4b2Routes.WorkDigest, async (string workspace, HttpContext http, SessionContextResolver sessions, WorkPlanService svc, CancellationToken ct) =>
            await svc.DigestAsync(await sessions.ResolveAsync(http, workspace, ct), ct));

        ws.MapGet(M4bRoutes.Decisions, async (string workspace, [FromQuery(Name = "workItem")] string? workItem, int? limit, HttpContext http, SessionContextResolver sessions, WorkPlanService svc, CancellationToken ct) =>
            await svc.DecisionsAsync(await sessions.ResolveAsync(http, workspace, ct), workItem, limit, ct));

        ws.MapGet(HubRoutes.WorkItem, async (string workspace, string key, HttpContext http, SessionContextResolver sessions, WorkspaceService svc, CancellationToken ct) =>
            await svc.GetWorkContextAsync(await sessions.ResolveAsync(http, workspace, ct), key, ct));

        ws.MapPost(HubRoutes.WorkItemClaims, async (
            string workspace,
            string key,
            ClaimRequest? request,
            [FromHeader(Name = AexHeaders.IdempotencyKey)] string? idempotencyKey,
            HttpContext http,
            SessionContextResolver sessions,
            ClaimService svc,
            CancellationToken ct) =>
            await Logged(http, workspace, sessions, $"claim {key}", async ctx =>
            {
                var claim = await svc.AcquireAsync(ctx, key, request, idempotencyKey, ct);
                http.Activity().Claim(ctx, "acquired", claim);
                return claim;
            }, ct));

        ws.MapPost(HubRoutes.ClaimRenew, async (string workspace, Guid claimId, FencedRequest? request, HttpContext http, SessionContextResolver sessions, ClaimService svc, CancellationToken ct) =>
            await Logged(http, workspace, sessions, "renew claim", async ctx =>
            {
                var claim = await svc.RenewAsync(ctx, claimId, request, ct);
                http.Activity().Claim(ctx, "renewed", claim);
                return claim;
            }, ct));

        ws.MapPost(HubRoutes.ClaimRelease, async (string workspace, Guid claimId, FencedRequest? request, HttpContext http, SessionContextResolver sessions, ClaimService svc, CancellationToken ct) =>
            await Logged(http, workspace, sessions, "release claim", async ctx =>
            {
                var claim = await svc.ReleaseAsync(ctx, claimId, request, ct);
                http.Activity().Claim(ctx, "released", claim);
                return claim;
            }, ct));

        return app;
    }

    /// <summary>Resolve the session, run the action, and record refusals (conflicts, ACL denials) in the activity log.</summary>
    private static async Task<T> Logged<T>(HttpContext http, string workspace, SessionContextResolver sessions, string action, Func<SessionContext, Task<T>> body, CancellationToken ct)
    {
        var ctx = await sessions.ResolveAsync(http, workspace, ct);
        try
        {
            return await body(ctx);
        }
        catch (ProblemException ex)
        {
            http.Activity().Refused(ctx, action, ex.Code, ex.Message);
            throw;
        }
    }

    private static HubActivity Activity(this HttpContext http) => http.RequestServices.GetRequiredService<HubActivity>();
}
