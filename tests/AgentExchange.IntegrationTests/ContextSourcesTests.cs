using System.Net;
using System.Net.Http.Json;
using AgentExchange.Contracts;
using AgentExchange.Hub.Application;
using AgentExchange.Hub.Infrastructure;
using AgentExchange.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using static AgentExchange.IntegrationTests.Infrastructure.HubFactory;

namespace AgentExchange.IntegrationTests;

/// <summary>M3-CTX-1/2 (ADR-0005): fake Jira and a fake scratchpad file, synced by the Hub and read by agents.</summary>
public sealed class ContextSourcesTests(PostgresFixture postgres) : HubTestBase(postgres)
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aex-ctx-").FullName;

    private string Fixture => Path.Combine(_dir, "issues.json");

    private string Pad => Path.Combine(_dir, "scratchpad.md");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected override IReadOnlyDictionary<string, string?> Settings
    {
        get
        {
            File.Copy(Path.Combine(RepoRoot(), "examples", "fake-jira", "issues.json"), Fixture, overwrite: true);
            File.WriteAllText(Pad, "# Team pad\n\n- decision one\n");
            return new Dictionary<string, string?>
            {
                [$"Workspaces:{WorkspaceSlug}:DisplayName"] = "Demo Engineering (configured)",
                [$"Workspaces:{WorkspaceSlug}:Jira:Mode"] = "fake",
                [$"Workspaces:{WorkspaceSlug}:Jira:BaseUrl"] = "https://example.atlassian.net",
                [$"Workspaces:{WorkspaceSlug}:Jira:ProjectKeys:0"] = "DEMO",
                [$"Workspaces:{WorkspaceSlug}:Jira:FixturePath"] = Fixture,
                [$"Workspaces:{WorkspaceSlug}:Scratchpad:Mode"] = "fake",
                [$"Workspaces:{WorkspaceSlug}:Scratchpad:FixturePath"] = Pad,
            };
        }
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task Fake_jira_issues_become_work_items_with_criteria_and_freshness_soon_after_the_workspace_exists()
    {
        var seed = await Hub.SeedDemoAsync(); // also upserts an internal DEMO-142: Jira must win either way
        using var a = await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA);

        var items = await PollAsync(async () => await a.WorkItemsAsync(), list => list.Count(i => i.Source == "jira") == 6);

        var story = items.Single(i => i.Key == "DEMO-142");
        Assert.Equal("Image-search API: similarity score contract", story.Title);
        Assert.Equal(4, story.AcceptanceCriteria.Count);
        Assert.Equal("In Progress", story.Status);
        Assert.Equal("High", story.Priority);
        Assert.Equal("Story", story.IssueType);
        Assert.Equal("https://example.atlassian.net/browse/DEMO-142", story.Url);
        Assert.NotNull(story.SourceUpdatedAt);
        Assert.Contains("@Ana Frontend", story.Description, StringComparison.Ordinal);

        var context = await a.WorkContextAsync("DEMO-142");
        Assert.Equal("jira", context.Source);
        Assert.NotNull(context.Freshness);
        Assert.Equal(SourceStatuses.Ok, context.Freshness!.Status);
        Assert.NotNull(context.Freshness.FetchedAt);
        Assert.Equal(6, context.Freshness.ItemCount);

        // A seed run after the sync does not overwrite the Jira-owned item.
        using var admin = Hub.CreateAdminClient();
        (await admin.PostAsJsonAsync(HubRoutes.AdminWorkItems, new UpsertWorkItemRequest(WorkspaceSlug, "DEMO-142", "Internal title"), AexProtocol.Json, Ct)).EnsureSuccessStatusCode();
        Assert.Equal("Image-search API: similarity score contract", (await a.WorkContextAsync("DEMO-142")).Item.Title);

        var info = await InfoAsync(a);
        Assert.Equal("Demo Engineering (configured)", info.DisplayName);
        Assert.Equal(SourceStatuses.Ok, info.Jira.Status);
        Assert.Equal(["DEMO"], info.Jira.ProjectKeys);
        Assert.Equal("https://example.atlassian.net", info.Jira.Url);
    }

    [Fact]
    public async Task Reload_returns_the_edited_scratchpad_and_hints_every_node_in_the_workspace()
    {
        var seed = await Hub.SeedDemoAsync();
        using var a = await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA);
        var first = await ReloadAsync();
        Assert.All(first.Sources, s => Assert.Equal(SourceStatuses.Ok, s.Status));

        var pad = await ScratchpadAsync(a);
        Assert.Equal("Team pad", pad.Source.Title);
        Assert.Contains("decision one", pad.Markdown, StringComparison.Ordinal);
        Assert.False(pad.Truncated);
        var v1 = pad.Source.Version;

        var hints = new List<NodeConfigChangedHint>();
        var hinted = new TaskCompletionSource<NodeConfigChangedHint>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var connB = Hub.CreateHubConnection(seed.NodeTokenB);
        connB.On<NodeConfigChangedHint>(nameof(INodeClient.NodeConfigChanged), h =>
        {
            hints.Add(h);
            hinted.TrySetResult(h);
        });
        await connB.StartAsync(Ct);

        await File.WriteAllTextAsync(Pad, "# Team pad\n\n- decision one\n- decision two: scores are 0..1\n", Ct);
        var reload = await ReloadAsync();

        var after = await ScratchpadAsync(a);
        Assert.NotEqual(v1, after.Source.Version);
        Assert.Contains("decision two", after.Markdown, StringComparison.Ordinal);
        Assert.Equal(after.Source.Version, reload.Sources.Single(s => s.Kind == SourceKinds.Scratchpad).Version);

        var hint = await hinted.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        var page = await Hub.Services.GetEventPageAsync(NodeB, hint.EventCursor - 1);
        Assert.Contains(page.Events, e => e.Type == EventTypes.WorkspaceContextChanged && e.Seq == hint.EventCursor && e.AgentId is null);
    }

    [Fact]
    public async Task Broken_fixture_keeps_the_last_good_snapshot_as_stale_with_the_error()
    {
        var seed = await Hub.SeedDemoAsync();
        using var a = await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA);
        await ReloadAsync();

        await File.WriteAllTextAsync(Fixture, "{ not json", Ct);
        File.Delete(Pad);
        var reload = await ReloadAsync();

        var jira = reload.Sources.Single(s => s.Kind == SourceKinds.Jira);
        Assert.Equal(SourceStatuses.Stale, jira.Status);
        Assert.Contains("not valid JSON", jira.Error, StringComparison.Ordinal);
        Assert.Equal(6, jira.ItemCount);

        var pad = await ScratchpadAsync(a);
        Assert.Equal(SourceStatuses.Stale, pad.Source.Status);
        Assert.Contains("decision one", pad.Markdown, StringComparison.Ordinal);
        Assert.NotNull(pad.Source.Error);

        var context = await a.WorkContextAsync("DEMO-142");
        Assert.Equal(SourceStatuses.Stale, context.Freshness!.Status);
        Assert.Equal(4, context.Item.AcceptanceCriteria.Count);
    }

    [Fact]
    public async Task Context_routes_need_a_session_in_that_workspace_and_reload_needs_the_admin_token()
    {
        var seed = await Hub.SeedDemoAsync();
        using var a = await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA);

        using var noDelegation = Hub.CreateNodeClient(seed.NodeTokenA);
        var anonymous = await noDelegation.GetAsync(HubRoutes.Format(M3Routes.WorkspaceInfo, ("workspace", WorkspaceSlug)), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        var other = await a.Http.GetAsync(HubRoutes.Format(M3Routes.Scratchpad, ("workspace", "other-ws")), Ct);
        Assert.Equal(HttpStatusCode.Forbidden, other.StatusCode);
        Assert.Equal(ErrorCodes.WorkspaceForbidden, await ProblemCodeAsync(other));

        using var nodeAsAdmin = Hub.CreateBearerClient(seed.NodeTokenA);
        var refused = await nodeAsAdmin.PostAsync(HubRoutes.Format(M3Routes.AdminReload, ("workspace", WorkspaceSlug)), null, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);

        using var admin = Hub.CreateAdminClient();
        var missing = await admin.PostAsync(HubRoutes.Format(M3Routes.AdminReload, ("workspace", "no-such-ws")), null, Ct);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    private async Task<ReloadResponse> ReloadAsync()
    {
        using var admin = Hub.CreateAdminClient();
        return await AgentClient.ReadOkAsync<ReloadResponse>(
            await admin.PostAsync(HubRoutes.Format(M3Routes.AdminReload, ("workspace", WorkspaceSlug)), null, Ct));
    }

    internal static async Task<WorkspaceInfoDto> InfoAsync(AgentClient agent) =>
        await AgentClient.ReadOkAsync<WorkspaceInfoDto>(await agent.Http.GetAsync(agent.Route(M3Routes.WorkspaceInfo), Ct));

    internal static async Task<ScratchpadDto> ScratchpadAsync(AgentClient agent) =>
        await AgentClient.ReadOkAsync<ScratchpadDto>(await agent.Http.GetAsync(agent.Route(M3Routes.Scratchpad), Ct));

    internal static async Task<T> PollAsync<T>(Func<Task<T>> read, Func<T, bool> done, int seconds = 20)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            var value = await read();
            if (done(value) || DateTime.UtcNow > deadline)
            {
                Assert.True(done(value), "condition not reached in time");
                return value;
            }

            await Task.Delay(200, Ct);
        }
    }

    internal static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AgentExchange.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}

internal static class EventFeedReader
{
    public static async Task<EventPage> GetEventPageAsync(this IServiceProvider services, string nodeId, long after)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
        return await EventStore.ReadPageAsync(db, nodeId, after, 100, TestContext.Current.CancellationToken);
    }
}
