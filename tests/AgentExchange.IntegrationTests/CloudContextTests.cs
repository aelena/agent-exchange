using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AgentExchange.Contracts;
using AgentExchange.Hub.Context;
using AgentExchange.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using static AgentExchange.IntegrationTests.Infrastructure.HubFactory;

namespace AgentExchange.IntegrationTests;

/// <summary>Canned Jira Cloud / Confluence Cloud payloads shared by the cloud tests.</summary>
internal static class CloudPayloads
{
    public const string Email = "secret.person@example.com";
    public const string PageId = "98765";

    // Real Jira sends "updated" in the account's time zone (e.g. +0100), not UTC.
    public static string Issue(string key, string summary, string criterion, string updated = "2026-10-24T10:00:00.000+0000") => $$$"""
        {"key":"{{{key}}}","fields":{"summary":"{{{summary}}}","status":{"name":"In Review"},"priority":{"name":"Low"},"issuetype":{"name":"Bug"},
         "updated":"{{{updated}}}",
         "description":{"type":"doc","version":1,"content":[
           {"type":"paragraph","content":[{"type":"text","text":"Body of {{{key}}}"}]},
           {"type":"heading","attrs":{"level":2},"content":[{"type":"text","text":"Acceptance criteria"}]},
           {"type":"bulletList","content":[{"type":"listItem","content":[{"type":"paragraph","content":[{"type":"text","text":"{{{criterion}}}"}]}]}]}]} } }
        """;

    public static string SearchPage(string? next, params string[] issues) =>
        "{\"issues\":[" + string.Join(',', issues) + "]" + (next is null ? ",\"isLast\":true}" : $",\"nextPageToken\":\"{next}\",\"isLast\":false}}");

    public static string Page(int version, string storage) => JsonSerializer.Serialize(new Dictionary<string, object>
    {
        ["id"] = PageId,
        ["title"] = "Team scratchpad",
        ["version"] = new Dictionary<string, object> { ["number"] = version },
        ["body"] = new Dictionary<string, object> { ["storage"] = new Dictionary<string, object> { ["value"] = storage, ["representation"] = "storage" } },
        ["_links"] = new Dictionary<string, object> { ["webui"] = $"/spaces/ENG/pages/{PageId}/Team+scratchpad" },
    });

    public static string BasicAuth(string token) => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(Email + ":" + token));
}

/// <summary>The Cloud adapters against an in-process stub of the Jira and Confluence REST APIs.</summary>
public sealed class CloudAdapterTests : IAsyncLifetime
{
    private readonly string _tokenEnv = "AEX_TEST_ATLASSIAN_" + Guid.NewGuid().ToString("N");
    private readonly string _token = "tok-" + Guid.NewGuid().ToString("N");
    private readonly HttpClient _client = new();
    private AtlassianStub _stub = null!;

    private static readonly AtlassianRetryPolicy FastRetry = new(3, TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        Environment.SetEnvironmentVariable(_tokenEnv, _token);
        _stub = await AtlassianStub.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        Environment.SetEnvironmentVariable(_tokenEnv, null);
        _client.Dispose();
        await _stub.DisposeAsync();
    }

    private AtlassianHttp Http(AtlassianRetryPolicy? retry = null) => new(_client, CloudPayloads.Email, _tokenEnv, retry ?? FastRetry);

    private JiraSettings Jira(int max = 500) => new()
    {
        Mode = "cloud", BaseUrl = _stub.BaseUrl, Email = CloudPayloads.Email, ApiTokenEnv = _tokenEnv, ProjectKeys = ["DEMO"],
        AcceptanceCriteriaField = "customfield_10042", MaxIssues = max,
    };

    [Fact]
    public async Task Jira_search_pages_with_next_page_token_and_sends_basic_auth_jql_and_fields()
    {
        _stub.On("POST", JiraCloudAdapter.SearchPath, (r, hit) => AtlassianStub.Json(hit == 1
            ? CloudPayloads.SearchPage("page-2", CloudPayloads.Issue("DEMO-1", "One", "c1"), CloudPayloads.Issue("DEMO-2", "Two", "c2"))
            : CloudPayloads.SearchPage(null, CloudPayloads.Issue("DEMO-3", "Three", "c3"))));

        var issues = await new JiraCloudAdapter(Http(), Jira()).SearchAsync(Ct);

        Assert.Equal(["DEMO-1", "DEMO-2", "DEMO-3"], issues.Select(i => i.Key));
        Assert.Equal(["c3"], issues[2].AcceptanceCriteria);
        Assert.Equal(_stub.BaseUrl + "/browse/DEMO-3", issues[2].Url);
        Assert.Equal("In Review", issues[0].Status);

        var requests = _stub.Requests;
        Assert.Equal(2, requests.Count);
        Assert.All(requests, r => Assert.Equal(CloudPayloads.BasicAuth(_token), r.Authorization));
        var first = JsonDocument.Parse(requests[0].Body).RootElement;
        Assert.Equal("project in (DEMO) ORDER BY updated DESC", first.GetProperty("jql").GetString());
        Assert.Contains("customfield_10042", first.GetProperty("fields").EnumerateArray().Select(f => f.GetString()));
        Assert.False(first.TryGetProperty("nextPageToken", out _));
        Assert.Equal("page-2", JsonDocument.Parse(requests[1].Body).RootElement.GetProperty("nextPageToken").GetString());
    }

    [Fact]
    public async Task Jira_project_keys_may_be_one_comma_separated_entry()
    {
        // compose passes every key in one variable (AEX_JIRA_PROJECTS=ENG,OPS); blanks and repeats are dropped.
        _stub.On("POST", JiraCloudAdapter.SearchPath, (_, _) => AtlassianStub.Json(CloudPayloads.SearchPage(null, CloudPayloads.Issue("OPS-1", "One", "c"))));
        var settings = Jira();
        settings.ProjectKeys = ["ENG, OPS,", " eng ", ""];

        Assert.Single(await new JiraCloudAdapter(Http(), settings).SearchAsync(Ct));
        Assert.Equal("project in (ENG, OPS) ORDER BY updated DESC", JsonDocument.Parse(_stub.Requests[0].Body).RootElement.GetProperty("jql").GetString());
        Assert.Equal("Jira ENG, OPS", ContextValidation.SourceTitle(settings));

        settings.ProjectKeys = [" , "];
        Assert.Equal("Jira needs ProjectKeys or Jql.", ContextValidation.Validate(settings, new ContextPaths(".")));
    }

    [Fact]
    public async Task Jira_search_stops_at_max_issues()
    {
        _stub.On("POST", JiraCloudAdapter.SearchPath, (_, hit) => AtlassianStub.Json(
            CloudPayloads.SearchPage("more", CloudPayloads.Issue($"DEMO-{hit}", "x", "c"))));

        var issues = await new JiraCloudAdapter(Http(), Jira(max: 3)).SearchAsync(Ct);

        Assert.Equal(3, issues.Count);
        Assert.Equal(1, JsonDocument.Parse(_stub.Requests[^1].Body).RootElement.GetProperty("maxResults").GetInt32());
    }

    [Fact]
    public async Task Jira_429_is_retried_after_retry_after_and_then_succeeds()
    {
        _stub.On("POST", JiraCloudAdapter.SearchPath, (_, hit) => hit == 1
            ? new RetryAfterResult(1)
            : AtlassianStub.Json(CloudPayloads.SearchPage(null, CloudPayloads.Issue("DEMO-9", "Nine", "c"))));
        var started = DateTimeOffset.UtcNow;

        var issues = await new JiraCloudAdapter(Http(), Jira()).SearchAsync(Ct);

        Assert.Single(issues);
        Assert.Equal(2, _stub.Requests.Count);
        Assert.True(DateTimeOffset.UtcNow - started >= TimeSpan.FromMilliseconds(900), "Retry-After was not honoured");
    }

    [Fact]
    public async Task Jira_5xx_is_retried_then_reported_without_secrets_and_401_is_not_retried()
    {
        _stub.On("POST", JiraCloudAdapter.SearchPath, (_, _) => AtlassianStub.Json("{\"leak\":\"" + _token + "\"}", 503));
        var failure = await Assert.ThrowsAsync<SourceFetchException>(() => new JiraCloudAdapter(Http(), Jira()).SearchAsync(Ct));
        Assert.Equal(3, _stub.Requests.Count);
        Assert.Contains("503", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_token, failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(CloudPayloads.Email, failure.Message, StringComparison.Ordinal);

        _stub.On("GET", JiraCloudAdapter.IssuePath + "DEMO-1", (_, _) => AtlassianStub.Json("{}", 401));
        var unauthorized = await Assert.ThrowsAsync<SourceFetchException>(() => new JiraCloudAdapter(Http(), Jira()).GetIssueAsync("DEMO-1", Ct));
        Assert.Contains("401", unauthorized.Message, StringComparison.Ordinal);
        Assert.Single(_stub.Requests, r => r.Method == "GET");
    }

    [Fact]
    public async Task Jira_empty_search_is_confirmed_with_myself_so_rejected_credentials_are_an_error()
    {
        // Atlassian answers an anonymous (rejected-token) search with 200 and no issues; /myself tells the two apart.
        _stub.On("POST", JiraCloudAdapter.SearchPath, (_, _) => AtlassianStub.Json(CloudPayloads.SearchPage(null)));
        _stub.On("GET", JiraCloudAdapter.MyselfPath, (_, _) => AtlassianStub.Json("{}", 401));
        var failure = await Assert.ThrowsAsync<SourceFetchException>(() => new JiraCloudAdapter(Http(), Jira()).SearchAsync(Ct));
        Assert.Equal(HttpStatusCode.Unauthorized, failure.Status);
        Assert.Contains("anonymous", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_token, failure.Message, StringComparison.Ordinal);
        Assert.Equal(["POST", "GET"], _stub.Requests.Select(r => r.Method));

        // An accepted account with a genuinely empty project is still an empty, successful sync.
        _stub.On("GET", JiraCloudAdapter.MyselfPath, (_, _) => AtlassianStub.Json("{\"accountId\":\"a1\"}"));
        Assert.Empty(await new JiraCloudAdapter(Http(), Jira()).SearchAsync(Ct));
    }

    [Fact]
    public async Task Jira_comment_posts_adf_with_the_agent_attribution_and_returns_id_and_link()
    {
        _stub.On("POST", JiraCloudAdapter.IssuePath + "DEMO-7" + JiraCloudAdapter.CommentSuffix,
            (_, _) => AtlassianStub.Json("{\"id\":\"10042\"}", 201));

        var comment = await new JiraCloudAdapter(Http(), Jira()).AddCommentAsync("DEMO-7", "demo/claude-b", "Done: tests pass.\n\nSee PR #12\nand the log.", Ct);

        Assert.Equal("10042", comment.Id);
        Assert.Equal(_stub.BaseUrl + "/browse/DEMO-7?focusedCommentId=10042", comment.Url);
        var request = Assert.Single(_stub.Requests);
        Assert.Equal(CloudPayloads.BasicAuth(_token), request.Authorization);
        var body = JsonDocument.Parse(request.Body).RootElement.GetProperty("body");
        Assert.Equal("doc", body.GetProperty("type").GetString());
        var paragraphs = body.GetProperty("content").EnumerateArray().ToList();
        Assert.Equal(3, paragraphs.Count);
        Assert.Equal("demo/claude-b (agent, via AgentExchange):", paragraphs[0].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("Done: tests pass.", paragraphs[1].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal(["text", "hardBreak", "text"], paragraphs[2].GetProperty("content").EnumerateArray().Select(n => n.GetProperty("type").GetString()));
    }

    [Fact]
    public async Task Jira_comment_is_not_retried_after_a_5xx_but_is_after_429()
    {
        // A 5xx may already have created the comment: retrying could post it twice.
        _stub.On("POST", JiraCloudAdapter.IssuePath + "DEMO-7" + JiraCloudAdapter.CommentSuffix, (_, _) => AtlassianStub.Json("{}", 503));
        var failure = await Assert.ThrowsAsync<SourceFetchException>(() => new JiraCloudAdapter(Http(), Jira()).AddCommentAsync("DEMO-7", "a", "x", Ct));
        Assert.Contains("not retried", failure.Message, StringComparison.Ordinal);
        Assert.Single(_stub.Requests);

        // 429 means Jira did nothing yet, so that one is retried.
        _stub.On("POST", JiraCloudAdapter.IssuePath + "DEMO-8" + JiraCloudAdapter.CommentSuffix,
            (_, hit) => hit == 1 ? AtlassianStub.Json("{}", 429) : AtlassianStub.Json("{\"id\":\"7\"}", 201));
        Assert.Equal("7", (await new JiraCloudAdapter(Http(), Jira()).AddCommentAsync("DEMO-8", "a", "x", Ct)).Id);
    }

    [Fact]
    public async Task Jira_get_issue_maps_one_issue_and_404_is_null()
    {
        _stub.On("GET", JiraCloudAdapter.IssuePath + "DEMO-7", (_, _) => AtlassianStub.Json(CloudPayloads.Issue("DEMO-7", "Seven", "c7")));

        var issue = await new JiraCloudAdapter(Http(), Jira()).GetIssueAsync("DEMO-7", Ct);
        var missing = await new JiraCloudAdapter(Http(), Jira()).GetIssueAsync("DEMO-404", Ct);

        Assert.Equal("Seven", issue!.Summary);
        Assert.Equal(["c7"], issue.AcceptanceCriteria);
        Assert.Null(missing);
        Assert.Contains("fields=summary", _stub.Requests[0].Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Request_timeout_is_a_fetch_failure()
    {
        _stub.On("POST", JiraCloudAdapter.SearchPath, (_, _) => new DelayResult(TimeSpan.FromSeconds(3)));
        var quick = new AtlassianRetryPolicy(1, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromMilliseconds(300));

        var failure = await Assert.ThrowsAsync<SourceFetchException>(() => new JiraCloudAdapter(Http(quick), Jira()).SearchAsync(Ct));

        Assert.Contains("timed out", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Confluence_page_is_read_with_storage_body_version_title_and_link()
    {
        _stub.On("GET", ConfluenceCloudSource.PagesPath + CloudPayloads.PageId, (_, _) =>
            AtlassianStub.Json(CloudPayloads.Page(7, "<h2>Decisions</h2><ul><li>scores are 0..1</li></ul>")));
        var settings = new ScratchpadSettings { Mode = "cloud", BaseUrl = _stub.BaseUrl + "/wiki", PageId = CloudPayloads.PageId, Email = CloudPayloads.Email, ApiTokenEnv = _tokenEnv };

        var page = await new ConfluenceCloudSource(Http(), settings).FetchAsync(Ct);

        Assert.Equal("Team scratchpad", page.Title);
        Assert.Equal("7", page.Version);
        Assert.Equal("## Decisions\n\n- scores are 0..1", page.Markdown);
        Assert.Equal(_stub.BaseUrl + "/wiki/spaces/ENG/pages/98765/Team+scratchpad", page.Url);
        var request = Assert.Single(_stub.Requests);
        Assert.Equal("?body-format=storage", request.Query);
        Assert.Equal(CloudPayloads.BasicAuth(_token), request.Authorization);
    }

    private sealed class RetryAfterResult(int seconds) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            httpContext.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Task.CompletedTask;
        }
    }

    private sealed class DelayResult(TimeSpan delay) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            try
            {
                await Task.Delay(delay, httpContext.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            httpContext.Response.StatusCode = 200;
        }
    }
}

/// <summary>
/// The Hub in cloud mode against the stub: credentials never reach agents, and Jira/Confluence going down leaves
/// messaging and claims working while context turns <c>stale</c> with the error (AC-17, M3-CTX-3).
/// </summary>
public sealed class CloudContextTests(PostgresFixture postgres) : HubTestBase(postgres)
{
    private readonly string _tokenEnv = "AEX_TEST_HUB_ATLASSIAN_" + Guid.NewGuid().ToString("N");
    private readonly string _token = "tok-" + Guid.NewGuid().ToString("N");
    private AtlassianStub _stub = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected override IReadOnlyDictionary<string, string?> Settings => new Dictionary<string, string?>
    {
        [$"Workspaces:{WorkspaceSlug}:Jira:Mode"] = "cloud",
        [$"Workspaces:{WorkspaceSlug}:Jira:BaseUrl"] = _stub.BaseUrl,
        [$"Workspaces:{WorkspaceSlug}:Jira:Email"] = CloudPayloads.Email,
        [$"Workspaces:{WorkspaceSlug}:Jira:ApiTokenEnv"] = _tokenEnv,
        [$"Workspaces:{WorkspaceSlug}:Jira:ProjectKeys:0"] = "DEMO",
        [$"Workspaces:{WorkspaceSlug}:Scratchpad:Mode"] = "cloud",
        [$"Workspaces:{WorkspaceSlug}:Scratchpad:BaseUrl"] = _stub.BaseUrl,
        [$"Workspaces:{WorkspaceSlug}:Scratchpad:PageId"] = CloudPayloads.PageId,
        [$"Workspaces:{WorkspaceSlug}:Scratchpad:Email"] = CloudPayloads.Email,
        [$"Workspaces:{WorkspaceSlug}:Scratchpad:ApiTokenEnv"] = _tokenEnv,
    };

    protected override void ConfigureServices(IServiceCollection services) =>
        services.AddSingleton(new AtlassianRetryPolicy(2, TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)));

    public override async ValueTask InitializeAsync()
    {
        Environment.SetEnvironmentVariable(_tokenEnv, _token);
        _stub = await AtlassianStub.StartAsync();
        _stub.On("POST", JiraCloudAdapter.SearchPath, (_, _) => AtlassianStub.Json(CloudPayloads.SearchPage(null,
            CloudPayloads.Issue("DEMO-142", "Score contract", "scores are 0..1"), CloudPayloads.Issue("DEMO-150", "Other", "c", "2026-10-24T11:00:00.000+0100"))));
        _stub.On("GET", ConfluenceCloudSource.PagesPath + CloudPayloads.PageId, (_, _) =>
            AtlassianStub.Json(CloudPayloads.Page(3, "<p>Owner: <ac:link><ri:user ri:account-id=\"1\"/><ac:link-body>Ben</ac:link-body></ac:link></p>")));
        await base.InitializeAsync();
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await _stub.DisposeAsync();
        Environment.SetEnvironmentVariable(_tokenEnv, null);
    }

    [Fact]
    public async Task Agents_never_see_the_account_email_or_the_token()
    {
        var seed = await Hub.SeedDemoAsync();
        using var a = await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA);
        using var admin = Hub.CreateAdminClient();
        var reload = await (await admin.PostAsync(HubRoutes.Format(M3Routes.AdminReload, ("workspace", WorkspaceSlug)), null, Ct)).Content.ReadAsStringAsync(Ct);

        var texts = new[]
        {
            reload,
            await a.Http.GetStringAsync(a.Route(M3Routes.WorkspaceInfo), Ct),
            await a.Http.GetStringAsync(a.Route(M3Routes.Scratchpad), Ct),
            await a.Http.GetStringAsync(a.Route(HubRoutes.WorkItems), Ct),
            await a.Http.GetStringAsync(a.Route(HubRoutes.WorkItem, ("key", "DEMO-142")), Ct),
        };

        foreach (var text in texts)
        {
            Assert.DoesNotContain(CloudPayloads.Email, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(_token, text, StringComparison.Ordinal);
            Assert.DoesNotContain(_tokenEnv, text, StringComparison.Ordinal);
            Assert.DoesNotContain("Basic ", text, StringComparison.Ordinal);
        }

        var info = await ContextSourcesTests.InfoAsync(a);
        Assert.Equal(SourceStatuses.Ok, info.Jira.Status);
        Assert.Equal(2, info.Jira.ItemCount);
        Assert.Equal(_stub.BaseUrl, info.Jira.Url);
        await using (var db = Hub.CreateDbContext())
        {
            // A non-UTC "updated" offset is stored as the same instant (Npgsql refuses non-UTC offsets for timestamptz).
            var updated = db.WorkItems.Where(w => w.Key == "DEMO-150").Select(w => w.ExternalUpdatedAt).Single();
            Assert.Equal(new DateTimeOffset(2026, 10, 24, 10, 0, 0, TimeSpan.Zero), updated);
        }
        Assert.Equal("3", info.Scratchpad.Version);
        Assert.Equal("Team scratchpad", info.Scratchpad.Title);
        Assert.Contains("Owner: @Ben", (await ContextSourcesTests.ScratchpadAsync(a)).Markdown, StringComparison.Ordinal);
        Assert.All(_stub.Requests, r => Assert.Equal(CloudPayloads.BasicAuth(_token), r.Authorization));
    }

    [Fact]
    public async Task Sources_down_leave_messaging_and_claims_working_and_context_stale_with_the_last_good_content()
    {
        var seed = await Hub.SeedDemoAsync();
        using var a = await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA);
        using var b = await Hub.StartAgentAsync(seed.NodeTokenB, NodeB, AgentB);
        using var admin = Hub.CreateAdminClient();
        var reloadRoute = HubRoutes.Format(M3Routes.AdminReload, ("workspace", WorkspaceSlug));
        await AgentClient.ReadOkAsync<ReloadResponse>(await admin.PostAsync(reloadRoute, null, Ct));

        // Jira answers 503, Confluence goes away entirely.
        _stub.On("POST", JiraCloudAdapter.SearchPath, (_, _) => AtlassianStub.Json("{}", 503));
        _stub.On("GET", ConfluenceCloudSource.PagesPath + CloudPayloads.PageId, (_, _) => AtlassianStub.Json("{}", 500));
        var reload = await AgentClient.ReadOkAsync<ReloadResponse>(await admin.PostAsync(reloadRoute, null, Ct));
        await _stub.StopAsync();
        var down = await AgentClient.ReadOkAsync<ReloadResponse>(await admin.PostAsync(reloadRoute, null, Ct));

        foreach (var response in new[] { reload, down })
        {
            Assert.All(response.Sources, s =>
            {
                Assert.Equal(SourceStatuses.Stale, s.Status);
                Assert.False(string.IsNullOrEmpty(s.Error));
                Assert.NotNull(s.FetchedAt);
            });
        }

        Assert.Contains("unreachable", down.Sources.Single(s => s.Kind == SourceKinds.Jira).Error, StringComparison.Ordinal);

        var pad = await ContextSourcesTests.ScratchpadAsync(a);
        Assert.Equal(SourceStatuses.Stale, pad.Source.Status);
        Assert.Contains("Owner: @Ben", pad.Markdown, StringComparison.Ordinal);
        var context = await a.WorkContextAsync("DEMO-142");
        Assert.Equal(SourceStatuses.Stale, context.Freshness!.Status);
        Assert.Equal(["scores are 0..1"], context.Item.AcceptanceCriteria);

        // Messaging and claims are unaffected.
        var sent = await a.SendAsync(new SendMessageRequest([AgentB], "DEMO-142 still on?", "Jira is down; carry on.", MessageTypes.Question, "DEMO-142"));
        Assert.Contains((await b.InboxAsync()).Messages, m => m.MessageId == sent.MessageId);
        var claim = await a.ClaimAsync("DEMO-142");
        Assert.Equal("active", claim.State);
        var conflict = await b.ClaimRawAsync("DEMO-142", new ClaimRequest(), Guid.NewGuid().ToString("N"));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
    }

    [Fact]
    public async Task Never_reached_sources_report_error_and_an_empty_scratchpad()
    {
        await _stub.StopAsync();
        var seed = await Hub.SeedDemoAsync();
        using var a = await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA);
        using var admin = Hub.CreateAdminClient();

        var reload = await AgentClient.ReadOkAsync<ReloadResponse>(
            await admin.PostAsync(HubRoutes.Format(M3Routes.AdminReload, ("workspace", WorkspaceSlug)), null, Ct));

        Assert.All(reload.Sources, s =>
        {
            Assert.Equal(SourceStatuses.Error, s.Status);
            Assert.Null(s.FetchedAt);
        });
        var pad = await ContextSourcesTests.ScratchpadAsync(a);
        Assert.Equal(string.Empty, pad.Markdown);
        Assert.Equal(SourceStatuses.Error, pad.Source.Status);
    }

    [Fact]
    public async Task Agent_comments_on_a_jira_item_through_the_hub_once_per_idempotency_key()
    {
        var comments = 0;
        _stub.On("POST", JiraCloudAdapter.IssuePath + "DEMO-142" + JiraCloudAdapter.CommentSuffix,
            (_, _) => AtlassianStub.Json("{\"id\":\"" + (10000 + Interlocked.Increment(ref comments)) + "\"}", 201));
        var seed = await Hub.SeedDemoAsync();
        using var a = await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA);
        using var admin = Hub.CreateAdminClient();
        await admin.PostAsync(HubRoutes.Format(M3Routes.AdminReload, ("workspace", WorkspaceSlug)), null, Ct);

        var first = await AgentClient.ReadOkAsync<JiraCommentResponse>(await a.JiraCommentRawAsync("DEMO-142", "Contract agreed: scores are 0..1.", "c-1"));
        var again = await AgentClient.ReadOkAsync<JiraCommentResponse>(await a.JiraCommentRawAsync("DEMO-142", "Contract agreed: scores are 0..1.", "c-1"));

        Assert.Equal("10001", first.CommentId);
        Assert.Equal(_stub.BaseUrl + "/browse/DEMO-142?focusedCommentId=10001", first.Url);
        Assert.False(first.Replayed);
        Assert.Equal(first.CommentId, again.CommentId);
        Assert.True(again.Replayed);
        Assert.Equal(1, comments);
        var posted = _stub.Requests.Single(r => r.Method == "POST" && r.Path.EndsWith(JiraCloudAdapter.CommentSuffix, StringComparison.Ordinal));
        Assert.Contains(AgentA + " (agent, via AgentExchange):", posted.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(_token, first.Summary + first.Url, StringComparison.Ordinal);

        await using var db = Hub.CreateDbContext();
        Assert.Contains(db.AuditEvents.AsEnumerable(), e => e.Action == "jira.comment" && e.Detail!.Contains("10001", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Comments_are_refused_for_items_not_from_jira_and_jira_failures_are_explained()
    {
        _stub.On("POST", JiraCloudAdapter.IssuePath + "DEMO-142" + JiraCloudAdapter.CommentSuffix, (_, _) => AtlassianStub.Json("{}", 403));
        var seed = await Hub.SeedDemoAsync();
        using var a = await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA);
        using var admin = Hub.CreateAdminClient();
        await admin.PostAsync(HubRoutes.Format(M3Routes.AdminReload, ("workspace", WorkspaceSlug)), null, Ct);
        (await admin.PostAsJsonAsync(HubRoutes.AdminWorkItems, new UpsertWorkItemRequest(WorkspaceSlug, "DEMO-900", "Internal only"), AexProtocol.Json, Ct)).EnsureSuccessStatusCode();

        using var internalItem = await a.JiraCommentRawAsync("DEMO-900", "hello", "c-2");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, internalItem.StatusCode);
        Assert.Equal(JiraCommentErrorCodes.NotAJiraItem, await ProblemCodeAsync(internalItem));

        using var refused = await a.JiraCommentRawAsync("DEMO-142", "hello", "c-3");
        Assert.Equal(HttpStatusCode.BadGateway, refused.StatusCode);
        Assert.Equal(JiraCommentErrorCodes.JiraUnavailable, await ProblemCodeAsync(refused));

        using var empty = await a.JiraCommentRawAsync("DEMO-142", "   ", "c-4");
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
    }

    [Fact]
    public async Task Missing_token_variable_is_a_configuration_error_and_the_hub_still_serves()
    {
        Environment.SetEnvironmentVariable(_tokenEnv, null);
        var seed = await Hub.SeedDemoAsync();
        using var a = await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA);
        using var admin = Hub.CreateAdminClient();

        var reload = await AgentClient.ReadOkAsync<ReloadResponse>(
            await admin.PostAsync(HubRoutes.Format(M3Routes.AdminReload, ("workspace", WorkspaceSlug)), null, Ct));

        Assert.All(reload.Sources, s =>
        {
            Assert.Equal(SourceStatuses.Error, s.Status);
            Assert.Contains("is not set", s.Error, StringComparison.Ordinal);
        });
        Assert.Empty(_stub.Requests);
        Assert.NotEmpty(await a.AgentsAsync());
    }
}

/// <summary>Sources switched off: <c>disabled</c> in the info, <c>404 source_disabled</c> for the scratchpad.</summary>
public sealed class DisabledContextTests(PostgresFixture postgres) : HubTestBase(postgres)
{
    [Fact]
    public async Task Jira_comments_are_refused_without_a_jira_source()
    {
        var seed = await Hub.SeedDemoAsync();
        using var a = await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA);

        using var response = await a.JiraCommentRawAsync("DEMO-142", "hello", "c-1");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(JiraCommentErrorCodes.JiraCommentsDisabled, await ProblemCodeAsync(response));
    }

    [Fact]
    public async Task Unconfigured_workspace_reports_disabled_sources()
    {
        var seed = await Hub.SeedDemoAsync();
        using var a = await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA);

        var info = await ContextSourcesTests.InfoAsync(a);
        Assert.Equal("Demo", info.DisplayName);
        Assert.Equal(SourceStatuses.Disabled, info.Jira.Status);
        Assert.Equal(SourceStatuses.Disabled, info.Scratchpad.Status);

        var pad = await a.Http.GetAsync(a.Route(M3Routes.Scratchpad), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, pad.StatusCode);
        Assert.Equal(M3ErrorCodes.SourceDisabled, await ProblemCodeAsync(pad));

        var context = await a.WorkContextAsync("DEMO-142");
        Assert.Equal("internal", context.Source);
        Assert.Null(context.Freshness);
    }
}
