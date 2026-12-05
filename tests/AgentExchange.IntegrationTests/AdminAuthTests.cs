using System.Net;
using System.Net.Http.Json;
using AgentExchange.Contracts;
using AgentExchange.Hub;
using AgentExchange.Hub.Api;
using AgentExchange.Hub.Domain;
using AgentExchange.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AgentExchange.IntegrationTests;

/// <summary>SECURITY §6: a wrong admin token is audited, and an address that keeps guessing is refused for the rest of the minute.</summary>
public sealed class AdminAuthTests(PostgresFixture postgres) : HubTestBase(postgres)
{
    private const string WrongToken = "not-the-admin-token";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected override void ConfigureServices(IServiceCollection services) =>
        services.PostConfigure<HubOptions>(o => o.AdminFailedAttemptsPerMinutePerIp = 3);

    [Fact]
    public async Task A_wrong_admin_token_is_refused_and_audited_without_the_token()
    {
        using var guesser = Hub.CreateBearerClient(WrongToken);
        var response = await UpsertAsync(guesser);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(ErrorCodes.Unauthenticated, await ProblemCodeAsync(response));

        await using var db = Hub.CreateDbContext();
        var audit = Assert.Single(await db.AuditEvents.Where(e => e.Action == AdminTokenAuthenticationHandler.AuthenticateAction).ToListAsync(Ct));
        Assert.Equal(AuditOutcomes.Denied, audit.Outcome);
        Assert.Contains("bad credential", audit.Detail, StringComparison.Ordinal);
        Assert.Contains(HubRoutes.AdminWorkspaces, audit.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain(WrongToken, audit.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wrong_tokens_beyond_the_limit_get_429_and_so_does_the_right_one_until_the_window_ends()
    {
        using var guesser = Hub.CreateBearerClient(WrongToken);
        var statuses = new List<HttpStatusCode>();
        HttpResponseMessage? last = null;
        for (var i = 0; i < 5; i++)
        {
            last = await UpsertAsync(guesser);
            statuses.Add(last.StatusCode);
        }

        Assert.Equal([HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests], statuses);
        Assert.Equal(ErrorCodes.RateLimited, await ProblemCodeAsync(last!));
        Assert.Equal("60", last!.Headers.RetryAfter?.ToString());

        // Refused attempts are not looked at, so a guess that happens to be right learns nothing.
        using var admin = Hub.CreateAdminClient();
        Assert.Equal(HttpStatusCode.TooManyRequests, (await UpsertAsync(admin)).StatusCode);

        // One audit row per wrong token that was looked at, none for the refused ones: guessing cannot flood the trail.
        await using var db = Hub.CreateDbContext();
        var audits = await db.AuditEvents.Where(e => e.Action == AdminTokenAuthenticationHandler.AuthenticateAction).OrderBy(e => e.At).ToListAsync(Ct);
        Assert.Equal(3, audits.Count);
        Assert.Contains("refused for the rest of the minute", audits[^1].Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("refused", audits[0].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_right_token_is_never_counted_and_a_request_without_one_is_a_plain_401()
    {
        using var admin = Hub.CreateAdminClient();
        for (var i = 0; i < 6; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await UpsertAsync(admin)).StatusCode);
        }

        using var anonymous = Hub.CreateClient();
        for (var i = 0; i < 6; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await UpsertAsync(anonymous)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.OK, (await UpsertAsync(admin)).StatusCode);
        await using var db = Hub.CreateDbContext();
        Assert.Empty(await db.AuditEvents.Where(e => e.Action == AdminTokenAuthenticationHandler.AuthenticateAction).ToListAsync(Ct));
    }

    private static Task<HttpResponseMessage> UpsertAsync(HttpClient client) =>
        client.PostAsJsonAsync(HubRoutes.AdminWorkspaces, new UpsertWorkspaceRequest(HubFactory.WorkspaceSlug, "Demo"), AexProtocol.Json, Ct);
}
