using System.Net;
using AgentExchange.Contracts;
using AgentExchange.Hub.Domain;
using AgentExchange.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using static AgentExchange.IntegrationTests.Infrastructure.HubFactory;

namespace AgentExchange.IntegrationTests;

/// <summary>PROTOCOL §5 claims: race (AC-10), same-agent re-acquire, idempotency, renew/release, fencing and lease expiry.</summary>
public sealed class ClaimTests(PostgresFixture postgres) : HubTestBase(postgres)
{
    private const string WorkKey = "DEMO-142";

    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected override void ConfigureServices(IServiceCollection services)
    {
        services.RemoveAll<TimeProvider>();
        services.AddSingleton<TimeProvider>(_clock);
    }

    [Fact]
    public async Task Parallel_claims_from_many_agents_yield_exactly_one_winner()
    {
        var seed = await Hub.SeedDemoAsync();
        var racersA = Enumerable.Range(1, 6).Select(i => $"demo/racer-a{i}").ToArray();
        var racersB = Enumerable.Range(1, 6).Select(i => $"demo/racer-b{i}").ToArray();
        await Hub.EnrollAgentsAsync(NodeA, "dev-a", [AgentA, .. racersA]);
        await Hub.EnrollAgentsAsync(NodeB, "dev-b", [AgentB, .. racersB]);
        var clients = new List<AgentClient>();
        clients.AddRange(await Task.WhenAll(racersA.Select(r => Hub.StartAgentAsync(seed.NodeTokenA, NodeA, r))));
        clients.AddRange(await Task.WhenAll(racersB.Select(r => Hub.StartAgentAsync(seed.NodeTokenB, NodeB, r))));

        var responses = await RaceAsync(clients.Select(c => (Func<Task<HttpResponseMessage>>)(() => c.ClaimRawAsync(WorkKey, new ClaimRequest(), Guid.NewGuid().ToString("N")))));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        var losers = responses.Where(r => r.StatusCode != HttpStatusCode.OK).ToList();
        Assert.Equal(11, losers.Count);
        foreach (var loser in losers)
        {
            Assert.Equal(HttpStatusCode.Conflict, loser.StatusCode);
            Assert.Equal(ErrorCodes.ClaimConflict, await ProblemCodeAsync(loser));
        }

        await using var db = Hub.CreateDbContext();
        var claim = Assert.Single(await db.Claims.ToListAsync(Ct));
        Assert.Equal(1, claim.FencingToken);
        Assert.Equal(1, await db.Events.CountAsync(e => e.Type == EventTypes.ClaimAcquired, Ct));
        clients.ForEach(c => c.Dispose());
    }

    [Fact]
    public async Task Parallel_claims_from_two_agents_sessions_produce_one_claim_and_the_loser_always_conflicts()
    {
        var seed = await Hub.SeedDemoAsync();
        var a = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA)));
        var b = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Hub.StartAgentAsync(seed.NodeTokenB, NodeB, AgentB)));
        var calls = new List<(string Agent, Func<Task<HttpResponseMessage>> Call)>();
        for (var i = 0; i < 12; i++)
        {
            var client = (i % 2 == 0 ? a : b)[i % 3];
            calls.Add((client.AgentId, () => client.ClaimRawAsync(WorkKey, new ClaimRequest(), Guid.NewGuid().ToString("N"))));
        }

        var responses = await RaceAsync(calls.Select(c => c.Call));

        var results = new List<(string Agent, HttpStatusCode Status, ClaimDto? Claim, string? Code)>();
        for (var i = 0; i < responses.Length; i++)
        {
            var ok = responses[i].StatusCode == HttpStatusCode.OK;
            results.Add((calls[i].Agent, responses[i].StatusCode,
                ok ? await AgentClient.ReadOkAsync<ClaimDto>(responses[i]) : null,
                ok ? null : await ProblemCodeAsync(responses[i])));
        }

        // Exactly one acquisition; the winner's other sessions get it back as replayed; the other agent only conflicts.
        var acquired = Assert.Single(results, r => r.Claim is { Replayed: false });
        var winner = acquired.Agent;
        Assert.All(results.Where(r => r.Agent == winner), r =>
        {
            Assert.Equal(HttpStatusCode.OK, r.Status);
            Assert.Equal(acquired.Claim!.ClaimId, r.Claim!.ClaimId);
        });
        Assert.All(results.Where(r => r.Agent != winner), r =>
        {
            Assert.Equal(HttpStatusCode.Conflict, r.Status);
            Assert.Equal(ErrorCodes.ClaimConflict, r.Code);
        });

        await using var db = Hub.CreateDbContext();
        Assert.Single(await db.Claims.ToListAsync(Ct));
    }

    [Fact]
    public async Task Same_agent_reclaim_returns_the_existing_claim_and_keys_are_idempotent()
    {
        var seed = await Hub.SeedDemoAsync();
        using var a = await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA);
        using var a2 = await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA);

        var first = await a.ClaimAsync(WorkKey, new ClaimRequest(TtlSeconds: 120), "c-1");
        Assert.False(first.Replayed);
        Assert.Equal(ClaimStates.Active, first.State);
        Assert.Equal(AgentA, first.OwnerAgentId);
        Assert.Equal(a.Session.SessionId, first.OwnerSessionId);
        Assert.Equal(first.AcquiredAt.AddSeconds(120), first.LeaseUntil);

        var sameKey = await a.ClaimAsync(WorkKey, new ClaimRequest(TtlSeconds: 120), "c-1");
        Assert.Equal(first with { Replayed = true }, sameKey);

        var otherSession = await a2.ClaimAsync(WorkKey, new ClaimRequest(), "c-2");
        Assert.True(otherSession.Replayed);
        Assert.Equal(first.ClaimId, otherSession.ClaimId);
        Assert.Equal(first.FencingToken, otherSession.FencingToken);

        var conflict = await a.ClaimRawAsync(WorkKey, new ClaimRequest(TtlSeconds: 300), "c-1");
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(ErrorCodes.IdempotencyConflict, await ProblemCodeAsync(conflict));

        var missingKey = await a.ClaimRawAsync(WorkKey, new ClaimRequest(), null);
        Assert.Equal(HttpStatusCode.BadRequest, missingKey.StatusCode);
        Assert.Equal(ErrorCodes.IdempotencyKeyRequired, await ProblemCodeAsync(missingKey));

        // A different scope is an independent claim.
        var review = await a.ClaimAsync(WorkKey, new ClaimRequest("review"), "c-3");
        Assert.NotEqual(first.ClaimId, review.ClaimId);
        Assert.Equal(2, review.FencingToken);

        var items = await a.WorkItemsAsync();
        var item = Assert.Single(items);
        Assert.Equal(["review", "work"], item.ActiveClaims.Select(c => c.Scope).Order());

        var badTtl = await a.ClaimRawAsync(WorkKey, new ClaimRequest(TtlSeconds: 1), "c-4");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badTtl.StatusCode);
        var unknown = await a.ClaimRawAsync("NOPE-1", new ClaimRequest(), "c-5");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task Renew_and_release_require_owner_current_token_and_live_lease()
    {
        var seed = await Hub.SeedDemoAsync();
        using var a = await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA);
        using var b = await Hub.StartAgentAsync(seed.NodeTokenB, NodeB, AgentB);
        var claim = await a.ClaimAsync(WorkKey, new ClaimRequest(TtlSeconds: 60));

        await ExpectAsync(await b.RenewRawAsync(claim.ClaimId, new FencedRequest(claim.FencingToken)), HttpStatusCode.Forbidden, ErrorCodes.ClaimNotOwned);
        await ExpectAsync(await b.ReleaseRawAsync(claim.ClaimId, new FencedRequest(claim.FencingToken)), HttpStatusCode.Forbidden, ErrorCodes.ClaimNotOwned);
        await ExpectAsync(await a.RenewRawAsync(claim.ClaimId, new FencedRequest(claim.FencingToken + 1)), HttpStatusCode.Conflict, ErrorCodes.StaleFencingToken);

        _clock.Advance(TimeSpan.FromSeconds(30));
        var renewed = await AgentClient.ReadOkAsync<ClaimDto>(await a.RenewRawAsync(claim.ClaimId, new FencedRequest(claim.FencingToken)));
        Assert.Equal(claim.LeaseUntil.AddSeconds(30), renewed.LeaseUntil); // now + original TTL
        var longer = await AgentClient.ReadOkAsync<ClaimDto>(await a.RenewRawAsync(claim.ClaimId, new FencedRequest(claim.FencingToken, 600)));
        Assert.Equal(_clock.GetUtcNow().AddSeconds(600), longer.LeaseUntil, TimeSpan.FromMilliseconds(1));

        var released = await AgentClient.ReadOkAsync<ClaimDto>(await a.ReleaseRawAsync(claim.ClaimId, new FencedRequest(claim.FencingToken)));
        Assert.Equal(ClaimStates.Released, released.State);
        Assert.Empty(Assert.Single(await b.WorkItemsAsync()).ActiveClaims);
        await ExpectAsync(await a.RenewRawAsync(claim.ClaimId, new FencedRequest(claim.FencingToken)), HttpStatusCode.Conflict, ErrorCodes.ClaimExpired);

        // After release another agent acquires with a higher token; the old claim's token is now stale.
        var next = await b.ClaimAsync(WorkKey);
        Assert.True(next.FencingToken > claim.FencingToken);
        await ExpectAsync(await a.ReleaseRawAsync(claim.ClaimId, new FencedRequest(claim.FencingToken)), HttpStatusCode.Conflict, ErrorCodes.StaleFencingToken);

        var all = (await EventTypesAsync()).Where(t => t.StartsWith("claim.", StringComparison.Ordinal)).ToList();
        Assert.Equal([EventTypes.ClaimAcquired, EventTypes.ClaimRenewed, EventTypes.ClaimRenewed, EventTypes.ClaimReleased, EventTypes.ClaimAcquired], all);
    }

    [Fact]
    public async Task Expired_lease_is_taken_over_with_a_higher_token_and_the_old_holder_is_fenced_out()
    {
        var seed = await Hub.SeedDemoAsync();
        using var a = await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA);
        using var b = await Hub.StartAgentAsync(seed.NodeTokenB, NodeB, AgentB);
        var old = await a.ClaimAsync(WorkKey, new ClaimRequest(TtlSeconds: 60));

        var early = await b.ClaimRawAsync(WorkKey, new ClaimRequest(), "early");
        await ExpectAsync(early, HttpStatusCode.Conflict, ErrorCodes.ClaimConflict);

        _clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Empty(Assert.Single(await b.WorkItemsAsync()).ActiveClaims); // lapsed leases are not "active"

        var takeover = await b.ClaimAsync(WorkKey);
        Assert.False(takeover.Replayed);
        Assert.Equal(AgentB, takeover.OwnerAgentId);
        Assert.True(takeover.FencingToken > old.FencingToken);

        var renew = await a.RenewRawAsync(old.ClaimId, new FencedRequest(old.FencingToken));
        var release = await a.ReleaseRawAsync(old.ClaimId, new FencedRequest(old.FencingToken));
        foreach (var response in new[] { renew, release })
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Contains(await ProblemCodeAsync(response), new[] { ErrorCodes.StaleFencingToken, ErrorCodes.ClaimExpired });
        }

        // The old holder presenting the *new* token on the new claim is not the owner.
        await ExpectAsync(await a.RenewRawAsync(takeover.ClaimId, new FencedRequest(takeover.FencingToken)), HttpStatusCode.Forbidden, ErrorCodes.ClaimNotOwned);

        await using var db = Hub.CreateDbContext();
        var claims = await db.Claims.OrderBy(c => c.FencingToken).ToListAsync(Ct);
        Assert.Equal([ClaimStates.Expired, ClaimStates.Active], claims.Select(c => c.State));
        var expired = await db.Events.SingleAsync(e => e.Type == EventTypes.ClaimExpired, Ct);
        Assert.Equal(old.ClaimId, expired.RefId);
        Assert.Equal(WorkKey, expired.WorkItemKey);
        Assert.Null(expired.TargetAgentId);
    }

    [Fact]
    public async Task Renewing_a_lapsed_lease_without_takeover_fails_and_records_the_expiry()
    {
        var seed = await Hub.SeedDemoAsync();
        using var a = await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA);
        var claim = await a.ClaimAsync(WorkKey, new ClaimRequest(TtlSeconds: 10));

        _clock.Advance(TimeSpan.FromSeconds(10));
        await ExpectAsync(await a.RenewRawAsync(claim.ClaimId, new FencedRequest(claim.FencingToken)), HttpStatusCode.Conflict, ErrorCodes.ClaimExpired);
        await ExpectAsync(await a.ReleaseRawAsync(claim.ClaimId, new FencedRequest(claim.FencingToken)), HttpStatusCode.Conflict, ErrorCodes.ClaimExpired);

        await using (var db = Hub.CreateDbContext())
        {
            Assert.Equal(ClaimStates.Expired, (await db.Claims.SingleAsync(Ct)).State);
            Assert.Equal(1, await db.Events.CountAsync(e => e.Type == EventTypes.ClaimExpired, Ct));
        }

        // Same agent may re-acquire, with a new, higher token.
        var again = await a.ClaimAsync(WorkKey);
        Assert.False(again.Replayed);
        Assert.Equal(claim.FencingToken + 1, again.FencingToken);
    }

    private static async Task<HttpResponseMessage[]> RaceAsync(IEnumerable<Func<Task<HttpResponseMessage>>> calls)
    {
        using var gate = new ManualResetEventSlim(false);
        var tasks = calls.Select(call => Task.Run(async () =>
        {
            gate.Wait(Ct);
            return await call();
        }, Ct)).ToList();
        gate.Set();
        return await Task.WhenAll(tasks);
    }

    private async Task<List<string>> EventTypesAsync()
    {
        await using var db = Hub.CreateDbContext();
        return await db.Events.OrderBy(e => e.Seq).Select(e => e.Type).ToListAsync(Ct);
    }

    private static async Task ExpectAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, await ProblemCodeAsync(response));
    }
}
