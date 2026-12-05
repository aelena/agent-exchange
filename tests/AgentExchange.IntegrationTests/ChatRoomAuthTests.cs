using System.Net;
using System.Net.Http.Json;
using System.Text;
using AgentExchange.Contracts;
using AgentExchange.Hub;
using AgentExchange.Hub.Domain;
using AgentExchange.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static AgentExchange.IntegrationTests.Infrastructure.HubFactory;

namespace AgentExchange.IntegrationTests;

/// <summary>
/// ADR-0004 / PROTOCOL §9: human creation, UI login with a hardened cookie, audit of failures, and strict
/// isolation between the cookie scheme and node/admin credentials.
/// </summary>
public sealed class ChatRoomAuthTests(PostgresFixture postgres) : HubTestBase(postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected override void ConfigureServices(IServiceCollection services) =>
        services.PostConfigure<HubOptions>(o => o.UiLoginAttemptsPerMinute = 8);

    [Fact]
    public async Task Creating_a_human_makes_a_human_agent_on_hub_ui_and_returns_the_token_once()
    {
        await Hub.SeedDemoAsync();
        using var admin = Hub.CreateAdminClient();

        var created = await admin.PostAsJsonAsync(M3Routes.AdminHumans, new CreateHumanRequest("antonio", "Antonio", [WorkspaceSlug]), AexProtocol.Json, Ct);
        var body = (await created.Content.ReadFromJsonAsync<CreateHumanResponse>(AexProtocol.Json, Ct))!;
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        Assert.StartsWith(UiAuth.TokenPrefix, body.UiToken, StringComparison.Ordinal);
        Assert.Equal([new AgentRef(WorkspaceSlug, "human/antonio")], body.Agents);

        await using (var db = Hub.CreateDbContext())
        {
            var agent = await db.RuntimeAgents.Include(a => a.Owner).SingleAsync(a => a.AgentId == "human/antonio", Ct);
            Assert.Equal(ParticipantKinds.Human, agent.Kind);
            Assert.Equal(PrincipalKinds.Human, agent.Owner!.Kind);
            Assert.True(await db.NodeEnrollments.AnyAsync(e => e.NodeId == SystemNodes.HubUi && e.RuntimeAgentId == agent.Id, Ct));
            var stored = await db.HumanTokens.SingleAsync(Ct);
            Assert.NotEqual(body.UiToken, stored.TokenHash);
            Assert.DoesNotContain(body.UiToken, stored.TokenHash, StringComparison.Ordinal);
        }

        // Same handle again: workspaces kept, token not re-issued.
        var again = await admin.PostAsJsonAsync(M3Routes.AdminHumans, new CreateHumanRequest("antonio", null, [WorkspaceSlug]), AexProtocol.Json, Ct);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal(ErrorCodes.AlreadyEnrolled, await ProblemCodeAsync(again));

        // A non-admin cannot create humans.
        using var anonymous = Hub.CreateClient();
        var denied = await anonymous.PostAsJsonAsync(M3Routes.AdminHumans, new CreateHumanRequest("mallory", null, [WorkspaceSlug]), AexProtocol.Json, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        // An agent id squatting on human/<handle> is never turned into a human.
        await admin.PostAsJsonAsync(HubRoutes.AdminAgents,
            new UpsertAgentRequest(WorkspaceSlug, "human/eve", "dev-a", "claude-code", [], []), AexProtocol.Json, Ct);
        var squat = await admin.PostAsJsonAsync(M3Routes.AdminHumans, new CreateHumanRequest("eve", null, [WorkspaceSlug]), AexProtocol.Json, Ct);
        Assert.Equal(HttpStatusCode.Conflict, squat.StatusCode);
        Assert.Equal(M3ErrorCodes.NotAHuman, await ProblemCodeAsync(squat));
    }

    [Fact]
    public async Task Login_issues_a_hardened_cookie_and_starts_a_hub_ui_session()
    {
        await Hub.SeedDemoAsync();
        var token = await Hub.CreateHumanAsync("antonio");
        using var human = new HumanClient(Hub.CreateClient());

        var login = await human.LoginRawAsync(token);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var cookie = Assert.Single(login.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith(UiAuth.CookieName + "=", cookie, StringComparison.Ordinal);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/api/v1/ui", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(token, cookie, StringComparison.Ordinal);

        var me = await AgentClient.ReadOkAsync<UiMe>(await human.MeRawAsync());
        Assert.Equal("antonio", me.Handle);
        Assert.Equal("Human antonio", me.DisplayName);
        Assert.Equal([new AgentRef(WorkspaceSlug, "human/antonio")], me.Agents);

        await using var db = Hub.CreateDbContext();
        var session = await db.AgentSessions.Include(s => s.RuntimeAgent).SingleAsync(s => s.NodeId == SystemNodes.HubUi, Ct);
        Assert.Equal("human/antonio", session.RuntimeAgent!.AgentId);
        Assert.True(await db.AuditEvents.AnyAsync(a => a.Action == "ui.login" && a.Outcome == AuditOutcomes.Allowed, Ct));
        Assert.NotNull((await db.HumanTokens.SingleAsync(Ct)).LastUsedAt);

        var participants = await human.ParticipantsAsync();
        Assert.True(participants.Single(p => p.AgentId == "human/antonio") is { Kind: ParticipantKinds.Human, Online: true });
    }

    [Fact]
    public async Task Failed_logins_are_refused_and_audited_and_non_human_tokens_never_work()
    {
        var seed = await Hub.SeedDemoAsync();
        await Hub.CreateHumanAsync("antonio");
        using var client = new HumanClient(Hub.CreateClient());

        var unknown = await client.LoginRawAsync(UiAuth.TokenPrefix + "not-a-real-token");
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        Assert.Equal(ErrorCodes.Unauthenticated, await ProblemCodeAsync(unknown));

        foreach (var nonHuman in new[] { seed.NodeTokenA, AdminToken, "aexd_whatever" })
        {
            var refused = await client.LoginRawAsync(nonHuman);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
            Assert.Equal(M3ErrorCodes.NotAHuman, await ProblemCodeAsync(refused));
        }

        // CSRF: a form post (or any non-JSON body) is rejected before the token is even looked at.
        var form = await client.Http.PostAsync(M3Routes.UiLogin, new FormUrlEncodedContent([new("token", "x")]), Ct);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, form.StatusCode);
        Assert.Equal(M3ErrorCodes.UnsupportedMediaType, await ProblemCodeAsync(form));

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.MeRawAsync()).StatusCode);
        await using var db = Hub.CreateDbContext();
        var denials = await db.AuditEvents.Where(a => a.Action == "ui.login" && a.Outcome == AuditOutcomes.Denied).ToListAsync(Ct);
        Assert.Equal(4, denials.Count);
        Assert.All(denials, d => Assert.DoesNotContain("aex", d.Detail ?? string.Empty, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Login_is_rate_limited_per_client()
    {
        await Hub.SeedDemoAsync();
        using var client = new HumanClient(Hub.CreateClient());
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 9; i++)
        {
            statuses.Add((await client.LoginRawAsync(UiAuth.TokenPrefix + "guess-" + i)).StatusCode);
        }

        Assert.All(statuses.Take(8), s => Assert.Equal(HttpStatusCode.Unauthorized, s));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[8]);
    }

    [Fact]
    public async Task The_cookie_and_node_credentials_are_isolated_from_each_other()
    {
        var seed = await Hub.SeedDemoAsync();
        using var agentA = await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA);
        var token = await Hub.CreateHumanAsync("antonio");
        using var human = new HumanClient(Hub.CreateClient());
        var cookie = (await human.LoginRawAsync(token)).Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        var uiRoutes = new[] { M3Routes.UiMe, human.Route(M3Routes.UiRoom), human.Route(M3Routes.UiParticipants), human.Route(M3Routes.UiStream) };

        // Node token + live delegation, or the admin token: never accepted on UI routes.
        using var admin = Hub.CreateAdminClient();
        foreach (var route in uiRoutes)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await agentA.Http.GetAsync(route, Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await admin.GetAsync(route, Ct)).StatusCode);
        }

        var nodePost = await agentA.Http.PostAsJsonAsync(human.Route(M3Routes.UiMessages), new HumanPostRequest("hi"), AexProtocol.Json, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, nodePost.StatusCode);

        // The cookie (sent by hand: browsers would not even send it outside /api/v1/ui) never authenticates node,
        // agent or admin routes.
        using var cookieOnly = Hub.CreateClient();
        foreach (var (method, route) in new[]
        {
            (HttpMethod.Get, agentA.Route(HubRoutes.Inbox)),
            (HttpMethod.Get, HubRoutes.Format(HubRoutes.NodeStatus, ("nodeId", SystemNodes.HubUi))),
            (HttpMethod.Post, HubRoutes.Format(HubRoutes.NodeSessions, ("nodeId", SystemNodes.HubUi))),
            (HttpMethod.Post, HubRoutes.AdminWorkspaces),
        })
        {
            using var request = new HttpRequestMessage(method, route) { Content = method == HttpMethod.Post ? JsonContent.Create(new { }) : null };
            request.Headers.Add("Cookie", cookie);
            Assert.Equal(HttpStatusCode.Unauthorized, (await cookieOnly.SendAsync(request, Ct)).StatusCode);
        }

        // hub-ui has no usable credential: a forged node token for it is refused.
        using var forged = Hub.CreateBearerClient($"{AexProtocol.NodeTokenPrefix}{SystemNodes.HubUi}.forged");
        Assert.Equal(HttpStatusCode.Unauthorized, (await forged.GetAsync(HubRoutes.Format(HubRoutes.NodeStatus, ("nodeId", SystemNodes.HubUi)), Ct)).StatusCode);
    }

    [Fact]
    public async Task Logout_ends_the_session_and_a_kept_copy_of_the_cookie_stops_working()
    {
        await Hub.SeedDemoAsync();
        var token = await Hub.CreateHumanAsync("antonio");
        using var human = new HumanClient(Hub.CreateClient());
        var login = await human.LoginRawAsync(token);
        var cookie = login.Headers.GetValues("Set-Cookie").Single().Split(';')[0];

        var formLogout = await human.Http.PostAsync(M3Routes.UiLogout, new StringContent("", Encoding.UTF8, "text/plain"), Ct);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, formLogout.StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await human.LogoutRawAsync()).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await human.MeRawAsync()).StatusCode);

        using var replay = Hub.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, M3Routes.UiMe);
        request.Headers.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, (await replay.SendAsync(request, Ct)).StatusCode);

        await using var db = Hub.CreateDbContext();
        var session = await db.AgentSessions.SingleAsync(s => s.NodeId == SystemNodes.HubUi, Ct);
        Assert.Equal(SessionStatuses.Ended, session.Status);
    }

    [Fact]
    public async Task Rotating_the_token_revokes_the_old_token_and_its_cookies()
    {
        await Hub.SeedDemoAsync();
        var oldToken = await Hub.CreateHumanAsync("antonio");
        using var human = new HumanClient(Hub.CreateClient());
        await human.LoginAsync(oldToken);

        using var admin = Hub.CreateAdminClient();
        var rotated = await admin.PostAsJsonAsync(M3Routes.AdminHumans, new CreateHumanRequest("antonio", null, [WorkspaceSlug], RotateToken: true), AexProtocol.Json, Ct);
        var newToken = (await AgentClient.ReadOkAsync<CreateHumanResponse>(rotated)).UiToken;
        Assert.NotEqual(oldToken, newToken);

        Assert.Equal(HttpStatusCode.Unauthorized, (await human.MeRawAsync()).StatusCode);
        using var fresh = new HumanClient(Hub.CreateClient());
        Assert.Equal(HttpStatusCode.Unauthorized, (await fresh.LoginRawAsync(oldToken)).StatusCode);
        Assert.Equal("antonio", (await fresh.LoginAsync(newToken)).Handle);
    }

    [Fact]
    public async Task Revoking_a_human_ends_their_logins_and_refuses_the_token_until_rotated()
    {
        await Hub.SeedDemoAsync();
        var token = await Hub.CreateHumanAsync("antonio");
        using var human = new HumanClient(Hub.CreateClient());
        await human.LoginAsync(token);
        using var second = new HumanClient(Hub.CreateClient());
        await second.LoginAsync(token);

        using var admin = Hub.CreateAdminClient();
        var route = HubRoutes.Format(M3Routes.AdminHumanRevoke, ("handle", "antonio"));
        var revoked = await AgentClient.ReadOkAsync<RevokeHumanResponse>(await admin.PostAsync(route, content: null, Ct));
        Assert.Equal("antonio", revoked.Handle);
        Assert.Equal(1, revoked.RevokedTokens);
        Assert.Equal(2, revoked.EndedLogins);

        // Both cookies stop working, the token can't log in again, and presence went offline at once.
        Assert.Equal(HttpStatusCode.Unauthorized, (await human.MeRawAsync()).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await second.MeRawAsync()).StatusCode);
        using var fresh = new HumanClient(Hub.CreateClient());
        Assert.Equal(HttpStatusCode.Unauthorized, (await fresh.LoginRawAsync(token)).StatusCode);
        await using (var db = Hub.CreateDbContext())
        {
            Assert.All(await db.AgentSessions.Where(s => s.NodeId == SystemNodes.HubUi).ToListAsync(Ct), s => Assert.Equal(SessionStatuses.Ended, s.Status));
            Assert.Contains(await db.AuditEvents.Select(e => e.Action).ToListAsync(Ct), a => a == "human.revoke");
        }

        // Idempotent, and the human (with their history) is still there: --rotate hands out a new token.
        var again = await AgentClient.ReadOkAsync<RevokeHumanResponse>(await admin.PostAsync(route, content: null, Ct));
        Assert.Equal(0, again.RevokedTokens);
        Assert.Equal(0, again.EndedLogins);
        var rotated = await admin.PostAsJsonAsync(M3Routes.AdminHumans, new CreateHumanRequest("antonio", null, [WorkspaceSlug], RotateToken: true), AexProtocol.Json, Ct);
        var newToken = (await AgentClient.ReadOkAsync<CreateHumanResponse>(rotated)).UiToken;
        Assert.Equal("antonio", (await fresh.LoginAsync(newToken)).Handle);
    }

    [Fact]
    public async Task Revoking_an_unknown_or_non_human_handle_is_refused()
    {
        await Hub.SeedDemoAsync();
        using var admin = Hub.CreateAdminClient();
        var unknown = await admin.PostAsync(HubRoutes.Format(M3Routes.AdminHumanRevoke, ("handle", "nobody")), content: null, Ct);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        // Agent owners are human principals too (nothing to revoke, zeros); the built-in system principal is not a human.
        var owner = await AgentClient.ReadOkAsync<RevokeHumanResponse>(await admin.PostAsync(HubRoutes.Format(M3Routes.AdminHumanRevoke, ("handle", "dev-a")), content: null, Ct));
        Assert.Equal(0, owner.RevokedTokens);
        var service = await admin.PostAsync(HubRoutes.Format(M3Routes.AdminHumanRevoke, ("handle", "system")), content: null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, service.StatusCode);
        Assert.Equal(M3ErrorCodes.NotAHuman, await ProblemCodeAsync(service));

        using var browser = Hub.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.PostAsync(HubRoutes.Format(M3Routes.AdminHumanRevoke, ("handle", "antonio")), content: null, Ct)).StatusCode);
    }

    [Fact]
    public async Task The_ui_page_is_served_with_a_strict_content_security_policy()
    {
        using var browser = Hub.CreateClient();
        var page = await browser.GetAsync(M3Routes.UiPage, Ct);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
        var csp = page.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("default-src 'none'", csp, StringComparison.Ordinal);
        Assert.Contains("script-src 'self'", csp, StringComparison.Ordinal);
        var html = await page.Content.ReadAsStringAsync(Ct);
        Assert.Contains("/ui/room.js", html, StringComparison.Ordinal);
        Assert.DoesNotContain("http://", html, StringComparison.Ordinal);
        Assert.DoesNotContain("https://", html, StringComparison.Ordinal);

        foreach (var (file, type) in new[] { ("room.js", "text/javascript"), ("room.css", "text/css") })
        {
            var asset = await browser.GetAsync($"{M3Routes.UiPage}/{file}", Ct);
            Assert.Equal(HttpStatusCode.OK, asset.StatusCode);
            Assert.Equal(type, asset.Content.Headers.ContentType?.MediaType);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync($"{M3Routes.UiPage}/appsettings.json", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync($"{M3Routes.UiPage}/..%2Fappsettings.json", Ct)).StatusCode);
    }
}
