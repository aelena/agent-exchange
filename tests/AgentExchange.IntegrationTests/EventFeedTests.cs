using System.Collections.Concurrent;
using System.Net.Http.Json;
using AgentExchange.Contracts;
using AgentExchange.Hub.Application;
using AgentExchange.Hub.Infrastructure;
using AgentExchange.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static AgentExchange.IntegrationTests.Infrastructure.HubFactory;

namespace AgentExchange.IntegrationTests;

/// <summary>ADR-0003: gap-free ordering, audience filtering, cursor paging, and SignalR hint routing (AC-04).</summary>
public sealed class EventFeedTests(PostgresFixture postgres) : HubTestBase(postgres)
{
    [Fact]
    public async Task Concurrent_appends_never_let_a_reader_skip_a_later_committing_lower_seq()
    {
        var seed = await Hub.SeedDemoAsync();
        var (workspaceId, agentB) = await IdsAsync(AgentB);
        const int writers = 16;
        const int perWriter = 15;
        var committed = new ConcurrentBag<long>();
        var observed = new List<long>();
        var cursor = 0L;
        using var stop = new CancellationTokenSource();
        var ct = TestContext.Current.CancellationToken;

        // Reader: repeatedly pages node B's feed from its cursor, exactly like a Node would.
        var reader = Task.Run(async () =>
        {
            while (true)
            {
                // Sample the stop flag *before* reading: only a read that started after every writer
                // finished may end the loop, otherwise its snapshot could predate the last commit.
                var writersDone = stop.IsCancellationRequested;
                await using var db = Hub.CreateDbContext();
                var page = await EventStore.ReadPageAsync(db, NodeB, cursor, 3, ct);
                observed.AddRange(page.Events.Select(e => e.Seq));
                cursor = page.NextCursor;
                if (writersDone && !page.HasMore && page.Events.Count == 0)
                {
                    break;
                }
            }
        }, ct);

        // Writers: hold the transaction open for a random time after taking a seq, to provoke commit reordering.
        await Parallel.ForEachAsync(Enumerable.Range(0, writers), ct, async (w, token) =>
        {
            var random = new Random(w);
            for (var i = 0; i < perWriter; i++)
            {
                await using var scope = Hub.Services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
                var store = scope.ServiceProvider.GetRequiredService<EventStore>();
                await using var tx = await db.Database.BeginTransactionAsync(token);
                await EventStore.LockForAppendAsync(db, token);
                var evt = await store.AppendAsync(db, workspaceId, EventTypes.MessageDelivered, agentB, refId: Guid.NewGuid(), ct: token);
                await db.SaveChangesAsync(token);
                await Task.Delay(random.Next(0, 30), token);
                if (random.Next(10) == 0)
                {
                    await tx.RollbackAsync(token); // rolled-back seqs must simply never appear
                    continue;
                }

                await tx.CommitAsync(token);
                committed.Add(evt.Seq);
            }
        });

        await stop.CancelAsync();
        await reader;

        Assert.NotEmpty(committed);
        Assert.Equal(committed.Order(), observed);                     // nothing skipped, nothing duplicated
        Assert.Equal(observed.Order(), observed);                      // strictly in seq order
        _ = seed;
    }

    [Fact]
    public async Task Commit_gap_interleaving_is_prevented_deterministically()
    {
        await Hub.SeedDemoAsync();
        var (workspaceId, agentB) = await IdsAsync(AgentB);
        var ct = TestContext.Current.CancellationToken;
        var observed = new List<long>();
        var cursor = 0L;

        async Task ReadAsync()
        {
            await using var db = Hub.CreateDbContext();
            var page = await EventStore.ReadPageAsync(db, NodeB, cursor, 100, ct);
            observed.AddRange(page.Events.Select(e => e.Seq));
            cursor = page.NextCursor;
        }

        // T1 takes the lower seq and keeps its transaction open.
        await using var scope1 = Hub.Services.CreateAsyncScope();
        var db1 = scope1.ServiceProvider.GetRequiredService<HubDbContext>();
        var tx1 = await db1.Database.BeginTransactionAsync(ct);
        await EventStore.LockForAppendAsync(db1, ct);
        var low = await scope1.ServiceProvider.GetRequiredService<EventStore>().AppendAsync(db1, workspaceId, EventTypes.MessageDelivered, agentB, ct: ct);
        await db1.SaveChangesAsync(ct);

        // T2 tries to append a higher seq and commit while T1 is open.
        var t2 = Task.Run(async () =>
        {
            await using var scope2 = Hub.Services.CreateAsyncScope();
            var db2 = scope2.ServiceProvider.GetRequiredService<HubDbContext>();
            await using var tx2 = await db2.Database.BeginTransactionAsync(ct);
            await EventStore.LockForAppendAsync(db2, ct);
            var evt = await scope2.ServiceProvider.GetRequiredService<EventStore>().AppendAsync(db2, workspaceId, EventTypes.MessageDelivered, agentB, ct: ct);
            await db2.SaveChangesAsync(ct);
            await tx2.CommitAsync(ct);
            return evt.Seq;
        }, ct);

        // Without the append lock T2 would commit now and this read would move the cursor past T1's seq.
        await Task.WhenAny(t2, Task.Delay(1500, ct));
        Assert.False(t2.IsCompleted, "A second appender committed while an earlier seq was still uncommitted.");
        await ReadAsync();

        await tx1.CommitAsync(ct);
        await tx1.DisposeAsync();
        var high = await t2.WaitAsync(TimeSpan.FromSeconds(10), ct);
        await ReadAsync();

        Assert.True(low.Seq < high);
        Assert.Equal([low.Seq, high], observed);
    }

    [Fact]
    public async Task Pages_are_filtered_by_audience_but_the_cursor_moves_past_foreign_events()
    {
        await Hub.SeedDemoAsync();
        var (workspaceId, agentA) = await IdsAsync(AgentA);
        var (_, agentB) = await IdsAsync(AgentB);
        await AppendAsync(workspaceId, agentA);
        var forB = await AppendAsync(workspaceId, agentB);
        await AppendAsync(workspaceId, agentA);
        var claim = await AppendAsync(workspaceId, null, "DEMO-142");

        await using var db = Hub.CreateDbContext();
        var page = await EventStore.ReadPageAsync(db, NodeB, 0, 100, TestContext.Current.CancellationToken);

        Assert.Equal([forB, claim], page.Events.Select(e => e.Seq));
        Assert.Equal(AgentB, page.Events[0].AgentId);
        Assert.Equal(WorkspaceSlug, page.Events[0].Workspace);
        Assert.Equal("DEMO-142", page.Events[1].WorkItemKey);
        Assert.Equal(claim, page.NextCursor);
        Assert.False(page.HasMore);

        var empty = await EventStore.ReadPageAsync(db, NodeB, page.NextCursor, 100, TestContext.Current.CancellationToken);
        Assert.Empty(empty.Events);
        Assert.Equal(page.NextCursor, empty.NextCursor);
    }

    [Fact]
    public async Task Small_pages_report_has_more_and_resume_exactly()
    {
        await Hub.SeedDemoAsync();
        var (workspaceId, agentB) = await IdsAsync(AgentB);
        var all = new List<long>();
        for (var i = 0; i < 5; i++)
        {
            all.Add(await AppendAsync(workspaceId, agentB));
        }

        using var nodeB = Hub.CreateNodeClient((await ReseedTokenAsync(NodeB, AgentB)));
        var seen = new List<long>();
        var cursor = 0L;
        EventPage page;
        do
        {
            page = (await nodeB.GetFromJsonAsync<EventPage>(
                HubRoutes.Format(HubRoutes.NodeEvents, ("nodeId", NodeB)) + $"?after={cursor}&limit=2", AexProtocol.Json, TestContext.Current.CancellationToken))!;
            seen.AddRange(page.Events.Select(e => e.Seq));
            cursor = page.NextCursor;
        }
        while (page.HasMore);

        Assert.Equal(all, seen);
    }

    [Fact]
    public async Task Signalr_requires_a_node_token_and_delivers_hints_only_to_hosting_nodes()
    {
        var seed = await Hub.SeedDemoAsync();
        var (workspaceId, agentB) = await IdsAsync(AgentB);

        await using var anonymous = Hub.CreateHubConnection(null);
        await Assert.ThrowsAnyAsync<Exception>(() => anonymous.StartAsync(TestContext.Current.CancellationToken));

        await using var forged = Hub.CreateHubConnection("aexn_demo-node-b.forged");
        await Assert.ThrowsAnyAsync<Exception>(() => forged.StartAsync(TestContext.Current.CancellationToken));

        var hintsA = new ConcurrentQueue<InboxChangedHint>();
        var hintsB = new TaskCompletionSource<InboxChangedHint>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var connA = Hub.CreateHubConnection(seed.NodeTokenA);
        await using var connB = Hub.CreateHubConnection(seed.NodeTokenB);
        connA.On<InboxChangedHint>(nameof(INodeClient.InboxChanged), h => hintsA.Enqueue(h));
        connB.On<InboxChangedHint>(nameof(INodeClient.InboxChanged), h => hintsB.TrySetResult(h));
        await connA.StartAsync(TestContext.Current.CancellationToken);
        await connB.StartAsync(TestContext.Current.CancellationToken);

        Assert.Equal(NodeA, await connA.InvokeAsync<string>("Ping", TestContext.Current.CancellationToken));

        // There is no hub method to join another node's group.
        await Assert.ThrowsAnyAsync<Exception>(() => connA.InvokeAsync("JoinGroup", "node:" + NodeB, TestContext.Current.CancellationToken));

        var seq = await AppendAsync(workspaceId, agentB);
        var hint = await hintsB.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        Assert.Equal(AgentB, hint.AgentId);
        Assert.Equal(seq, hint.EventCursor);
        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.Empty(hintsA);
    }

    private async Task<(Guid WorkspaceId, Guid AgentPk)> IdsAsync(string agentId)
    {
        await using var db = Hub.CreateDbContext();
        var agent = await db.RuntimeAgents.SingleAsync(a => a.AgentId == agentId);
        return (agent.WorkspaceId, agent.Id);
    }

    private async Task<long> AppendAsync(Guid workspaceId, Guid? agent, string? workItemKey = null)
    {
        await using var scope = Hub.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
        var store = scope.ServiceProvider.GetRequiredService<EventStore>();
        await using var tx = await db.Database.BeginTransactionAsync();
        await EventStore.LockForAppendAsync(db, default);
        var evt = await store.AppendAsync(db, workspaceId, agent is null ? EventTypes.ClaimAcquired : EventTypes.MessageDelivered, agent, workItemKey);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        store.NotifyCommitted();
        return evt.Seq;
    }

    private async Task<string> ReseedTokenAsync(string nodeId, string agent)
    {
        using var admin = Hub.CreateAdminClient();
        var response = await admin.PostAsJsonAsync(HubRoutes.AdminEnrollNode,
            new EnrollNodeRequest(nodeId, "dev", null, [new AgentRef(WorkspaceSlug, agent)], RotateCredential: true), AexProtocol.Json);
        return (await response.Content.ReadFromJsonAsync<EnrollNodeResponse>(AexProtocol.Json))!.NodeToken;
    }
}
