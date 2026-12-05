using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.RateLimiting;
using AgentExchange.Contracts;
using AgentExchange.Hub.Application;
using AgentExchange.Hub.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgentExchange.Hub.Api;

/// <summary>Authentication scheme, policy and rate-limit names of the chat-room UI (ADR-0004).</summary>
public static class UiAuthSchemes
{
    public const string Cookie = "UiCookie";
    public const string Policy = "ui";
    public const string LoginRateLimit = "ui-login";
    public const string PerHumanRateLimit = "per-human";

    /// <summary>The cookie is only ever sent to the UI API, never to node, agent or admin routes.</summary>
    public const string CookiePath = HubRoutes.Api + "/ui";
}

/// <summary>
/// Humans and the chat room: cookie authentication (HttpOnly, SameSite=Strict, Data Protection), the UI API
/// under <c>/api/v1/ui</c>, the Server-Sent Events stream, the admin route that creates humans, and the static
/// page at <c>/ui</c> (embedded resources; no build toolchain, no CDN). See PROTOCOL §9.
/// </summary>
public static class ChatRoom
{
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PresenceTouchInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private const int StreamBatchSize = 200;

    public static IServiceCollection AddChatRoom(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<HumanSessions>();
        services.AddScoped<RoomService>();
        services.AddScoped<AttachmentService>();

        var dataProtection = services.AddDataProtection().SetApplicationName("AgentExchange.Hub");
        if (configuration[$"{HubOptions.Section}:{nameof(HubOptions.UiKeysDirectory)}"] is { Length: > 0 } keys)
        {
            dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keys));
        }

        services.AddAuthentication().AddCookie(UiAuthSchemes.Cookie, o =>
        {
            o.Cookie.Name = UiAuth.CookieName;
            o.Cookie.Path = UiAuthSchemes.CookiePath;
            o.Cookie.HttpOnly = true;
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            o.Cookie.IsEssential = true;
            o.ExpireTimeSpan = TimeSpan.FromHours(12);
            o.SlidingExpiration = true;
            o.Events.OnRedirectToLogin = ctx => NodeTokenAuthenticationHandler.WriteProblemAsync(
                ctx.Response, StatusCodes.Status401Unauthorized, ErrorCodes.Unauthenticated, "Log in to the chat room first.");
            o.Events.OnRedirectToAccessDenied = ctx => NodeTokenAuthenticationHandler.WriteProblemAsync(
                ctx.Response, StatusCodes.Status403Forbidden, M3ErrorCodes.NotAHuman, "Only a logged-in human can use the chat room.");
            o.Events.OnValidatePrincipal = async ctx =>
            {
                // A rotated or revoked UI token ends every cookie issued for it.
                var db = ctx.HttpContext.RequestServices.GetRequiredService<HubDbContext>();
                if (ctx.Principal is null || !await HumanSessions.IsLoginValidAsync(db, ctx.Principal, ctx.HttpContext.RequestAborted))
                {
                    ctx.RejectPrincipal();
                    await ctx.HttpContext.SignOutAsync(UiAuthSchemes.Cookie);
                }
            };
        });

        services.AddAuthorizationBuilder()
            .AddPolicy(UiAuthSchemes.Policy, p => p.AddAuthenticationSchemes(UiAuthSchemes.Cookie).RequireClaim(HumanSessions.PrincipalClaim));

        services.AddRateLimiter(o =>
        {
            o.AddPolicy(UiAuthSchemes.LoginRateLimit, http =>
            {
                var limit = http.RequestServices.GetRequiredService<IOptions<HubOptions>>().Value.UiLoginAttemptsPerMinute;
                return RateLimitPartition.GetFixedWindowLimiter(
                    "ui-login:" + (http.Connection.RemoteIpAddress?.ToString() ?? "unknown"),
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = limit, Window = TimeSpan.FromMinutes(1) });
            });
            o.AddPolicy(UiAuthSchemes.PerHumanRateLimit, http =>
            {
                var limit = http.RequestServices.GetRequiredService<IOptions<HubOptions>>().Value.NodeRequestsPerMinute;
                return RateLimitPartition.GetFixedWindowLimiter(
                    "human:" + (http.User.FindFirstValue(HumanSessions.PrincipalClaim) ?? "anonymous"),
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = limit, Window = TimeSpan.FromMinutes(1) });
            });
        });

        return services;
    }

    public static IEndpointRouteBuilder MapChatRoom(this IEndpointRouteBuilder app)
    {
        app.MapPost(M3Routes.AdminHumans, async (CreateHumanRequest request, AdminService svc, CancellationToken ct) =>
        {
            var (response, alreadyExists) = await svc.CreateHumanAsync(request, ct);
            return alreadyExists
                ? Problems.Conflict(ErrorCodes.AlreadyEnrolled,
                    $"Human '{request.Handle}' already exists; their workspaces were updated and the UI token kept. Pass rotateToken=true to issue a new token.")
                : Results.Ok(response);
        }).RequireAuthorization(AuthSchemes.AdminPolicy).WithTags("admin");

        app.MapPost(M3Routes.AdminHumanRevoke, async (string handle, AdminService svc, CancellationToken ct) =>
            Results.Ok(await svc.RevokeHumanAsync(handle, ct))).RequireAuthorization(AuthSchemes.AdminPolicy).WithTags("admin");

        app.MapPost(M3Routes.UiLogin, async (HttpContext http, HumanSessions humans, CancellationToken ct) =>
        {
            var request = await ReadJsonAsync<UiLoginRequest>(http, ct);
            var login = await humans.LoginAsync(request, ct);
            await http.SignInAsync(UiAuthSchemes.Cookie, HumanSessions.ToClaimsPrincipal(login, UiAuthSchemes.Cookie));
            return Results.Ok(login.Me);
        }).AllowAnonymous().RequireRateLimiting(UiAuthSchemes.LoginRateLimit).WithTags("ui");

        var ui = app.MapGroup(string.Empty)
            .RequireAuthorization(UiAuthSchemes.Policy)
            .RequireRateLimiting(UiAuthSchemes.PerHumanRateLimit)
            .WithTags("ui");

        ui.MapPost(M3Routes.UiLogout, async (HttpContext http, HumanSessions humans, CancellationToken ct) =>
        {
            RequireJsonContent(http);
            await humans.LogoutAsync(http.User, ct);
            await http.SignOutAsync(UiAuthSchemes.Cookie);
            return Results.NoContent();
        });

        ui.MapGet(M3Routes.UiMe, (HttpContext http, HumanSessions humans, CancellationToken ct) => humans.MeAsync(http.User, ct));

        ui.MapGet(M3Routes.UiRoom, async (string workspace, string? before, string? after, int? limit, HttpContext http, HumanSessions humans, RoomService room, CancellationToken ct) =>
            await room.RoomAsync(await humans.ResolveAsync(http.User, workspace, ct), before, after, limit, ct));

        ui.MapGet(ReactionRoutes.UiPinned, async (string workspace, HttpContext http, HumanSessions humans, RoomService room, CancellationToken ct) =>
            await room.PinnedAsync(await humans.ResolveAsync(http.User, workspace, ct), ct));

        ui.MapGet(M3Routes.UiThread, async (string workspace, Guid threadId, string? after, int? limit, HttpContext http, HumanSessions humans, RoomService room, CancellationToken ct) =>
            await room.ThreadAsync(await humans.ResolveAsync(http.User, workspace, ct), threadId, after, limit, ct));

        ui.MapGet(M3Routes.UiParticipants, async (string workspace, HttpContext http, HumanSessions humans, RoomService room, CancellationToken ct) =>
            await room.ParticipantsAsync(await humans.ResolveAsync(http.User, workspace, ct), ct));

        ui.MapPost(M3Routes.UiMessages, async (string workspace, HttpContext http, HumanSessions humans, RoomService room, WorkPlanService plans, HubActivity activity, CancellationToken ct) =>
        {
            var request = await ReadJsonAsync<HumanPostRequest>(http, ct);
            var key = http.Request.Headers[AexHeaders.IdempotencyKey].ToString();
            var ctx = await humans.ResolveAsync(http.User, workspace, ct);
            try
            {
                var post = await room.PostAsync(ctx, request, key.Length == 0 ? null : CommandValidation.RequireIdempotencyKey(key), ct);
                activity.HumanPosted(ctx, post);
                if (post.IsReply && !post.Response.Replayed)
                {
                    // A human's answer in a parked item's thread makes it ready for its agent again (ADR-0009).
                    await plans.ResumeOnHumanReplyAsync(ctx, post.Response.ThreadId, post.Response.MessageId, ct);
                }

                return post.Response;
            }
            catch (ProblemException ex)
            {
                activity.Refused(ctx, "chat-room post", ex.Code, ex.Message);
                throw;
            }
        });

        ui.MapPost(ReactionRoutes.Ui, async (string workspace, Guid messageId, HttpContext http, HumanSessions humans, ReactionService svc, HubActivity activity, CancellationToken ct) =>
        {
            var request = await ReadJsonAsync<ReactionRequest>(http, ct);
            var ctx = await humans.ResolveAsync(http.User, workspace, ct);
            var reaction = await svc.ReactAsync(ctx, messageId, request, ct);
            activity.Reacted(ctx, reaction);
            return reaction;
        });

        ui.MapPost(AttachmentRoutes.Ui, async (string workspace, string? name, HttpContext http, HumanSessions humans, AttachmentService svc, CancellationToken ct) =>
        {
            // Raw image body: its image/* Content-Type is not CORS-safelisted, so a cross-site form can't send it either.
            var ctx = await humans.ResolveAsync(http.User, workspace, ct);
            return await svc.UploadAsync(ctx, http.Request.ContentType, http.Request.ContentLength, http.Request.Body, name, ct);
        });

        // Images load with the room, many at once: authenticated like the rest, but outside the per-human rate limit.
        app.MapGet(AttachmentRoutes.UiOne, async (string workspace, Guid attachmentId, HttpContext http, HumanSessions humans, AttachmentService svc, CancellationToken ct) =>
        {
            var ctx = await humans.ResolveAsync(http.User, workspace, ct);
            var (contentType, data) = await svc.GetAsync(ctx, attachmentId, ct);
            var headers = http.Response.Headers;
            headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
            headers.XContentTypeOptions = "nosniff";
            headers.ContentDisposition = "inline";
            headers.CacheControl = "private, max-age=31536000, immutable";
            return Results.Bytes(data, contentType);
        }).RequireAuthorization(UiAuthSchemes.Policy).WithTags("ui");

        ui.MapGet(M4bRoutes.UiBoard, async (string workspace, HttpContext http, HumanSessions humans, WorkPlanService plans, CancellationToken ct) =>
            await plans.BoardAsync(await humans.ResolveAsync(http.User, workspace, ct), ct));

        ui.MapPost(M4b2Routes.UiSupervision, async (string workspace, HttpContext http, HumanSessions humans, SupervisionService svc, CancellationToken ct) =>
        {
            var request = await ReadJsonAsync<SetSupervisionRequest>(http, ct);
            return await svc.SetAsync(await humans.ResolveAsync(http.User, workspace, ct), request, ct);
        });

        ui.MapPost(M4b2Routes.UiReview, async (string workspace, string key, HttpContext http, HumanSessions humans, WorkPlanService svc, CancellationToken ct) =>
        {
            var request = await ReadJsonAsync<ReviewDecisionRequest>(http, ct);
            return await svc.ReviewAsync(await humans.ResolveAsync(http.User, workspace, ct), key, request, ct);
        });

        ui.MapPost(M4b2Routes.UiScratchpadChange, async (string workspace, Guid changeId, HttpContext http, HumanSessions humans, ScratchpadChangeService svc, CancellationToken ct) =>
        {
            var request = await ReadJsonAsync<ReviewDecisionRequest>(http, ct);
            return await svc.DecideAsync(await humans.ResolveAsync(http.User, workspace, ct), changeId, request, ct);
        });

        ui.MapGet(M4cRoutes.UiRuns, async (string workspace, HttpContext http, HumanSessions humans, RunService svc, CancellationToken ct) =>
            await svc.ListAsync(await humans.ResolveAsync(http.User, workspace, ct), ct));

        ui.MapGet(UsageRoutes.UiUsage, async (string workspace, int? days, HttpContext http, HumanSessions humans, UsageService svc, CancellationToken ct) =>
        {
            var ctx = await humans.ResolveAsync(http.User, workspace, ct);
            return await svc.SummaryAsync(ctx.WorkspaceId, ctx.WorkspaceSlug, days, ct);
        });

        ui.MapPost(M4cRoutes.UiRunStop, async (string workspace, Guid runId, HttpContext http, HumanSessions humans, RunService svc, CancellationToken ct) =>
            await svc.StopAsync(await humans.ResolveAsync(http.User, workspace, ct), runId, ct));

        ui.MapPost(M4cRoutes.UiResume, async (string workspace, string key, HttpContext http, HumanSessions humans, WorkPlanService svc, CancellationToken ct) =>
        {
            var request = http.Request.ContentLength is > 0 ? await ReadJsonAsync<ResumeWorkRequest>(http, ct) : null;
            return await svc.ResumeAsync(await humans.ResolveAsync(http.User, workspace, ct), key, request, ct);
        });

        ui.MapGet(M3Routes.UiStream, StreamAsync);

        app.MapGet(M3Routes.UiPage, (HttpContext http) => UiAssets.Serve(http, "index.html")).AllowAnonymous().ExcludeFromDescription();
        app.MapGet(M3Routes.UiPage + "/{file}", (string file, HttpContext http) => UiAssets.Serve(http, file)).AllowAnonymous().ExcludeFromDescription();
        return app;
    }

    /// <summary>
    /// <c>text/event-stream</c> of the workspace's durable events (ADR-0003), strictly after <c>Last-Event-ID</c>
    /// (header, or <c>lastEventId</c> query) or, without one, after the current frontier. Each event: <c>id</c> = seq,
    /// <c>event</c> = <see cref="RoomEventKinds"/>, <c>data</c> = <see cref="RoomEvent"/> (references only). Keep-alive
    /// comments every 15 s; the stream also keeps the human's presence lease alive.
    /// </summary>
    private static async Task StreamAsync(
        string workspace,
        HttpContext http,
        HumanSessions humans,
        IDbContextFactory<HubDbContext> factory,
        EventSignal signal,
        TimeProvider clock,
        IHostApplicationLifetime lifetime)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, lifetime.ApplicationStopping);
        var ct = linked.Token;
        var ctx = await humans.ResolveAsync(http.User, workspace, ct);

        var lastEventId = http.Request.Headers["Last-Event-ID"].ToString();
        if (lastEventId.Length == 0)
        {
            lastEventId = http.Request.Query["lastEventId"].ToString();
        }

        long cursor;
        if (lastEventId.Length > 0)
        {
            if (!long.TryParse(lastEventId, NumberStyles.None, CultureInfo.InvariantCulture, out cursor))
            {
                throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed, "Malformed Last-Event-ID.");
            }
        }
        else
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            cursor = await EventStore.GetFrontierAsync(db, ct);
        }

        http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        http.Response.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache, no-store";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        await http.Response.WriteAsync($"retry: 3000\n: connected to {ctx.WorkspaceSlug} at event {cursor}\n\n", ct);
        await http.Response.Body.FlushAsync(ct);

        var lastWrite = clock.GetUtcNow();
        var lastTouch = lastWrite;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var wake = signal.Changed;
                var (written, full) = await WriteBatchAsync(http, factory, ctx, cursor, ct);
                if (written is { } last)
                {
                    cursor = last;
                    lastWrite = clock.GetUtcNow();
                }

                if (full)
                {
                    continue;
                }

                var now = clock.GetUtcNow();
                if (now - lastWrite >= KeepAliveInterval)
                {
                    await http.Response.WriteAsync(": keep-alive\n\n", ct);
                    await http.Response.Body.FlushAsync(ct);
                    lastWrite = now;
                }

                if (now - lastTouch >= PresenceTouchInterval)
                {
                    await humans.TouchAsync(ctx.SessionId, ct);
                    lastTouch = now;
                }

                await Task.WhenAny(wake, Task.Delay(PollInterval, ct));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Client went away or the Hub is stopping.
        }
        catch (IOException) when (http.RequestAborted.IsCancellationRequested)
        {
            // Connection reset mid-write.
        }
    }

    /// <summary>Write the next events (seq order) and return the last seq scanned, and whether the batch was full.</summary>
    private static async Task<(long? Last, bool Full)> WriteBatchAsync(HttpContext http, IDbContextFactory<HubDbContext> factory, SessionContext ctx, long cursor, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        // Seqs are drawn under the append lock and commit in order (ADR-0003): no lower seq can appear later.
        var batch = await db.Events.AsNoTracking()
            .Where(e => e.Seq > cursor && e.WorkspaceId == ctx.WorkspaceId)
            .OrderBy(e => e.Seq)
            .Take(StreamBatchSize)
            .ToListAsync(ct);
        if (batch.Count == 0)
        {
            return (null, false);
        }

        var targets = batch.Where(e => e.TargetAgentId is not null).Select(e => e.TargetAgentId!.Value).Distinct().ToList();
        var names = await db.RuntimeAgents.AsNoTracking().Where(a => targets.Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.AgentId, ct);
        foreach (var e in batch)
        {
            if (KindOf(e.Type) is not { } kind)
            {
                continue;
            }

            var data = new RoomEvent(e.Seq, kind, e.Type, e.RefId, e.TargetAgentId is { } t ? names.GetValueOrDefault(t) : null, e.WorkItemKey);
            await http.Response.WriteAsync(
                $"id: {e.Seq.ToString(CultureInfo.InvariantCulture)}\nevent: {kind}\ndata: {JsonSerializer.Serialize(data, AexProtocol.Json)}\n\n", ct);
        }

        await http.Response.Body.FlushAsync(ct);
        return (batch[^1].Seq, batch.Count == StreamBatchSize);
    }

    private static string? KindOf(string type) => type switch
    {
        EventTypes.MessageDelivered => RoomEventKinds.Message,
        EventTypes.MessageRead or EventTypes.MessageAcked or EventTypes.MessageReacted => RoomEventKinds.Receipt,
        EventTypes.ClaimAcquired or EventTypes.ClaimRenewed or EventTypes.ClaimReleased or EventTypes.ClaimExpired => RoomEventKinds.Claim,
        EventTypes.WorkCompleted or EventTypes.WorkReady or EventTypes.WorkReviewRequested or EventTypes.WorkReviewed
            or EventTypes.WorkParked or EventTypes.WorkResumed => RoomEventKinds.Work,
        EventTypes.RunStarted or EventTypes.RunStopRequested or EventTypes.RunStopped => RoomEventKinds.Run,
        EventTypes.DecisionRecorded => RoomEventKinds.Decision,
        EventTypes.SupervisionChanged => RoomEventKinds.Supervision,
        EventTypes.ScratchpadChanged => RoomEventKinds.Scratchpad,
        EventTypes.WorkspaceContextChanged => RoomEventKinds.Context,
        _ => null,
    };

    /// <summary>
    /// UI POST bodies must be <c>application/json</c>: a cross-site HTML form cannot send that without a CORS
    /// preflight, which the Hub never grants (CSRF defence in depth next to the SameSite=Strict cookie).
    /// </summary>
    private static void RequireJsonContent(HttpContext http)
    {
        if (!http.Request.HasJsonContentType())
        {
            throw new ProblemException(StatusCodes.Status415UnsupportedMediaType, M3ErrorCodes.UnsupportedMediaType,
                "Chat-room requests must have Content-Type: application/json.");
        }
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpContext http, CancellationToken ct)
        where T : class
    {
        RequireJsonContent(http);
        try
        {
            return await http.Request.ReadFromJsonAsync<T>(AexProtocol.Json, ct);
        }
        catch (JsonException)
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed, "Malformed JSON body.");
        }
    }
}

/// <summary>The static chat-room page, embedded in the Hub assembly (<c>Ui/*</c>) and served with a strict CSP.</summary>
public static class UiAssets
{
    private static readonly Dictionary<string, string> ContentTypes = new(StringComparer.Ordinal)
    {
        ["index.html"] = "text/html; charset=utf-8",
        ["room.css"] = "text/css; charset=utf-8",
        ["room.js"] = "text/javascript; charset=utf-8",
    };

    private const string ContentSecurityPolicy =
        "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data: blob:; connect-src 'self'; " +
        "base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    public static IResult Serve(HttpContext http, string file)
    {
        if (!ContentTypes.TryGetValue(file, out var contentType)
            || typeof(UiAssets).Assembly.GetManifestResourceStream("ui/" + file) is not { } stream)
        {
            return Problems.NotFound($"No such UI file '{file}'.");
        }

        var headers = http.Response.Headers;
        headers.ContentSecurityPolicy = ContentSecurityPolicy;
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers.CacheControl = "no-cache";
        return Results.Stream(stream, contentType);
    }
}
